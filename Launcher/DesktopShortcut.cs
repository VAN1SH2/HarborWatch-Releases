using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace HarborWatchLauncher;

internal sealed record ShortcutResult(string Target,string Shortcut);
internal static class DesktopShortcut
{
    const string Marker=".harborwatch-launcher-app";
    const string Format="HarborWatchLauncher application installation format 1";
    const string ExeName="HarborWatchLauncher.exe";
    public static ShortcutResult EnsureCurrent()
    {
        string app=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"HarborWatchLauncher","app");
        string desk=Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string source=Environment.ProcessPath??throw new IOException("Не удалось определить путь лаунчера.");
        return Ensure(source,app,desk);
    }
    static Version FileVersion(string file)
    {
        var info=FileVersionInfo.GetVersionInfo(file);
        // Only our executable may be replaced inside the dedicated marked directory.
        if(!string.Equals(info.ProductName,"HarborWatchLauncher",StringComparison.Ordinal)
            || !Version.TryParse(info.FileVersion,out var version))
            throw new IOException("В папке лаунчера найден неизвестный файл. Он не был изменён.");
        return version;
    }
    static string Hash(string path)
    {
        using var s=File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s));
    }
    static string PrepareStable(string source,string app)
    {
        source=SafeIO.Full(source);app=SafeIO.Full(app);
        if(!File.Exists(source))throw new FileNotFoundException("Не найден файл лаунчера.",source);
        SafeIO.CheckAncestors(app);
        if(File.Exists(app))throw new IOException("Путь приложения уже занят файлом.");
        Directory.CreateDirectory(app);
        string marker=SafeIO.Child(app,Marker);
        if(!File.Exists(marker))
        {
            if(Directory.EnumerateFileSystemEntries(app).Any())throw new IOException("Папка приложения не принадлежит лаунчеру. Файлы не изменены.");
            using var f=new FileStream(marker,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            using var w=new StreamWriter(f);w.Write(Format);
        }
        SafeIO.CheckAncestors(marker);
        if(File.ReadAllText(marker)!=Format)throw new IOException("Неизвестный формат папки лаунчера.");
        string stable=SafeIO.Child(app,ExeName);
        SafeIO.CheckAncestors(stable);
        if(string.Equals(source,stable,StringComparison.OrdinalIgnoreCase))return stable;
        Version sourceVersion=FileVersion(source);
        if(File.Exists(stable))
        {
            Version current=FileVersion(stable);
            if(current>=sourceVersion)return stable; // Never downgrade or rewrite the same version.
        }
        string temp=SafeIO.Child(app,"copy-"+Guid.NewGuid().ToString("N")+".tmp");
        try
        {
            File.Copy(source,temp,false);
            if(!string.Equals(Hash(source),Hash(temp),StringComparison.OrdinalIgnoreCase))
                throw new IOException("Не удалось проверить сохранённую копию лаунчера.");
            if(File.Exists(stable))
            {
                SafeIO.CheckAncestors(stable);
                // If the stable app is running or locked by another process, replacement fails safely.
                if(FileVersion(stable)<sourceVersion)File.Replace(temp,stable,null);
            }
            else File.Move(temp,stable,false);
        }
        finally
        {
            if(File.Exists(temp))File.Delete(temp);
        }
        if(!File.Exists(stable))throw new IOException("Не удалось сохранить лаунчер.");
        return stable;
    }
    public static ShortcutResult Ensure(string source,string app,string desktop)
    {
        if(string.IsNullOrWhiteSpace(desktop))throw new IOException("Windows не сообщила путь рабочего стола.");
        string stable=PrepareStable(source,app);
        desktop=SafeIO.Full(desktop);
        // DesktopDirectory is the Windows known folder, including redirected OneDrive Desktop.
        // Do not reject a valid known-folder redirect. Never overwrite a preexisting external shortcut.
        Directory.CreateDirectory(desktop);
        foreach(string name in new[]{"HarborWatch.lnk","HarborWatch Launcher.lnk"})
        {
            string link=SafeIO.Child(desktop,name);
            if(Path.Exists(link))
            {
                if(File.Exists(link)&&!File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint))
                {
                    try
                    {
                        if(string.Equals(SafeIO.Full(ReadShortcut(link).Target),stable,StringComparison.OrdinalIgnoreCase))
                            return new(stable,link);
                    }
                    catch(Exception){} // An unrelated/broken shortcut is not ours to overwrite.
                }
                continue;
            }
            string temp=SafeIO.Child(desktop,".HarborWatch-"+Guid.NewGuid().ToString("N")+".lnk");
            try
            {
                WriteShortcut(temp,stable);
                if(!string.Equals(SafeIO.Full(ReadShortcut(temp).Target),stable,StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Windows не сохранила корректный ярлык.");
                File.Move(temp,link,false);
                return new(stable,link);
            }
            finally{if(File.Exists(temp))File.Delete(temp);}
        }
        throw new IOException("На рабочем столе уже существуют ярлыки HarborWatch с другими целями. Они не изменены.");
    }
    internal static (string Target,string Icon) ReadShortcut(string path)
    {
        object? shell=null,lnk=null;
        try
        {
            var type=Type.GetTypeFromProgID("WScript.Shell")??throw new IOException("Windows не поддерживает создание ярлыка.");
            shell=Activator.CreateInstance(type)??throw new IOException("Не удалось открыть Windows Shell.");
            lnk=((dynamic)shell).CreateShortcut(path);
            return ((string)((dynamic)lnk).TargetPath,(string)((dynamic)lnk).IconLocation);
        }
        finally
        {
            if(lnk is not null&&Marshal.IsComObject(lnk))Marshal.FinalReleaseComObject(lnk);
            if(shell is not null&&Marshal.IsComObject(shell))Marshal.FinalReleaseComObject(shell);
        }
    }
    static void WriteShortcut(string path,string target)
    {
        object? shell=null,lnk=null;
        try
        {
            var type=Type.GetTypeFromProgID("WScript.Shell")??throw new IOException("Windows не поддерживает создание ярлыка.");
            shell=Activator.CreateInstance(type)??throw new IOException("Не удалось открыть Windows Shell.");
            lnk=((dynamic)shell).CreateShortcut(path);
            dynamic shortcut=lnk;
            shortcut.TargetPath=target;
            shortcut.WorkingDirectory=Path.GetDirectoryName(target);
            shortcut.Description="HarborWatch — запуск и обновления игры";
            shortcut.IconLocation=target+",0";
            shortcut.Save();
        }
        finally
        {
            if(lnk is not null&&Marshal.IsComObject(lnk))Marshal.FinalReleaseComObject(lnk);
            if(shell is not null&&Marshal.IsComObject(shell))Marshal.FinalReleaseComObject(shell);
        }
    }
    internal static void Test(string root,string log,string oldLauncher,string liveInstall)
    {
        void Require(bool ok,string msg){if(!ok)throw new Exception("TEST FAIL: "+msg);File.AppendAllText(log,"PASS "+msg+Environment.NewLine);}
        if(Path.Exists(root))throw new IOException("Test root must be new.");
        Directory.CreateDirectory(root);
        string desktop=SafeIO.Child(root,"desktop");Directory.CreateDirectory(desktop);
        string app=SafeIO.Child(root,"app");
        string firstDownload=SafeIO.Child(root,"old-download.exe");
        string newDownload=SafeIO.Child(root,"new-download.exe");
        File.Copy(oldLauncher,firstDownload);
        File.Copy(Environment.ProcessPath!,newDownload);
        var first=Ensure(firstDownload,app,desktop);
        Require(Path.GetFileName(first.Shortcut)=="HarborWatch.lnk"&&File.Exists(first.Target)&&Hash(first.Target)==Hash(firstDownload),"desktop link to independently installed launcher");
        var target=ReadShortcut(first.Shortcut);
        Require(string.Equals(SafeIO.Full(target.Target),first.Target,StringComparison.OrdinalIgnoreCase)&&target.Icon.StartsWith(first.Target,StringComparison.OrdinalIgnoreCase),"native .lnk target and icon");
        var updated=Ensure(newDownload,app,desktop);
        Require(updated.Target==first.Target&&updated.Shortcut==first.Shortcut&&Hash(updated.Target)==Hash(newDownload),"launcher version upgraded in same stable location");
        File.Delete(firstDownload);File.Delete(newDownload);
        Require(!File.Exists(firstDownload)&&!File.Exists(newDownload)&&File.Exists(updated.Target),"download file may be deleted");
        var same=Ensure(updated.Target,app,desktop);
        Require(same==updated,"launch from stable path is idempotent");
        var resolved=ReadShortcut(updated.Shortcut);
        var start=new ProcessStartInfo(resolved.Target){UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden};
        start.ArgumentList.Add("--smoke-ui");start.ArgumentList.Add(liveInstall);string childLog=log+"-stable-ui.log";start.ArgumentList.Add(childLog);
        using var process=Process.Start(start)??throw new Exception("Cannot start installed launcher");
        Require(process.WaitForExit(60000)&&process.ExitCode==0&&File.ReadAllText(childLog).Contains("Play enabled=True"),"shortcut target launches native app after source deletion");
        string otherDesktop=SafeIO.Child(root,"desktop-conflict");Directory.CreateDirectory(otherDesktop);
        string unrelated=SafeIO.Child(otherDesktop,"HarborWatch.lnk");File.WriteAllText(unrelated,"unrelated");
        var alternate=Ensure(updated.Target,app,otherDesktop);
        Require(File.ReadAllText(unrelated)=="unrelated"&&Path.GetFileName(alternate.Shortcut)=="HarborWatch Launcher.lnk","unrelated existing shortcut preserved");
        string foreign=SafeIO.Child(root,"foreign-app");Directory.CreateDirectory(foreign);string data=SafeIO.Child(foreign,ExeName);File.WriteAllText(data,"unrelated executable");
        try{Ensure(updated.Target,foreign,desktop);throw new Exception("Unrelated app overwritten");}catch(IOException){}
        Require(File.ReadAllText(data)=="unrelated executable","unrelated existing launcher file preserved");
        Require(!string.IsNullOrWhiteSpace(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),"Windows known Desktop folder resolves (not modified)");
    }
}
