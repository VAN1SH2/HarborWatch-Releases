using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace HarborWatchLauncher;

internal sealed record FileProof(string Path,long Length,string Sha256);
internal sealed record SlotManifest(int Format,InstalledVersion Installed,FileProof[] Files);
internal sealed record LegacyManifest(string Version,string Sha256,FileProof[] Files);

internal sealed partial class InstallStore
{
    const string SlotManifestName=".harborwatch-version.json";
    static readonly Lazy<LegacyManifest[]> Legacy=new(()=>{
        using var s=Assembly.GetExecutingAssembly().GetManifestResourceStream("HarborWatchLauncher.LegacyManifests.json");
        return s is null ? [] : JsonSerializer.Deserialize<LegacyManifest[]>(s)??[];
    });

    static bool ValidProof(FileProof f)
    {
        if(f is null||f.Path is null||f.Sha256 is null||f.Length<0||!ReleaseFeed.ValidHash(f.Sha256))return false;
        var parts=f.Path.Split('/');
        return parts.All(ValidPart)&&!string.Equals(parts[0],SlotManifestName,StringComparison.OrdinalIgnoreCase);
    }
    static bool ValidManifest(SlotManifest m,string slotName)
    {
        if(m is null||m.Format!=1||m.Installed is null||m.Installed.Slot!=slotName||
            !GameVersion.TryParse(m.Installed.Version,out _)||m.Installed.Sha256 is null||!ReleaseFeed.ValidHash(m.Installed.Sha256)||
            m.Files is null||m.Files.Length==0||m.Files.Length>50000||!m.Files.All(ValidProof))return false;
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return m.Files.All(f=>seen.Add(f.Path))&&seen.Contains("HarborWatch.exe")&&seen.Contains("UnityPlayer.dll")&&
            seen.Any(f=>f.StartsWith("HarborWatch_Data/",StringComparison.OrdinalIgnoreCase));
    }
    static void WriteSlotManifest(string slot,SlotManifest manifest)
    {
        string path=SafeIO.Child(slot,SlotManifestName);
        if(File.Exists(path)||Directory.Exists(path))throw new IOException("Служебный файл версии уже существует.");
        SafeIO.AtomicJson(path,manifest);
    }
    static bool ReadManifest(string slot,string slotName,out SlotManifest? manifest)
    {
        manifest=null;
        string path=SafeIO.Child(slot,SlotManifestName);
        if(!File.Exists(path))return false;
        SafeIO.CheckAncestors(path);
        if(new FileInfo(path).Length>12*1024*1024)return false;
        manifest=JsonSerializer.Deserialize<SlotManifest>(File.ReadAllText(path));
        return manifest is not null&&ValidManifest(manifest,slotName);
    }

    sealed record Inventory(Dictionary<string,string> Files,List<string> Dirs);
    // Inspect one directory at a time: never recurse into symlinks/junctions, including directories with dangling targets.
    static Inventory Scan(string slot)
    {
        SafeIO.CheckAncestors(slot);
        var files=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var dirs=new List<string>();
        var pending=new Stack<string>();pending.Push(slot);
        while(pending.TryPop(out var dir))
        {
            SafeIO.CheckAncestors(dir);
            foreach(string item in Directory.EnumerateFileSystemEntries(dir))
            {
                string relative=Path.GetRelativePath(slot,item).Replace('\\','/');
                if(!relative.Split('/').All(ValidPart))throw new IOException("Неизвестный путь в папке версии.");
                if(!string.Equals(SafeIO.Child(slot,relative),Path.GetFullPath(item),StringComparison.OrdinalIgnoreCase))throw new IOException("Путь вне папки версии.");
                var attrs=File.GetAttributes(item);
                if(attrs.HasFlag(FileAttributes.ReparsePoint))throw new IOException("В папке версии есть ссылка. Очистка пропущена.");
                if(attrs.HasFlag(FileAttributes.Directory)){dirs.Add(relative);pending.Push(item);}
                else if(!files.TryAdd(relative,item))throw new IOException("Повторяющийся путь в папке версии.");
            }
        }
        return new(files,dirs);
    }
    static bool MatchesFile(string path,FileProof proof)
    {
        SafeIO.CheckAncestors(path);
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        return stream.Length==proof.Length&&Convert.ToHexString(SHA256.HashData(stream)).Equals(proof.Sha256,StringComparison.OrdinalIgnoreCase);
    }
    static bool Matches(Inventory inv,FileProof[] proofs,bool requireFull,bool allowExtras=false)
    {
        var expected=proofs.ToDictionary(f=>f.Path,StringComparer.OrdinalIgnoreCase);
        var expectedDirs=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var f in proofs)
        {
            string p=f.Path;
            while(p.LastIndexOf('/') is int index&&index>0){p=p[..index];expectedDirs.Add(p);}
        }
        if(!allowExtras&&inv.Dirs.Any(d=>!expectedDirs.Contains(d)))return false;
        if(!allowExtras&&inv.Files.Keys.Any(k=>!expected.ContainsKey(k)))return false;
        if(requireFull&&expected.Keys.Any(k=>!inv.Files.ContainsKey(k)))return false;
        foreach(var (rel,path) in inv.Files)
            if(expected.TryGetValue(rel,out var f)&&!MatchesFile(path,f))return false;
        return true;
    }
    static SlotManifest? Identify(string slot,string slotName,Inventory inv,InstalledVersion? current=null)
    {
        if(inv.Files.Remove(SlotManifestName))
        {
            // A malformed or foreign manifest is never treated as legacy.
            if(!ReadManifest(slot,slotName,out var m)||m is null)return null;
            if(current is not null&&m.Installed!=current)return null;
            return Matches(inv,m.Files,current is not null,current is not null)?m:null;
        }
        // Format-1 launchers didn't write per-slot ownership. Recognize only exact byte-for-byte copies
        // of authenticated, previously published archives; a name or executable alone proves nothing.
        foreach(var legacy in Legacy.Value)
        {
            if(current is not null&&(legacy.Version!=current.Version||!legacy.Sha256.Equals(current.Sha256,StringComparison.OrdinalIgnoreCase)))continue;
            if(inv.Files.Count!=legacy.Files.Length||!Matches(inv,legacy.Files,true))continue;
            var known=new InstalledVersion(legacy.Version,slotName,legacy.Sha256);
            return new SlotManifest(1,known,legacy.Files);
        }
        return null;
    }
    void DeleteVerifiedSlot(string slot,string slotName)
    {
        if(!ValidSlot(slotName)||!string.Equals(SafeIO.Child(root,slotName),slot,StringComparison.OrdinalIgnoreCase))return;
        if(GameRunning())return;
        var inventory=Scan(slot);
        bool hasMarker=inventory.Files.ContainsKey(SlotManifestName);
        var manifest=Identify(slot,slotName,inventory);
        if(manifest is null)return;
        // For a verified legacy directory write ownership before removing files, so a partially
        // successful cleanup can be retried without mistaking an unknown directory for our data.
        if(!hasMarker)WriteSlotManifest(slot,manifest);
        var proofs=manifest.Files.ToDictionary(f=>f.Path,StringComparer.OrdinalIgnoreCase);
        foreach(var (rel,path) in inventory.Files)
        {
            if(GameRunning())return;
            if(!proofs.TryGetValue(rel,out var proof)||!MatchesFile(path,proof))return;
            SafeIO.CheckAncestors(path);
            File.Delete(path);
        }
        // Non-recursive deletions only. A newly added file or dir will block removal rather than being erased.
        foreach(string relative in inventory.Dirs.OrderByDescending(p=>p.Count(c=>c=='/')))
        {
            string dir=SafeIO.Child(slot,relative);
            if(GameRunning())return;
            SafeIO.CheckAncestors(dir);
            if(Directory.Exists(dir))Directory.Delete(dir,false);
        }
        if(GameRunning()||Directory.EnumerateFileSystemEntries(slot).Any(p=>Path.GetFileName(p)!=SlotManifestName))return;
        string marker=SafeIO.Child(slot,SlotManifestName);
        SafeIO.CheckAncestors(marker);
        File.Delete(marker);
        Directory.Delete(slot,false);
    }

    public void PruneObsolete()
    {
        try
        {
            if(GameRunning())return;
            string lockpath=SafeIO.Child(root,".update.lock");SafeIO.CheckAncestors(lockpath);
            using var exclusive=new FileStream(lockpath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            PruneLocked();
        }
        catch(IOException){}catch(UnauthorizedAccessException){}catch(InvalidDataException){}catch(JsonException){}
    }
    // Called only after committing a verified install or confirming the installed version is up to date.
    // Cleanup is optional; a locked/mutated slot cannot make the game or update fail.
    void PruneLocked()
    {
        try
        {
            if(GameRunning())return;
            var state=ReadState();
            if(state.Current is null||!ValidSlot(state.Current.Slot)||GetExe(state.Current)==null)return;
            SafeIO.CheckAncestors(root);
            string currentSlot=SafeIO.Child(root,state.Current.Slot);
            var slots=Directory.EnumerateDirectories(root,"version-*",SearchOption.TopDirectoryOnly)
                .Where(x=>ValidSlot(Path.GetFileName(x))&&!string.Equals(x,currentSlot,StringComparison.OrdinalIgnoreCase)).ToArray();
            if(slots.Length==0)return;
            if(Identify(currentSlot,state.Current.Slot,Scan(currentSlot),state.Current)==null)return;
            foreach(string slot in slots)
            {
                if(GameRunning())return;
                try{DeleteVerifiedSlot(slot,Path.GetFileName(slot));}
                catch(IOException){}catch(UnauthorizedAccessException){}catch(InvalidDataException){}catch(JsonException){}
            }
            if(!GameRunning()&&state.Previous is not null)SafeIO.AtomicJson(StatePath,new InstallState(state.Current,null));
        }
        catch(IOException){}catch(UnauthorizedAccessException){}catch(InvalidDataException){}catch(JsonException){}
    }
}

internal static class LegacyRetentionTests
{
    static void Assert(bool b,string text){if(!b)throw new IOException("TEST FAIL: "+text);}
    internal static async Task RunAsync(InstallStore store,string root,string log)
    {
        // Real Windows reparse point inside this isolated test tree, with a sentinel outside the candidate.
        string target=SafeIO.Child(root,"junction-target");Directory.CreateDirectory(target);
        string sentinel=SafeIO.Child(target,"sentinel.txt");File.WriteAllText(sentinel,"keep");
        string candidate=SafeIO.Child(root,"version-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(candidate);
        string link=SafeIO.Child(candidate,"link");
        try{Directory.CreateSymbolicLink(link,target);}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException)
        {
            using var process=Process.Start(new ProcessStartInfo("cmd.exe"){Arguments=$"/d /c mklink /J \"{link}\" \"{target}\"",UseShellExecute=false,CreateNoWindow=true})!;
            await process.WaitForExitAsync();
            Assert(process.ExitCode==0,"create test junction");
        }
        Assert(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint),"test reparse point");
        store.PruneObsolete();
        Assert(File.Exists(sentinel)&&Directory.Exists(candidate),"junction and target untouched");
        File.AppendAllText(log,"PASS junction/reparse target protection"+Environment.NewLine);
    }

    // Migrate old no-marker slots by matching complete historical archives (not by guessing ownership).
    internal static async Task RunLegacyAsync(string root,string log,string first,string second)
    {
        Assert(!Directory.Exists(root),"isolated test root");
        var st=new InstallStore(root,true,()=>false);
        var silent=new Progress<TransferProgress>();
        var v1=new GameVersion(0,14,0,"beta.1");var v2=new GameVersion(0,14,0,"beta.2");
        string a=SafeIO.Child(root,"version-"+Guid.NewGuid().ToString("N"));
        string b=SafeIO.Child(root,"version-"+Guid.NewGuid().ToString("N"));
        string c=SafeIO.Child(root,"version-"+Guid.NewGuid().ToString("N"));
        string modified=SafeIO.Child(root,"version-"+Guid.NewGuid().ToString("N"));
        string sha1,sha2;
        using(var f=File.OpenRead(first))sha1=Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant();
        using(var f=File.OpenRead(second))sha2=Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant();
        // These are actual release ZIPs, tested by extractor; remove only test-created markers to mimic v1.0.1.
        async Task<string> MakeLegacy(string zip,GameVersion ver,string hash,string dest)
        {
            // Extract to a disposable sub-install so it cannot prune previous fixtures.
            string sub=SafeIO.Child(root,"legacy-work-"+Guid.NewGuid().ToString("N"));
            var maker=new InstallStore(sub,true,()=>false);
            await maker.CommitZipAsync(zip,ver,hash,silent,CancellationToken.None);
            var made=maker.ReadState().Current!;
            string src=SafeIO.Child(sub,made.Slot);
            File.Delete(SafeIO.Child(src,".harborwatch-version.json"));
            Directory.Move(src,dest);
            return Path.GetFileName(dest);
        }
        await MakeLegacy(first,v1,sha1,a);await MakeLegacy(first,v1,sha1,b);
        await MakeLegacy(second,v2,sha2,c);await MakeLegacy(first,v1,sha1,modified);
        File.WriteAllText(SafeIO.Child(modified,"my-save.txt"),"keep");
        var current=new InstalledVersion(v2.ToString(),Path.GetFileName(c),sha2);
        var previous=new InstalledVersion(v1.ToString(),Path.GetFileName(a),sha1);
        SafeIO.AtomicJson(SafeIO.Child(root,"installed.json"),new InstallState(current,previous));
        st.PruneObsolete();
        Assert(!Directory.Exists(a)&&!Directory.Exists(b)&&Directory.Exists(c)&&File.Exists(SafeIO.Child(modified,"my-save.txt")),"legacy exact folders only removed");
        Assert(st.ReadState().Current==current&&st.ReadState().Previous is null,"legacy current remains and previous cleared");
        File.AppendAllText(log,"PASS real legacy beta.1/beta.2 cleanup incl untracked old version and modified slot"+Environment.NewLine);
    }
}

