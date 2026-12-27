using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HarborWatchLauncher;

internal sealed record InstalledVersion(string Version,string Slot,string Sha256);
internal sealed record InstallState(InstalledVersion? Current,InstalledVersion? Previous);
internal sealed record Settings(string Root, string? PrivateFeed=null, bool TestSelected=false);
internal static class SafeIO
{
    public static string Full(string path)=>Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    public static void CheckAncestors(string path)
    {
        for(string? p=Path.GetFullPath(path);p!=null;p=Path.GetDirectoryName(p))
            if((File.Exists(p)||Directory.Exists(p)) && File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Символьные ссылки и перенаправленные папки здесь не поддерживаются.");
    }
    public static string Child(string root,string relative)
    {
        string dest=Path.GetFullPath(Path.Combine(root,relative));
        if(!dest.StartsWith(Path.TrimEndingDirectorySeparator(root)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new IOException("Недопустимый путь.");
        return dest;
    }
    public static void AtomicJson<T>(string path,T obj)
    {
        CheckAncestors(path);
        string tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        using(var f=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            JsonSerializer.Serialize(f,obj); f.Flush(true);
        }
        if(File.Exists(path))File.Replace(tmp,path,null);
        else File.Move(tmp,path);
    }
}
internal sealed partial class InstallStore
{
    const string MarkerName=".harborwatch-launcher-install";
    const string MarkerValue="HarborWatchLauncher installation format 1";
    const string StateName="installed.json";
    const long MaxExtract=8L*1024*1024*1024;
    readonly string root;
    readonly bool playtest;
    readonly Func<bool>? testGameRunning;
    public string Root=>root;
    public InstallStore(string path,bool create,Func<bool>? testGameRunning=null,bool playtest=false)
    {
        root=SafeIO.Full(path);
        this.testGameRunning=testGameRunning;
        this.playtest=playtest;
        if(root.StartsWith(@"\\",StringComparison.Ordinal) || root.Length<4 || root.Length>180 || string.Equals(root,Path.GetPathRoot(root),StringComparison.OrdinalIgnoreCase))throw new IOException("Выберите отдельную локальную папку установки.");
        SafeIO.CheckAncestors(root);
        if(File.Exists(root))throw new IOException("Выбранный путь является файлом.");
        string marker=SafeIO.Child(root,MarkerName);
        if(!Directory.Exists(root)){if(!create)throw new DirectoryNotFoundException();Directory.CreateDirectory(root);}
        if(!File.Exists(marker))
        {
            if(!create || Directory.EnumerateFileSystemEntries(root).Any())throw new IOException("Папка не пуста и не принадлежит лаунчеру. Выберите другую папку.");
            using var f=new FileStream(marker,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            using var w=new StreamWriter(f);w.Write(MarkerValue);
        }
        SafeIO.CheckAncestors(marker);
        if(File.ReadAllText(marker)!=MarkerValue)throw new IOException("Папка не принадлежит HarborWatch Launcher.");
    }
    string StatePath=>SafeIO.Child(root,StateName);
    public InstallState ReadState()
    {
        SafeIO.CheckAncestors(StatePath);
        if(!File.Exists(StatePath))return new(null,null);
        return JsonSerializer.Deserialize<InstallState>(File.ReadAllText(StatePath)) ?? throw new InvalidDataException("Не удалось прочитать состояние установки.");
    }
    public static bool ValidSlot(string? s)=>s is not null && Regex.IsMatch(s,@"^version-[0-9a-f]{32}$");
    public string? GetExe(InstalledVersion? v)
    {
        if(v is null||!ValidSlot(v.Slot)||!GameVersion.TryParse(v.Version,out _)||!ReleaseFeed.ValidHash(v.Sha256))return null;
        string slot=SafeIO.Child(root,v.Slot);
        SafeIO.CheckAncestors(slot);
        string exe=SafeIO.Child(slot,"HarborWatch.exe");
        string data=SafeIO.Child(slot,"HarborWatch_Data");
        string unity=SafeIO.Child(slot,"UnityPlayer.dll");
        SafeIO.CheckAncestors(exe);SafeIO.CheckAncestors(data);SafeIO.CheckAncestors(unity);
        return File.Exists(exe)&&File.Exists(unity)&&Directory.Exists(data)&&MatchesChannel(slot,v.Version) ? exe : null;
    }
    bool MatchesChannel(string slot,string version)
    {
        string marker=SafeIO.Child(slot,"HarborWatch.playtest");
        SafeIO.CheckAncestors(marker);
        if(!playtest)return !File.Exists(marker);
        if(!File.Exists(marker)||new FileInfo(marker).Length>90||File.ReadAllText(marker)!=version)return false;
        string sdk=SafeIO.Child(slot,"HarborWatch_Data/Plugins/x86_64/steam_api64.dll");
        string binding=SafeIO.Child(slot,"HarborWatch_Data/Managed/com.rlabrecque.steamworks.net.dll");
        SafeIO.CheckAncestors(sdk);SafeIO.CheckAncestors(binding);
        return File.Exists(sdk)&&File.Exists(binding);
    }
    public InstalledVersion? Playable(InstallState s) => GetExe(s.Current)!=null?s.Current:GetExe(s.Previous)!=null?s.Previous:null;
    public bool GameRunning()
    {
        if(testGameRunning is not null)return testGameRunning();
        // Never replace an active game; even if its location is inaccessible, wait for the user to close it.
        var processes=Process.GetProcessesByName("HarborWatch");
        try{return processes.Length>0;}finally{foreach(var p in processes)p.Dispose();}
    }
    public void Play()
    {
        var s=ReadState();
        string? exe=GetExe(Playable(s));
        if(exe==null)throw new IOException("Игра ещё не установлена.");
        Process.Start(new ProcessStartInfo(exe){UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(exe)!});
    }
    public async Task UpdateAsync(Package pkg,ReleaseFeed feed,IProgress<TransferProgress> progress,CancellationToken ct)
    {
        if(GameRunning())throw new IOException("Закройте HarborWatch перед обновлением.");
        string lockpath=SafeIO.Child(root,".update.lock");SafeIO.CheckAncestors(lockpath);
        using var exclusive=new FileStream(lockpath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        string stage=SafeIO.Child(root,"stage-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(stage);
        try
        {
            string zip=SafeIO.Child(stage,"game.zip");
            var expected=await feed.ExpectedHashAsync(pkg,ct);
            await feed.DownloadAsync(pkg,zip,progress,ct);
            await CommitZipAsync(zip,pkg.Version,expected,progress,ct);
        }
        finally { CleanStage(stage); }
    }
    internal async Task CommitZipAsync(string zip,GameVersion version,string expected,IProgress<TransferProgress> progress,CancellationToken ct)
    {
        if(!ReleaseFeed.ValidHash(expected))throw new InvalidDataException("Некорректная контрольная сумма SHA-256.");
        if(GameRunning())throw new IOException("Закройте HarborWatch перед обновлением.");
        var state=ReadState();var old=Playable(state);
        if(old is not null && GameVersion.TryParse(old.Version,out var oldVersion)&&oldVersion.CompareTo(version)>0)throw new IOException("Установлена более новая версия; понижение версии запрещено.");
        progress.Report(new("Проверка SHA-256"));
        await using(var stream=new FileStream(zip,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            var actual=Convert.ToHexString(await SHA256.HashDataAsync(stream,ct));
            if(!actual.Equals(expected,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Проверка SHA-256 не прошла. Старая версия сохранена.");
            stream.Position=0;
            string stage=SafeIO.Child(root,"stage-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            string slotName="version-"+Guid.NewGuid().ToString("N");
            string slot=SafeIO.Child(root,slotName);
            try
            {
                var inventory=await ExtractAsync(stream,stage,progress,ct);
                if(!File.Exists(SafeIO.Child(stage,"HarborWatch.exe"))||!File.Exists(SafeIO.Child(stage,"UnityPlayer.dll"))||!Directory.Exists(SafeIO.Child(stage,"HarborWatch_Data")))throw new InvalidDataException("В архиве отсутствуют обязательные файлы игры.");
                ct.ThrowIfCancellationRequested();
                if(GameRunning())throw new IOException("Закройте игру перед завершением обновления.");
                SafeIO.CheckAncestors(stage);SafeIO.CheckAncestors(slot);
                if(!MatchesChannel(stage,version.ToString()))throw new InvalidDataException("Сборка не соответствует выбранному каналу.");
                var installed=new InstalledVersion(version.ToString(),slotName,expected.ToLowerInvariant());
                WriteSlotManifest(stage,new SlotManifest(1,installed,inventory));
                // Install to a new slot. Old slot and its state survive all download and extraction failures.
                Directory.Move(stage,slot);
                SafeIO.AtomicJson(StatePath,new InstallState(installed,null));
                PruneLocked();
                progress.Report(new("Готово",1,1));
            }
            finally{CleanStage(stage);}
        }
    }
    static bool ValidPart(string s)
    {
        if(s.Length==0||s is "." or ".."||s.EndsWith(' ')||s.EndsWith('.')||s.Any(ch=>char.IsControl(ch)||ch is '<' or '>' or ':' or '"' or '|' or '?' or '*' or '\\'))return false;
        string stem=s.Split('.')[0];
        return !Regex.IsMatch(stem,@"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    }
    static async Task<FileProof[]> ExtractAsync(Stream input,string stage,IProgress<TransferProgress> progress,CancellationToken ct)
    {
        using var archive=new ZipArchive(input,ZipArchiveMode.Read,true);
        if(archive.Entries.Count==0||archive.Entries.Count>50_000)throw new InvalidDataException("Неожиданное количество файлов в архиве.");
        long total=0,done=0;
        foreach(var e in archive.Entries)
        {
            if(e.Length<0||e.Length>MaxExtract-total)throw new InvalidDataException("Архив слишком большой.");
            total+=e.Length;
        }
        var files=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<FileProof> inventory=[];
        var all=archive.Entries;
        bool wrapped=all.All(e=>e.FullName=="HarborWatch/"||e.FullName.StartsWith("HarborWatch/",StringComparison.Ordinal));
        var buffer=new byte[131072];long last=0;
        foreach(var entry in all)
        {
            ct.ThrowIfCancellationRequested();
            string name=entry.FullName;
            bool folder=name.EndsWith('/');
            if(name.StartsWith('/')||name.Contains('\\')||((entry.ExternalAttributes>>16)&0xf000) is 0xa000 or 0x6000 or 0x2000 or 0x1000 or 0xc000 || ((FileAttributes)entry.ExternalAttributes).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Архив содержит недопустимую ссылку или путь.");
            if(wrapped){if(name=="HarborWatch/")continue;name=name["HarborWatch/".Length..];}
            if(folder)name=name[..^1];
            string[] parts=name.Split('/');
            if(parts.Any(p=>!ValidPart(p))||string.Equals(parts[0],SlotManifestName,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Недопустимое имя файла в архиве.");
            string target=SafeIO.Child(stage,Path.Combine(parts));
            if(target.Length>240)throw new InvalidDataException("Слишком длинный путь; выберите папку ближе к корню диска.");
            if(!files.Add(target))throw new InvalidDataException("Повторяющийся путь в архиве.");
            SafeIO.CheckAncestors(target);
            if(folder){if(entry.Length!=0)throw new InvalidDataException("Некорректная папка.");Directory.CreateDirectory(target);continue;}
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var s=entry.Open();
            await using var dest=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None,131072,true);
            long count=0;
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while(true)
            {
                int n=await s.ReadAsync(buffer,ct);if(n==0)break;count+=n;done+=n;hash.AppendData(buffer,0,n);
                if(count>entry.Length||done>MaxExtract)throw new InvalidDataException("Некорректный размер распакованного файла.");
                await dest.WriteAsync(buffer.AsMemory(0,n),ct);
                if(done-last>=512*1024){progress.Report(new("Установка",done,total));last=done;}
            }
            if(count!=entry.Length)throw new InvalidDataException("Файл распакован не полностью.");
            inventory.Add(new FileProof(string.Join("/",parts),count,Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()));
        }
        return inventory.ToArray();
    }
    void CleanStage(string stage)
    {
        // Delete only unique staging areas generated by this instance, never a game slot or arbitrary chosen folder.
        if(!Directory.Exists(stage))return;
        try
        {
            if(Regex.IsMatch(Path.GetFileName(stage),@"^stage-[0-9a-f]{32}$") &&
                string.Equals(Path.GetDirectoryName(stage),root,StringComparison.OrdinalIgnoreCase))
            {
                SafeIO.CheckAncestors(stage);
                foreach(var p in Directory.EnumerateFileSystemEntries(stage,"*",new EnumerationOptions{RecurseSubdirectories=true,AttributesToSkip=0,IgnoreInaccessible=false}))
                    if(File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))return;
                Directory.Delete(stage,true);
            }
        }
        catch(IOException){}catch(UnauthorizedAccessException){}
    }
}
