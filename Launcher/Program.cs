using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace HarborWatchLauncher;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if(args.Length==5 && args[0]=="--legacy-retention-test")
        {
            try{LegacyRetentionTests.RunLegacyAsync(args[1],args[2],args[3],args[4]).GetAwaiter().GetResult();Environment.ExitCode=0;}
            catch(Exception e){File.AppendAllText(args[2],e.ToString());Environment.ExitCode=1;}
            return;
        }
        if(args.Length==5 && args[0]=="--shortcut-test")
        {
            try{DesktopShortcut.Test(args[1],args[2],args[3],args[4]);Environment.ExitCode=0;}
            catch(Exception e){File.AppendAllText(args[2],e.ToString());Environment.ExitCode=1;}
            return;
        }
        if(args.Length==3 && args[0]=="--smoke-ui")
        {
            ApplicationConfiguration.Initialize();
            using var form=new LauncherForm(args[1]);
            var timer=new System.Windows.Forms.Timer {Interval=100};
            var start=Stopwatch.StartNew();
            timer.Tick+=(_,_)=>{
                if(!form.IsBusy || start.Elapsed>TimeSpan.FromSeconds(45))
                {
                    timer.Stop();
                    bool ok=form.ReadyForPlay;
                    using var bmp=new Bitmap(form.ClientSize.Width,form.ClientSize.Height);
                    form.DrawToBitmap(bmp,new Rectangle(Point.Empty,form.ClientSize));
                    bmp.Save(args[2]+".png",System.Drawing.Imaging.ImageFormat.Png);
                    File.WriteAllText(args[2],$"Native WinForms UI: {form.CurrentStatus}, Play enabled={ok}");
                    Environment.ExitCode=ok?0:1; form.Close();
                }
            };
            timer.Start();Application.Run(form);return;
        }
        if(args.Length==3 && (args[0]=="--self-test"||args[0]=="--integration-test"))
        {
            try{TestRunner.RunAsync(args[0]=="--integration-test",args[1],args[2]).GetAwaiter().GetResult();Environment.ExitCode=0;}
            catch(Exception e){File.AppendAllText(args[2],e.ToString());Environment.ExitCode=1;}
            return;
        }
        using var mutex=new Mutex(true,@"Local\HarborWatchLauncher.1",out bool first);
        if(!first){MessageBox.Show("Лаунчер уже запущен.","HarborWatch");return;}
        ApplicationConfiguration.Initialize();
        Application.Run(new LauncherForm());
    }
}

internal sealed class LauncherForm : Form
{
    static readonly Color Navy=Color.FromArgb(12,30,42), PanelColor=Color.FromArgb(22,45,57), Cream=Color.FromArgb(246,239,216), Muted=Color.FromArgb(163,188,193), Accent=Color.FromArgb(231,180,102);
    readonly Label title=new(), subtitle=new(), version=new(), status=new(), detail=new(), location=new();
    readonly Button play=new(), choose=new(), update=new(), cancel=new();
    readonly ProgressBar bar=new();
    readonly string configPath=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"HarborWatchLauncher","settings.json");
    InstallStore? store;
    readonly CheckBox testChannel=new(){Text="Steam Test",AutoSize=true,Anchor=AnchorStyles.Left};
    readonly Button feedFolder=new();
    string? normalRoot,privateFeed;
    bool switching;
    bool IsTest=>testChannel.Checked;
    CancellationTokenSource? active;
    bool closing;
    readonly bool smokeMode;
    public bool IsBusy=>active is not null;
    public bool ReadyForPlay=>play.Enabled;
    public string CurrentStatus=>status.Text;
    public LauncherForm(string? smokeRoot=null)
    {
        smokeMode=smokeRoot!=null;
        Text="HarborWatch Launcher";StartPosition=FormStartPosition.CenterScreen;
        if(Environment.ProcessPath is string exePath) Icon=System.Drawing.Icon.ExtractAssociatedIcon(exePath);
        ClientSize=new Size(680,460);MinimumSize=new Size(620,480);
        Font=new Font("Segoe UI",10);BackColor=Navy;ForeColor=Cream;
        AutoScaleMode=AutoScaleMode.Dpi;
        var grid=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(28,18,28,20),ColumnCount=1,RowCount=7,BackColor=Navy};
        grid.ColumnStyles.Add(new(SizeType.Percent,100));
        grid.RowStyles.Add(new(SizeType.Absolute,85));grid.RowStyles.Add(new(SizeType.Absolute,55));grid.RowStyles.Add(new(SizeType.Absolute,75));grid.RowStyles.Add(new(SizeType.Absolute,30));grid.RowStyles.Add(new(SizeType.Percent,100));grid.RowStyles.Add(new(SizeType.Absolute,52));grid.RowStyles.Add(new(SizeType.Absolute,40));
        Controls.Add(grid);
        var head=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Margin=new(0)};
        head.RowStyles.Add(new(SizeType.Absolute,49));head.RowStyles.Add(new(SizeType.Percent,100));head.Controls.Add(title,0,0);head.Controls.Add(subtitle,0,1);grid.Controls.Add(head,0,0);
        SetLabel(title,"HARBORWATCH",26,Accent,true);SetLabel(subtitle,"МОРСКОЕ ПРИКЛЮЧЕНИЕ  •  ЛАУНЧЕР 1.1.0",10,Muted,true);
        var loc=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,BackColor=PanelColor,Padding=new(12,4,8,4)};
        loc.ColumnStyles.Add(new(SizeType.Percent,100));loc.ColumnStyles.Add(new(SizeType.Absolute,126));
        SetLabel(location,"Папка игры не выбрана",10,Cream);location.AutoEllipsis=true;
        StyleButton(choose,"Изменить…",false);choose.Click+=async(_,_)=>await ChooseAsync();
        loc.Controls.Add(location,0,0);loc.Controls.Add(choose,1,0);grid.Controls.Add(loc,0,1);
        var info=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=2,ColumnCount=1,Padding=new(4,8,4,0)};
        info.RowStyles.Add(new(SizeType.Absolute,34));info.RowStyles.Add(new(SizeType.Percent,100));
        SetLabel(status,"Готов к установке",15,Cream,true);SetLabel(version,"Установленная версия: —",10,Muted);
        info.Controls.Add(status,0,0);info.Controls.Add(version,0,1);grid.Controls.Add(info,0,2);
        bar.Dock=DockStyle.Fill;bar.Margin=new(6,5,6,6);bar.Style=ProgressBarStyle.Continuous;bar.Maximum=1000;grid.Controls.Add(bar,0,3);
        SetLabel(detail,"Выбери папку, чтобы скачать игру.",10,Muted);detail.Padding=new(4,3,4,0);detail.TextAlign=ContentAlignment.TopLeft;grid.Controls.Add(detail,0,4);
        var actions=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=3,RowCount=1,Margin=new(0)};
        actions.ColumnStyles.Add(new(SizeType.Percent,48));actions.ColumnStyles.Add(new(SizeType.Percent,35));actions.ColumnStyles.Add(new(SizeType.Percent,17));
        StyleButton(play,"ИГРАТЬ",true);StyleButton(update,"Проверить обновления",false);StyleButton(cancel,"Отмена",false);
        play.Click+=(_,_)=>{try{if(store?.GameRunning()==true){status.Text="HarborWatch уже запущен";return;}store?.Play();status.Text="Игра запущена";}catch(Exception e){ShowError(e);}};
        update.Click+=async(_,_)=>{if(store==null)await ChooseAsync();else await RefreshAsync();};
        cancel.Click+=(_,_)=>active?.Cancel();
        actions.Controls.Add(play,0,0);actions.Controls.Add(update,1,0);actions.Controls.Add(cancel,2,0);grid.Controls.Add(actions,0,5);
        var footer=new LinkLabel{Text="Официальные релизы на GitHub  ↗",Dock=DockStyle.Fill,LinkColor=Muted,ActiveLinkColor=Accent,VisitedLinkColor=Muted,TextAlign=ContentAlignment.MiddleLeft,Padding=new(4,6,0,0)};
        footer.LinkClicked+=(_,_)=>Process.Start(new ProcessStartInfo("https://github.com/VAN1SH2/HarborWatch-Releases/releases"){UseShellExecute=true});
        var channels=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=3,RowCount=1,Margin=new(0)};
        channels.ColumnStyles.Add(new(SizeType.Percent,100));
        channels.ColumnStyles.Add(new(SizeType.Absolute,128));
        channels.ColumnStyles.Add(new(SizeType.Absolute,152));
        channels.Controls.Add(footer,0,0);channels.Controls.Add(testChannel,1,0);
        StyleButton(feedFolder,"Папка теста…",false);channels.Controls.Add(feedFolder,2,0);
        grid.Controls.Add(channels,0,6);
        testChannel.CheckedChanged+=async(_,_)=>{if(!switching)await SwitchChannelAsync();};
        feedFolder.Click+=async(_,_)=>{
            try{if(SelectFeed()){SaveSettings();if(store==null)await ChooseAsync();else await RefreshAsync();}}
            catch(Exception ex){ShowError(ex);}
        };
        SetBusy(false);
        if(smokeRoot!=null)
        {
            store=new InstallStore(smokeRoot,false);
            StartPosition=FormStartPosition.Manual;Location=new Point(-3000,-3000);ShowInTaskbar=false;
            Shown+=async(_,_)=>await RefreshAsync();
        }
        else Shown+=async(_,_)=>{TryReadSettings();if(store!=null)await RefreshAsync();else await ChooseAsync();};
        FormClosing+=(_,e)=>{closing=true;if(active is not null){active.Cancel();e.Cancel=true;}};
    }
    static void SetLabel(Label l,string text,float size,Color color,bool bold=false){l.Text=text;l.Dock=DockStyle.Fill;l.TextAlign=ContentAlignment.MiddleLeft;l.ForeColor=color;l.Font=new Font("Segoe UI",size,bold?FontStyle.Bold:FontStyle.Regular);l.Margin=new(0);}
    static void StyleButton(Button b,string text,bool primary)
    {
        b.Text=text;b.Dock=DockStyle.Fill;b.Margin=new(3);b.FlatStyle=FlatStyle.Flat;b.FlatAppearance.BorderSize=0;
        b.BackColor=primary?Accent:Color.FromArgb(43,77,88);b.ForeColor=primary?Navy:Cream;b.Font=new Font("Segoe UI",primary?13:10,FontStyle.Bold);b.UseVisualStyleBackColor=false;
        b.Cursor=Cursors.Hand;
    }
    void TryReadSettings()
    {
        try
        {
            if(!File.Exists(configPath))return;
            var saved=JsonSerializer.Deserialize<Settings>(File.ReadAllText(configPath));
            if(saved is not null)
            {
                normalRoot=SafeIO.Full(saved.Root);privateFeed=saved.PrivateFeed;
                switching=true;testChannel.Checked=saved.TestSelected && !string.IsNullOrEmpty(privateFeed);switching=false;
                store=OpenStore(normalRoot,false);SetBusy(false);
            }
        }
        catch(Exception e){store=null;ShowError(e);}
    }
    InstallStore OpenStore(string normal,bool create)
        =>new(IsTest ? normal+"-SteamTest" : normal,create,playtest:IsTest);
    void SaveSettings()
    {
        if(normalRoot==null)return;
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        SafeIO.AtomicJson(configPath,new Settings(normalRoot,privateFeed,IsTest));
    }
    bool SelectFeed()
    {
        using var dlg=new FolderBrowserDialog{Description="Выбери доверенную папку от автора игры с тестовыми ZIP и SHA-256. При запуске лаунчер проверит обновления.",UseDescriptionForTitle=true};
        if(dlg.ShowDialog(this)!=DialogResult.OK)return false;
        privateFeed=dlg.SelectedPath;return true;
    }
    async Task SwitchChannelAsync()
    {
        bool previous=!IsTest;
        var prior=store;
        try
        {
            if(IsTest && privateFeed==null && !SelectFeed())
            {switching=true;testChannel.Checked=previous;switching=false;SetBusy(false);return;}
            if(normalRoot==null){await ChooseAsync();return;}
            store=OpenStore(normalRoot,true);
            SaveSettings();SetBusy(false);
            await RefreshAsync();
        }
        catch(Exception e)
        {
            store=prior;switching=true;testChannel.Checked=previous;switching=false;SetBusy(false);ShowError(e);
        }
    }
    async Task ChooseAsync()
    {
        if(active!=null)return;
        using var dlg=new FolderBrowserDialog{Description=IsTest?"Выбери родительскую папку для установки HarborWatch-SteamTest.":"Выбери родительскую папку для установки HarborWatch.",UseDescriptionForTitle=true,
            SelectedPath=store is null?Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData):Path.GetDirectoryName(store.Root)!};
        if(dlg.ShowDialog(this)!=DialogResult.OK){SetBusy(false);return;}
        try
        {
            string target=Path.Combine(dlg.SelectedPath,"HarborWatch");
            var selected=OpenStore(target,true);
            normalRoot=SafeIO.Full(target);
            SaveSettings();
            store=selected;
            await RefreshAsync();
        }
        catch(Exception e){ShowError(e);SetBusy(false);}
    }
    void SetBusy(bool busy)
    {
        testChannel.Enabled=!busy;feedFolder.Enabled=IsTest&&!busy;
        choose.Enabled=!busy;update.Enabled=!busy;cancel.Enabled=busy;
        location.Text=store?.Root??"Папка игры не выбрана";update.Text=store==null?"Установить":"Проверить обновления";
        try
        {
            var state=store?.ReadState();var v=state is null?null:store!.Playable(state);
            play.Enabled=!busy&&v!=null;
            bool previous=v is not null && state?.Current!=v;
            version.Text=v is null?"Установленная версия: —":$"Установленная версия: {v.Version}"+(previous?" (резервная)":"");
        }
        catch(Exception){play.Enabled=false;version.Text="Состояние установки недоступно";}
    }
    void ShowError(Exception e)
    {
        status.Text="Не удалось завершить операцию";detail.Text=e.Message+"\nЕсли игра уже установлена, её можно запустить без обновления.";
    }
    void Report(TransferProgress p)
    {
        if(IsDisposed||closing)return;
        status.Text=p.Stage;
        bool determinate=p.Total>0;
        bar.Style=determinate?ProgressBarStyle.Continuous:ProgressBarStyle.Marquee;
        if(determinate)
        {
            bar.Value=(int)Math.Clamp(p.Done*1000d/p.Total,0,1000);
            detail.Text=p.Stage=="Готово"?"Игра установлена. Приятного плавания!":$"{p.Done/1048576d:F1} / {p.Total/1048576d:F1} МБ • {p.Done*100d/p.Total:F0}%";
        }
        else detail.Text="Проверяю целостность скачанного архива…";
    }
    async Task RefreshAsync()
    {
        if(store is null||active is not null)return;
        active=new();var ct=active.Token;SetBusy(true);bar.Style=ProgressBarStyle.Marquee;
        try
        {
            if(IsTest)
            {
                if(string.IsNullOrEmpty(privateFeed))throw new IOException("Сначала выбери папку теста.");
                status.Text="Проверяю Steam Test";detail.Text=privateFeed;
                var pkg=await Task.Run(()=>PrivatePackage.Latest(privateFeed!,ct),ct);
                var current=store.Playable(store.ReadState());
                if(current!=null && GameVersion.TryParse(current.Version,out var testVersion) && testVersion.CompareTo(pkg.Version)>=0)
                {status.Text="Steam Test готов";detail.Text="Открой Steam перед запуском. Приглашения принимаются в главном меню.";bar.Value=1000;return;}
                if(store.GameRunning())throw new IOException("Закройте HarborWatch для установки тестовой версии.");
                var delivery=new Progress<TransferProgress>(Report);
                await Task.Run(()=>store.InstallPrivateAsync(pkg,delivery,ct),ct);
                status.Text="Steam Test установлен";detail.Text="Открой Steam и нажми «Играть».";return;
            }
            status.Text="Проверяю версию на GitHub";detail.Text="Не требуется вход в GitHub или установка Unity.";
            var s=store.ReadState();
            using var feed=new ReleaseFeed();
            using var checkDeadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            checkDeadline.CancelAfter(TimeSpan.FromSeconds(15));
            var latest=await feed.LatestAsync(checkDeadline.Token);
            var installed=store.Playable(s);
            if(installed!=null&&GameVersion.TryParse(installed.Version,out var installedVersion)&&installedVersion.CompareTo(latest.Version)>=0)
            {await Task.Run(()=>store.PruneObsolete(),ct);status.Text="Установлена актуальная версия";detail.Text=$"Последняя опубликованная сборка: {latest.Version}. Можно играть.";bar.Style=ProgressBarStyle.Continuous;bar.Value=1000;return;}
            detail.Text=$"Новая версия: {latest.Version}. Размер: {latest.Size/1048576d:F1} МБ.";
            if(store.GameRunning()){status.Text="Найдена новая версия";detail.Text+=" Закройте игру и повторите проверку.";return;}
            var progress=new Progress<TransferProgress>(Report);
            await Task.Run(()=>store.UpdateAsync(latest,feed,progress,ct),ct);
            status.Text="Игра готова";detail.Text=$"Версия {latest.Version} установлена. Приятного плавания!";bar.Style=ProgressBarStyle.Continuous;bar.Value=1000;
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested)
        {status.Text="GitHub не отвечает";detail.Text="Не удалось проверить обновления. Установленная игра доступна офлайн.";bar.Value=0;}
        catch(OperationCanceledException){status.Text="Загрузка отменена";detail.Text="Предыдущая версия сохранена.";bar.Value=0;}
        catch(Exception e){ShowError(e);bar.Value=0;}
        finally
        {
            active.Dispose();active=null;bar.Style=ProgressBarStyle.Continuous;
            SetBusy(false);
            if(!closing&&!smokeMode&&play.Enabled)
            {
                try
                {
                    var shortcut=DesktopShortcut.EnsureCurrent();
                    detail.Text+="\nЯрлык «"+Path.GetFileNameWithoutExtension(shortcut.Shortcut)+"» на рабочем столе готов.";
                }
                catch(Exception ex)
                {
                    detail.Text+="\nНе удалось создать ярлык: "+ex.Message;
                }
            }
            if(closing)Close();
        }
    }
}

internal static class TestRunner
{
    static readonly IProgress<TransferProgress> Silent=new Progress<TransferProgress>();
    sealed class InlineProgress(Action<TransferProgress> cb) : IProgress<TransferProgress> {public void Report(TransferProgress p)=>cb(p);}
    static void Assert(bool b,string msg){if(!b)throw new Exception("TEST FAIL: "+msg);}
    static async Task<string> Hash(string p){await using var s=File.OpenRead(p);return Convert.ToHexString(await SHA256.HashDataAsync(s)).ToLowerInvariant();}
    static void Fixture(string file,bool traversal=false)
    {
        using var z=ZipFile.Open(file,ZipArchiveMode.Create);
        foreach(string name in new[]{"HarborWatch/HarborWatch.exe","HarborWatch/UnityPlayer.dll","HarborWatch/HarborWatch_Data/boot.config"}.Concat(traversal?new[]{"HarborWatch/../escaped.txt"}:Array.Empty<string>()))
        using(var s=new StreamWriter(z.CreateEntry(name).Open()))s.Write("test");
    }
    public static async Task RunAsync(bool integration,string root,string log)
    {
        void Log(string s)=>File.AppendAllText(log,s+Environment.NewLine);
        Assert(!Directory.Exists(root),"test target must be new");
        bool running=false; var st=new InstallStore(root,true,integration?null:()=>running);
        Assert(GameVersion.TryParse("v0.14.0-beta.10",out var a)&&GameVersion.TryParse("v0.14.0-beta.2",out var b)&&a.CompareTo(b)>0,"SemVer prerelease");
        Assert(GameVersion.TryParse("0.14.0",out var stable)&&stable.CompareTo(a)>0&&!GameVersion.TryParse("launcher-v1.0.0",out _),"stable and launcher exclusion");
        Log("PASS semantic versions and launcher tags");
        if(integration)
        {
            using var feed=new ReleaseFeed();
            var p=await feed.LatestAsync(CancellationToken.None);
            Log("LIVE release "+p.Version+" "+p.Size+" "+p.Digest);
            await st.UpdateAsync(p,feed,Silent,CancellationToken.None);
            var state=st.ReadState();Assert(st.GetExe(state.Current)!=null,"actual game assets");
            Log("PASS actual verified release installed: "+st.GetExe(state.Current));
            return;
        }
        string zip=SafeIO.Child(root,"test.zip");Fixture(zip);
        string digest=await Hash(zip);
        GameVersion.TryParse("1.0.0",out var v1);GameVersion.TryParse("1.1.0",out var v2);
        await st.CommitZipAsync(zip,v1,digest,Silent,CancellationToken.None);
        var s1=st.ReadState();Assert(st.GetExe(s1.Current)!=null,"initial install");
        Log("PASS first installation");
        try{await st.CommitZipAsync(zip,v2,new string('0',64),Silent,CancellationToken.None);throw new Exception("bad hash accepted");}catch(InvalidDataException){}
        Assert(st.ReadState()==s1,"checksum failure preserves state");Log("PASS incorrect checksum rollback");
        string bad=SafeIO.Child(root,"test-bad.zip");Fixture(bad,true);
        try{await st.CommitZipAsync(bad,v2,await Hash(bad),Silent,CancellationToken.None);throw new Exception("bad path accepted");}catch(InvalidDataException){}
        Assert(!File.Exists(SafeIO.Child(root,"escaped.txt"))&&st.ReadState()==s1,"zip traversal/state safety");Log("PASS archive path protection");
        using var cts=new CancellationTokenSource();
        string big=SafeIO.Child(root,"test-big.zip");Fixture(big);
        using(var z=ZipFile.Open(big,ZipArchiveMode.Update))
        using(var w=z.CreateEntry("HarborWatch/HarborWatch_Data/payload.bin").Open())w.Write(new byte[2*1024*1024]);
        bool duringExtract=false;
        var cancelExtract=new InlineProgress(p=>{if(p.Stage=="Установка"){duringExtract=true;cts.Cancel();}});
        try{await st.CommitZipAsync(big,v2,await Hash(big),cancelExtract,cts.Token);throw new Exception("cancellation accepted");}catch(OperationCanceledException){}
        Assert(duringExtract&&st.ReadState()==s1,"cancel during extraction preserves state");Log("PASS cancelled update during extraction preserves previous");
        string incomplete=SafeIO.Child(root,"test-incomplete.zip");
        using(var z=ZipFile.Open(incomplete,ZipArchiveMode.Create))
        using(var w=new StreamWriter(z.CreateEntry("HarborWatch.exe").Open()))w.Write("test");
        try{await st.CommitZipAsync(incomplete,v2,await Hash(incomplete),Silent,CancellationToken.None);throw new Exception("incomplete archive accepted");}catch(InvalidDataException){}
        Assert(st.ReadState()==s1&&st.GetExe(s1.Current)!=null,"invalid new install preserves prior");Log("PASS incomplete new version preserves active game");
        await st.CommitZipAsync(zip,v2,digest,Silent,CancellationToken.None);
        var s2=st.ReadState();Assert(s2.Previous==null&&st.GetExe(s2.Current)!=null&&!Directory.Exists(SafeIO.Child(root,s1.Current!.Slot)),"verified update removes old version");Log("PASS successful update retains only current");
        try{await st.CommitZipAsync(zip,v1,digest,Silent,CancellationToken.None);throw new Exception("downgrade accepted");}catch(IOException){}
        Assert(st.ReadState()==s2,"downgrade protection");Log("PASS downgrade protection");
        GameVersion.TryParse("1.2.0",out var v3);
        // Existing marked slots: preserve user modifications and unknown files.
        string previous=SafeIO.Child(root,s2.Current!.Slot);
        string extra=SafeIO.Child(previous,"user-save.txt");File.WriteAllText(extra,"keep");
        await st.CommitZipAsync(zip,v3,digest,Silent,CancellationToken.None);
        var s3=st.ReadState();Assert(st.GetExe(s3.Current)!=null&&File.Exists(extra),"preserve user-added files");Log("PASS modified old slot left untouched");
        string unknown=SafeIO.Child(root,"version-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(unknown);File.WriteAllText(SafeIO.Child(unknown,"unknown.txt"),"keep");
        File.Delete(extra);
        running=true;st.PruneObsolete();Assert(Directory.Exists(previous),"running game prevents cleanup");running=false;Log("PASS running game prevents cleanup");
        string currentExe=st.GetExe(s3.Current)!;
        File.Delete(currentExe);
        st.PruneObsolete();Assert(Directory.Exists(previous),"invalid current prevents cleanup");File.WriteAllText(currentExe,"test");Log("PASS invalid current prevents cleanup");
        st.PruneObsolete();Assert(!Directory.Exists(previous)&&Directory.Exists(unknown),"only managed verified old versions removed");Log("PASS cleanup retries and ignores unknown folders");
        // Multiple successful upgrades and staged old slot with imported marker.
        await st.CommitZipAsync(zip,new GameVersion(1,3,0,""),digest,Silent,CancellationToken.None);
        var s4=st.ReadState();Assert(s4.Previous==null&&!Directory.Exists(SafeIO.Child(root,s3.Current!.Slot))&&st.GetExe(s4.Current)!=null,"multiple upgrades");Log("PASS multiple upgrades");
        await LegacyRetentionTests.RunAsync(st,root,log);
        string feedRoot=SafeIO.Child(root,"test-feed");
        Directory.CreateDirectory(feedRoot);
        string pkg=SafeIO.Child(feedRoot,"HarborWatch-Playtest-1.0.0-Windows-x64.zip");
        Fixture(pkg);
        using(var z=ZipFile.Open(pkg,ZipArchiveMode.Update))
        {
            foreach(var name in new[]{"HarborWatch.playtest","HarborWatch_Data/Plugins/x86_64/steam_api64.dll","HarborWatch_Data/Managed/com.rlabrecque.steamworks.net.dll"})
            using(var w=new StreamWriter(z.CreateEntry("HarborWatch/"+name).Open()))w.Write("1.0.0");
        }
        await File.WriteAllTextAsync(pkg+".sha256",await Hash(pkg)+"  "+Path.GetFileName(pkg)+"\n");
        var testStore=new InstallStore(SafeIO.Child(root,"private"),true,()=>false,playtest:true);
        var candidate=PrivatePackage.Latest(feedRoot,CancellationToken.None);
        await testStore.InstallPrivateAsync(candidate,Silent,CancellationToken.None);
        Assert(testStore.Playable(testStore.ReadState())!=null,"playtest installed");
        var plain=new InstallStore(SafeIO.Child(root,"standard"),true,()=>false);
        try{await plain.CommitZipAsync(pkg,v1,candidate.Digest,Silent,CancellationToken.None);throw new Exception("cross-channel package accepted");}catch(InvalidDataException){}
        try{await testStore.CommitZipAsync(zip,v2,digest,Silent,CancellationToken.None);throw new Exception("public package accepted as playtest");}catch(InvalidDataException){}
        Assert(plain.ReadState().Current==null && testStore.ReadState().Current?.Version=="1.0.0","channel isolation");
        Log("PASS private feed, channel isolation and rollback");
        
        string foreign=SafeIO.Child(root,"foreign");Directory.CreateDirectory(foreign);File.WriteAllText(SafeIO.Child(foreign,"existing.txt"),"keep");
        try{_ = new InstallStore(foreign,true);throw new Exception("foreign folder accepted");}catch(IOException){}
        Assert(File.ReadAllText(SafeIO.Child(foreign,"existing.txt"))=="keep","foreign files preserved");Log("PASS refuses unrelated folder");
    }
}
