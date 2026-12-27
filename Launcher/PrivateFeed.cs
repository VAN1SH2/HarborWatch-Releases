namespace HarborWatchLauncher;

// The owner shares a read-only synced folder containing just the ZIP and its checksum.
// No GitHub source access or credentials are required on the players' machines.
internal sealed record PrivatePackage(GameVersion Version,string Archive,string Digest)
{
    internal static PrivatePackage Latest(string directory,CancellationToken ct)
    {
        const string prefix="HarborWatch-Playtest-", suffix="-Windows-x64.zip";
        PrivatePackage? choice=null;
        foreach(string path in Directory.EnumerateFiles(directory,prefix+"*"+suffix,SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            string name=Path.GetFileName(path);
            if(name.Length<=prefix.Length+suffix.Length || !name.StartsWith(prefix,StringComparison.Ordinal) ||
                !name.EndsWith(suffix,StringComparison.Ordinal) ||
                !GameVersion.TryParse(name[prefix.Length..^suffix.Length],out var v) ||
                name!=prefix+v+suffix || choice!=null && v.CompareTo(choice.Version)<=0)continue;
            var zip=new FileInfo(path);
            var sum=new FileInfo(path+".sha256");
            if(!sum.Exists || sum.Length is < 65 or > 512 || zip.Length<=0 || zip.Length>ReleaseFeed.MaxArchive ||
                sum.LinkTarget!=null || zip.LinkTarget!=null)continue;
            string line=File.ReadAllText(sum.FullName).TrimEnd('\r','\n');
            if(line.Length!=66+name.Length || !line.EndsWith("  "+name,StringComparison.Ordinal) ||
                !ReleaseFeed.ValidHash(line[..64]))continue;
            choice=new(v,path,line[..64]);
        }
        return choice ?? throw new InvalidDataException("В папке теста пока нет готовой пары ZIP и SHA-256.");
    }
}

internal sealed partial class InstallStore
{
    internal async Task InstallPrivateAsync(PrivatePackage package,IProgress<TransferProgress> progress,CancellationToken ct)
    {
        if(!playtest)throw new InvalidOperationException("Выберите канал Steam Test.");
        string path=SafeIO.Child(root,".update.lock");
        SafeIO.CheckAncestors(path);
        using var exclusive=new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        await CommitZipAsync(package.Archive,package.Version,package.Digest,progress,ct);
    }
}
