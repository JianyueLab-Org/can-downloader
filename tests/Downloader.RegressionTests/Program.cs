using System.Diagnostics;
using System.IO.Compression;
using System.Formats.Tar;
using System.Text.Json;
using System.Net;
using System.Reflection;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Downloader.Services;
using Downloader.ViewModels;

// 子进程在记录提交前退出，另一个新进程只凭磁盘日志恢复。
if (args.FirstOrDefault() == "--recover")
{
    InstallationTransaction.Recover();
    return;
}
// 单实例：取得锁后保持指定毫秒数；退出码 0 表示取得了锁，1 表示已有实例。
if (args.FirstOrDefault() == "--instance")
{
    if (!SingleInstance.TryAcquire())
        Environment.Exit(1);
    Thread.Sleep(int.Parse(args[1]));
    return;
}
// OAuth：CAN_API_URL 只在进程启动时读取，所以在子进程里连接本机的假登录服务。
if (args.FirstOrDefault() == "--oauth")
{
    OAuthTests();
    return;
}
// 输出 CAN_API_URL 是否生效：退出码 0 使用线上 API，2 使用指定的 API。
if (args.FirstOrDefault() == "--api")
    Environment.Exit(CanApi.IsCustom ? 2 : 0);
if (args.FirstOrDefault() == "--interrupt")
{
    var dir = args[1];
    var work = args[2];
    Directory.CreateDirectory(work);
    var target = Path.Combine(dir, "a.txt");
    var backup = Path.Combine(work, "old-a");
    LocalData.Save("transactions/process-interrupted.json", new InstallationTransaction.Journal
    {
        Id = "process-interrupted", ProductId = args[3], Work = work, InstallRoots = [dir],
        Changes = [new() { Target = target, Backup = backup }, new() { Target = Path.Combine(dir, "new.txt") }]
    }, true);
    File.Move(target, backup);
    File.WriteAllText(target, "PARTIALLY_UPDATED");
    File.WriteAllText(Path.Combine(dir, "new.txt"), "UNTRACKED_NEW_FILE");
    Environment.Exit(91);
}

// 无真实账号、无线上请求；通过临时文件和真实安装器验证故障恢复。
var root = Path.Combine(Path.GetTempPath(), "can-installer-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var count = 0;
AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
try
{
    Run("CAN_API_URL 只接受 https 或本机的 http", () =>
    {
        foreach (var (url, code) in new[]
                 {
                     ("http://api.ceruleanavi.net", 0), ("http://192.0.2.1:8080", 0), ("file:///c:/x", 0), ("https://api.ceruleanavi.net/", 0),
                     ("http://127.0.0.1:8080", 2), ("http://localhost:8080", 2), ("https://staging.example", 2)
                 })
            Check(ChildWithApi(url, "--api") == code);
    });
    Run("线上配置只信任 CAN 的地址", () =>
    {
        Check(CanApi.IsTrustedApi("https://api.ceruleanavi.net/api/oauth/token"));
        Check(!CanApi.IsTrustedApi("http://api.ceruleanavi.net/api/oauth/token"));
        Check(!CanApi.IsTrustedApi("https://api.ceruleanavi.net.evil.example/token"));
        Check(!CanApi.IsTrustedApi("https://api.ceruleanavi.net@evil.example/token"));
        Check(!CanApi.IsTrustedApi("http://127.0.0.1:8080/token"));
        Check(CanApi.IsTrustedWebsite("https://ceruleanavi.net/oauth/authorize"));
        Check(!CanApi.IsTrustedWebsite("https://evilceruleanavi.net/oauth/authorize"));
        Check(!CanApi.IsTrustedWebsite("file://ceruleanavi.net/x.exe"));
    });
    Run("OAuth 登录、自动登录与退出登录的异常处理", () => Check(ChildWithApi($"http://127.0.0.1:{FreePort()}", "--oauth") == 0));
    Run("C# 客户端清单保留独立版本、摘要和可执行文件且不重复", () =>
    {
        var latest = JsonSerializer.Deserialize<ClientsLatest>("""
            {"clients":{"audio-for-can":{"version":"2.2.36","download":"https://example.invalid/retired.zip"}},
             "apps":{
               "audio-for-can":{"version":"3.0.8","size":101,"sha256":"audio-digest","download":"https://api.ceruleanavi.net/api/v1/clients/download/audio-for-can?v=3.0.8"},
               "atis-for-can":{"version":"3.0.5","size":202,"sha256":"atis-digest","download":"https://api.ceruleanavi.net/api/v1/clients/download/atis-for-can?v=3.0.5"},
               "can-downloader":{"version":"3.0.2","size":303,"sha256":"launcher-digest","download":"https://api.ceruleanavi.net/api/v1/clients/download/can-downloader?v=3.0.2"}}}
            """, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        // 用真实显示目录，在任意运行平台注入该平台包；不访问线上发布。
        using var catalogStream = typeof(ManifestSource).Assembly.GetManifestResourceStream("catalog.json")!;
        var catalog = JsonSerializer.Deserialize<Catalog>(catalogStream, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        })!;
        foreach (var app in latest.Apps.Values)
            app.Platforms = new()
            {
                [PlatformInfo.PackageKeys[0]] = new() { Download = app.Download, Size = app.Size, Sha256 = app.Sha256 }
            };
        var manifest = (UpdateManifest)typeof(ManifestSource).GetMethod("Build", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [latest, catalog])!;
        Check(manifest.Products.Count == 2);
        var audio = manifest.Products.Single(p => p.Id == "audio-for-can");
        var atis = manifest.Products.Single(p => p.Id == "atis-for-can");
        Check(audio.Version == "3.0.8" && audio.Size == 101 && audio.Sha256 == "audio-digest");
        Check(audio.Executable == PlatformInfo.ExecutableName("ControllerClient.exe"));
        Check(audio.DownloadUrl == latest.Apps["audio-for-can"].Download);
        Check(atis.Version == "3.0.5" && atis.Size == 202 && atis.Sha256 == "atis-digest");
        Check(atis.Executable == PlatformInfo.ExecutableName("atis-for-can.exe"));
        Check(manifest.Launcher is { Version: "3.0.2", Size: 303, Sha256: "launcher-digest" });
        if (!OperatingSystem.IsWindows())
        {
            foreach (var app in latest.Apps.Values)
                app.Platforms = new()
                {
                    ["win-x64"] = new() { Download = app.Download, Size = app.Size, Sha256 = app.Sha256 }
                };
            var windowsOnly = (UpdateManifest)typeof(ManifestSource).GetMethod("Build", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [latest, catalog])!;
            Check(windowsOnly.Products.Count == 0 && windowsOnly.Launcher is null);
        }
    });
    foreach (var mode in new[] { "downloading", "queued", "running" })
    foreach (var withHash in new[] { false, true })
    {
    if (mode == "running" && !OperatingSystem.IsWindows()) continue;
    Run($"清单刷新模拟（状态={mode}, SHA256={withHash}）", () =>
    {
        var package = File.ReadAllBytes(Package(("a.txt", "VERSION_ONE")));
        using var portProbe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
        portProbe.Stop();
        using var server = new HttpListener();
        var address = $"http://127.0.0.1:{port}/";
        server.Prefixes.Add(address);
        server.Start();
        var received = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        var serve = Task.Run(async () =>
        {
            var context = await server.GetContextAsync();
            context.Response.ContentLength64 = package.Length;
            await context.Response.OutputStream.WriteAsync(package.AsMemory(0, 1));
            await context.Response.OutputStream.FlushAsync();
            received.SetResult();
            await finish.Task;
            await context.Response.OutputStream.WriteAsync(package.AsMemory(1));
            context.Response.Close();
        });
        var id = "regression-manifest-" + mode + withHash;
        var settings = new SettingsViewModel { InstallRoot = root, CacheFolder = Path.Combine(root, "cache"), ProxyMode = "不使用代理" };
        UpdateManifest Manifest(string version, string? hash) => new()
        {
            Products = [new() { Id = id, Name = "测试", Version = version, DownloadUrl = address + "v" + version + ".zip", Sha256 = hash,
                Components = [new() { Id = "main", Required = true, Size = version == "1" ? package.Length : package.Length + 10 }] }]
        };
        var hash = withHash ? Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(package)) : null;
        var vm = new MainWindowViewModel(Manifest("1", hash), settings, new UserAccount("test", "测试", null, 0));
        // 前面场景留下的安装记录会作为“已下架”出现在软件库里
        var product = vm.Products.Single(p => p.Id == id);
        ProductViewModel? blocker = null;
        if (mode == "queued")
        {
            settings.MaxConcurrentDownloads = 1;
            blocker = new ProductViewModel("blocker") { State = ProductState.Downloading };
            vm.Products.Add(blocker);
        }
        vm.Install(product, product.Components.ToList(), Path.Combine(root, id), false);
        if (mode == "queued") Check(product.State == ProductState.Queued);
        else Wait(() => received.Task.IsCompleted);
        typeof(MainWindowViewModel).GetMethod("ApplyManifest", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, [Manifest("2", withHash ? new string('0', 64) : null), false]);
        if (blocker is not null)
        {
            vm.Products.Remove(blocker);
            vm.TogglePause(product);
            Check(product.State == ProductState.Paused);
            vm.TogglePause(product);
            Wait(() => received.Task.IsCompleted);
        }
        Process? running = null;
        if (mode == "running")
        {
            Directory.CreateDirectory(product.InstallPath);
            var exe = Path.Combine(product.InstallPath, "running.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), exe);
            running = Process.Start(new ProcessStartInfo(exe, "/c ping -n 30 127.0.0.1 >nul") { CreateNoWindow = true })!;
            Thread.Sleep(200);
            Check(!running.HasExited);
        }
        try
        {
        finish.SetResult();
        Wait(() => !product.IsBusy);
        serve.GetAwaiter().GetResult();
        if (running is not null)
        {
            Check(!File.Exists(Path.Combine(product.InstallPath, "a.txt")));
            Check(LocalInstalls.Find(id) is null);
            Check(vm.Notices.Any(n => n.Text.Contains("正在运行")));
            return;
        }
        if (!File.Exists(Path.Combine(product.InstallPath, "a.txt")))
            throw new Exception("安装未产生预期文件：" + string.Join("；", vm.Notices.Select(n => n.Text)));
        Check(File.ReadAllText(Path.Combine(product.InstallPath, "a.txt")) == "VERSION_ONE");
        Check(LocalInstalls.Find(id)?.Version == "1");
        Check(product.LatestVersion == "2" && product.HasUpdate);
        }
        finally
        {
            if (running is not null)
            {
                if (!running.HasExited) running.Kill(true);
                running.WaitForExit();
                running.Dispose();
            }
        }
    });
    }
    Run("正常更新、清理旧文件、保留用户文件", () =>
    {
        var (release, dir) = Setup("success");
        InstallationTransaction.Install(Package(("a.txt", "NEW")), release);
        Check(File.ReadAllText(Path.Combine(dir, "a.txt")) == "NEW");
        Check(!File.Exists(Path.Combine(dir, "stale.txt")));
        Check(File.ReadAllText(Path.Combine(dir, "user.txt")) == "USER");
        Check(LocalInstalls.Find(release.Id)?.Version == "2");
    });
    Run("tar.gz 安装与 Unix 可执行权限", () =>
    {
        var (release, dir) = Setup("tar");
        var path = Path.Combine(root, "package.tar.gz");
        using (var output = File.Create(path))
        using (var gzip = new GZipStream(output, CompressionMode.Compress))
        using (var tar = new TarWriter(gzip))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, "app/a.txt")
            {
                DataStream = new MemoryStream("TAR"u8.ToArray()),
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            };
            tar.WriteEntry(entry);
        }
        InstallationTransaction.Install(path, release with { Extension = ".tar.gz" });
        var target = Path.Combine(dir, "a.txt");
        Check(File.ReadAllText(target) == "TAR");
        if (!OperatingSystem.IsWindows()) Check((File.GetUnixFileMode(target) & UnixFileMode.UserExecute) != 0);
    });
    if (!OperatingSystem.IsWindows()) Run("允许安装目录祖先链接并拒绝目录内链接", () =>
    {
        var (release, dir) = Setup("ancestor-link");
        var alias = Path.Combine(root, "root-alias");
        Directory.CreateSymbolicLink(alias, root);
        try
        {
            var aliased = release with { InstallPath = Path.Combine(alias, "ancestor-link") };
            // 避免同一个目录的两个文本路径形成重复更新，本场景记录也使用别名。
            LocalInstalls.Set(new InstallRecord { Id = release.Id, Version = "1", Path = aliased.InstallPath, Files = ["a.txt", "stale.txt"] });
            InstallationTransaction.Install(Package(("a.txt", "NEW")), aliased);
            Check(File.ReadAllText(Path.Combine(dir, "a.txt")) == "NEW");
            var outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(outside);
            Directory.CreateSymbolicLink(Path.Combine(dir, "linked"), outside);
            Throws(() => InstallationTransaction.Install(Package(("linked/file.txt", "BAD")), aliased));
            Check(!File.Exists(Path.Combine(outside, "file.txt")));
        }
        finally { Directory.Delete(alias); }
    });
    Run("目录冲突不改动旧安装", () =>
    {
        var (release, dir) = Setup("conflict");
        Directory.CreateDirectory(Path.Combine(dir, "b.txt"));
        Throws(() => InstallationTransaction.Install(Package(("a.txt", "NEW"), ("b.txt", "NEW")), release));
        Old(release, dir);
    });
    if (OperatingSystem.IsWindows()) Run("记录提交失败回滚新增、覆盖和旧文件删除", () =>
    {
        var (release, dir) = Setup("record-failure");
        using (var locked = new FileStream(Path.Combine(LocalData.Root, "installs.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Throws(() => InstallationTransaction.Install(Package(("a.txt", "NEW"), ("new.txt", "NEW")), release));
        Old(release, dir);
        Check(!File.Exists(Path.Combine(dir, "new.txt")));
    });
    if (OperatingSystem.IsWindows()) Run("Windows 后续文件独占锁定回滚前续替换", () =>
    {
        var (release, dir) = Setup("locked");
        using (var locked = new FileStream(Path.Combine(dir, "stale.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Throws(() => InstallationTransaction.Install(Package(("a.txt", "NEW"), ("stale.txt", "NEW")), release));
        Old(release, dir);
    });
    Run("事务日志恢复且恢复可重复执行", () =>
    {
        var (release, dir) = Setup("recover");
        var work = Path.Combine(root, "recovery-work");
        Directory.CreateDirectory(work);
        var backup = Path.Combine(work, "a.bak");
        File.Move(Path.Combine(dir, "a.txt"), backup);
        File.WriteAllText(Path.Combine(dir, "a.txt"), "NEW");
        var journal = new InstallationTransaction.Journal
        {
            Id = "interrupted", ProductId = release.Id, Work = work,
            Changes = [new() { Target = Path.Combine(dir, "a.txt"), Backup = backup }]
        };
        LocalData.Save("transactions/interrupted.json", journal, true);
        InstallationTransaction.Recover();
        InstallationTransaction.Recover();
        Old(release, dir);
    });
    Run("已提交事务重启恢复保留新版", () =>
    {
        var (release, dir) = Setup("committed");
        var work = Path.Combine(root, "committed-work");
        Directory.CreateDirectory(work);
        var backup = Path.Combine(work, "a.bak");
        File.Move(Path.Combine(dir, "a.txt"), backup);
        File.WriteAllText(Path.Combine(dir, "a.txt"), "NEW");
        LocalInstalls.Set(new InstallRecord { Id = release.Id, Version = "2", Path = dir,
            TransactionId = "committed", Files = ["a.txt"] });
        LocalData.Save("transactions/committed.json", new InstallationTransaction.Journal
        {
            Id = "committed", ProductId = release.Id, Work = work,
            Changes = [new() { Target = Path.Combine(dir, "a.txt"), Backup = backup }]
        }, true);
        InstallationTransaction.Recover();
        Check(File.ReadAllText(Path.Combine(dir, "a.txt")) == "NEW");
        Check(LocalInstalls.Find(release.Id)?.Version == "2");
        Check(!Directory.Exists(work));
    });
    Run("准备后未修改的事务恢复不删除旧文件", () =>
    {
        var (release, dir) = Setup("prepared");
        var work = Path.Combine(root, "prepared-work");
        Directory.CreateDirectory(work);
        LocalData.Save("transactions/prepared.json", new InstallationTransaction.Journal
        {
            Id = "prepared", ProductId = release.Id, Work = work,
            Changes = [new() { Target = Path.Combine(dir, "a.txt"), Backup = Path.Combine(work, "not-yet-moved") }]
        }, true);
        InstallationTransaction.Recover();
        Old(release, dir);
    });
    Run("独立进程中断后由新进程从磁盘恢复", () =>
    {
        var (release, dir) = Setup("process-recovery");
        var work = Path.Combine(root, "process-work");
        Check(Child("--interrupt", dir, work, release.Id) == 91);
        Check(File.ReadAllText(Path.Combine(dir, "a.txt")) == "PARTIALLY_UPDATED");
        Check(File.Exists(Path.Combine(dir, "new.txt")));
        Check(Child("--recover") == 0);
        Old(release, dir);
        Check(!File.Exists(Path.Combine(dir, "new.txt")));
        Check(!Directory.Exists(work));
        var saved = LocalData.Load<List<InstallRecord>>("installs.json")!.Single(r => r.Id == release.Id);
        Check(saved.Version == "1");
    });
    Run("缓存身份隔离版本、地址和校验值", () =>
    {
        var snapshot = new ReleaseSnapshot("snapshot", "1", new Uri("https://example.test/v1.zip"), null, null, "v1.zip", 1, ".zip", root);
        Check(snapshot.CachePath(root) != (snapshot with { Version = "2" }).CachePath(root));
        Check(snapshot.CachePath(root) != (snapshot with { Url = new Uri("https://example.test/other.zip") }).CachePath(root));
        Check(snapshot.CachePath(root) != (snapshot with { Sha256 = "new" }).CachePath(root));
        Check(snapshot.Version == "1");
    });
    if (OperatingSystem.IsWindows()) Run("运行中的真实进程阻止安装", () =>
    {
        var (release, dir) = Setup("running");
        var exe = Path.Combine(dir, "running.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), exe);
        using var process = Process.Start(new ProcessStartInfo(exe, "/c ping -n 30 127.0.0.1 >nul") { CreateNoWindow = true })!;
        try
        {
            Thread.Sleep(300);
            Check(!process.HasExited);
            Throws(() => InstallationTransaction.Install(Package(("a.txt", "NEW")), release));
            Old(release, dir);
            var manifest = new UpdateManifest { Products = [new() { Id = release.Id, Name = "测试", Version = "2", DownloadUrl = "https://example.test/package.zip" }] };
            var vm = new MainWindowViewModel(manifest, new SettingsViewModel(), new UserAccount("test", "测试", null, 0));
            var product = vm.Products.Single(p => p.Id == release.Id);
            vm.Update(product);
            Check(!product.IsBusy && vm.Notices.Any(n => n.Text.Contains("正在运行")));
            vm.Repair(product);
            Check(!product.IsBusy && vm.Notices.Count == 2);
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); process.WaitForExit(); }
    });
    Run("版本比较：正式版高于同号预发布版（#12）", () =>
    {
        Check(VersionUtil.Compare("3.1.0", "3.1.0-rc.1") > 0 && VersionUtil.Compare("3.1.0-rc.1", "3.1.0") < 0);
        Check(VersionUtil.Compare("1.10.0", "1.9.2") > 0 && VersionUtil.Compare("2611", "2610") > 0);
        Check(VersionUtil.Compare("1.0", "1.0.0") == 0 && VersionUtil.Compare("v1.2.0+abc", "1.2.0") == 0);
        Check(VersionUtil.Compare("1.0.0-rc.2", "1.0.0-rc.10") < 0);
        Check(VersionUtil.Compare("1.0.0-alpha", "1.0.0-alpha.1") < 0 && VersionUtil.Compare("1.0.0-1", "1.0.0-alpha") < 0);
        Check(VersionUtil.Compare("3.2.0-rc.1", "3.1.0") > 0);
        var id = "regression-prerelease";
        var dir = Path.Combine(root, id);
        Directory.CreateDirectory(dir);
        LocalInstalls.Set(new InstallRecord { Id = id, Version = "3.1.0-rc.1", Path = dir, Files = [] });
        var manifest = new UpdateManifest { Products = [new() { Id = id, Name = "测试", Version = "3.1.0", DownloadUrl = "https://example.test/x.zip" }] };
        var vm = new MainWindowViewModel(manifest, new SettingsViewModel(), new UserAccount("test", "测试", null, 0));
        Check(vm.Products.Single(p => p.Id == id) is { HasUpdate: true, State: ProductState.UpdateAvailable });
        LocalInstalls.Remove(id);
    });
    Run("自定义代理：IPv6 地址加方括号，无效地址不悄悄改用系统代理（#32）", () =>
    {
        Check(CanApi.ProxyUri("::1", 8080)?.ToString() == "http://[::1]:8080/");
        Check(CanApi.ProxyUri("[::1]", 8080)?.ToString() == "http://[::1]:8080/");
        Check(CanApi.ProxyUri(" 127.0.0.1 ", 7890)?.ToString() == "http://127.0.0.1:7890/");
        Check(CanApi.ProxyUri("http://proxy.local", 3128)?.ToString() == "http://proxy.local:3128/");
        Check(CanApi.ProxyUri("bad host", 1) is null && CanApi.ProxyUri("", 1) is null && CanApi.ProxyUri("a/b", 1) is null);
        var settings = new SettingsViewModel { ProxyMode = "自定义 HTTP 代理", ProxyHost = "bad host" };
        CanApi.Shared.Configure(settings);
        try
        {
            var error = Assert<ApiException>(() => CanApi.Shared.GetDownloadAsync(new Uri("http://127.0.0.1:1/x"), 0, CancellationToken.None).GetAwaiter().GetResult());
            Check(error.Code == "proxy");
        }
        finally { CanApi.Shared.Configure(new SettingsViewModel { ProxyMode = "不使用代理" }); }
    });
    Run("zip 校验发现 CRC32 不符的存储条目（#8）", () =>
    {
        var path = Path.Combine(root, "stored.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("app/a.txt", CompressionLevel.NoCompression).Open()))
            writer.Write("PAYLOAD_PAYLOAD_PAYLOAD");
        PackageInstaller.Verify(path);
        var bytes = File.ReadAllBytes(path);
        var at = bytes.AsSpan().IndexOf("PAYLOAD"u8);
        bytes[at] = (byte)'X';
        File.WriteAllBytes(path, bytes);
        Assert<InvalidDataException>(() => PackageInstaller.Verify(path));
    });
    Run("发布已更新（大小不符）时一个字节也不写入并要求重新获取发布信息（#9）", () =>
    {
        var body = new byte[1000];
        using var server = Serve(async context =>
        {
            context.Response.ContentLength64 = body.Length;
            await context.Response.OutputStream.WriteAsync(body);
            context.Response.Close();
        }, out var address);
        var target = Path.Combine(root, "rollover.zip");
        // Task.Run：测试线程上有 Avalonia 的同步上下文，直接阻塞等待会死锁
        Assert<ReleaseChangedException>(() => Task.Run(() => PackageInstaller.DownloadAsync(new Uri(address + "old.zip"), target, 900,
            new DownloadProgress(), () => 0, CancellationToken.None)).GetAwaiter().GetResult());
        Check(!File.Exists(target) && !File.Exists(PackageInstaller.PartialPath(target)));
    });
    Run("续传时服务器文件已变化则从头下载，不拼接两个版本（#9）", () =>
    {
        var body = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        string? ifRange = null;
        using var server = Serve(async context =>
        {
            // 文件标识对不上：按 If-Range 的规定返回完整内容
            ifRange = context.Request.Headers["If-Range"];
            context.Response.Headers["ETag"] = "\"new\"";
            context.Response.ContentLength64 = body.Length;
            await context.Response.OutputStream.WriteAsync(body);
            context.Response.Close();
        }, out var address);
        var target = Path.Combine(root, "resume.zip");
        File.WriteAllBytes(PackageInstaller.PartialPath(target), new byte[400]);
        File.WriteAllText(PackageInstaller.PartialPath(target) + ".id", "etag \"old\"");
        Task.Run(() => PackageInstaller.DownloadAsync(new Uri(address + "x.zip"), target, body.Length, new DownloadProgress(), () => 0, CancellationToken.None))
            .GetAwaiter().GetResult();
        Check(ifRange == "\"old\"");
        Check(File.ReadAllBytes(target).AsSpan().SequenceEqual(body));
        Check(!File.Exists(PackageInstaller.PartialPath(target)) && !File.Exists(PackageInstaller.PartialPath(target) + ".id"));
    });
    Run("数据目录内的安装位置存为相对路径（#7）", () =>
    {
        var id = "regression-portable";
        var dir = Path.Combine(AppPaths.Apps, id);
        Directory.CreateDirectory(dir);
        try
        {
            LocalInstalls.Set(new InstallRecord { Id = id, Version = "1", Path = dir, Files = [] });
            var stored = LocalData.Load<List<InstallRecord>>("installs.json")!.Single(r => r.Id == id);
            Check(!Path.IsPathRooted(stored.Path) && AppPaths.Resolve(stored.Path) == dir);
            Check(LocalInstalls.Find(id)?.Path == dir);
            var outside = LocalData.Load<List<InstallRecord>>("installs.json")!.First(r => r.Id.StartsWith("regression-") && r.Id != id);
            Check(Path.IsPathRooted(outside.Path));
        }
        finally
        {
            LocalInstalls.Remove(id);
            Directory.Delete(dir);
        }
    });
    Run("重启后已下架的已安装软件仍在软件库中（#10）", () =>
    {
        var id = "regression-delisted";
        var dir = Path.Combine(root, id);
        Directory.CreateDirectory(dir);
        LocalInstalls.Set(new InstallRecord { Id = id, Version = "1.0.0", Path = dir, Files = [] });
        var vm = new MainWindowViewModel(new UpdateManifest(), new SettingsViewModel(), new UserAccount("test", "测试", null, 0));
        var product = vm.Products.Single(p => p.Id == id);
        Check(product is { IsDelisted: true, IsInstalled: true, State: ProductState.Installed, CanDownload: false, HasMenu: true });
        Check(product.InstallPath == dir && product.InstalledVersion == "1.0.0");
        LocalInstalls.Remove(id);
    });
    Run("启动时已有新版本也会自动更新（#11）", () =>
    {
        var id = "regression-autoupdate";
        var dir = Path.Combine(root, id);
        Directory.CreateDirectory(dir);
        LocalInstalls.Set(new InstallRecord { Id = id, Version = "1.0.0", Path = dir, Files = [] });
        var settings = new SettingsViewModel { AutoUpdateInstalled = true, CacheFolder = Path.Combine(root, "cache"), ProxyMode = "不使用代理" };
        var manifest = new UpdateManifest { Products = [new() { Id = id, Name = "测试", Version = "2.0.0", DownloadUrl = "http://127.0.0.1:1/x.zip" }] };
        var vm = new MainWindowViewModel(manifest, settings, new UserAccount("test", "测试", null, 0));
        var product = vm.Products.Single(p => p.Id == id);
        Check(product.IsBusy && product.CurrentTask == ProductTask.Update);
        Check(vm.Notices.Any(n => n.Text.StartsWith("已开始自动更新")));
        Wait(() => !product.IsBusy);
        LocalInstalls.Remove(id);
    });
    Run("离开主界面后旧界面不再在后台安装（#13）", () =>
    {
        var package = File.ReadAllBytes(Package(("a.txt", "NEW")));
        var received = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        using var server = Serve(async context =>
        {
            context.Response.ContentLength64 = package.Length;
            await context.Response.OutputStream.WriteAsync(package.AsMemory(0, 1));
            await context.Response.OutputStream.FlushAsync();
            received.TrySetResult();
            await release.Task;
            try
            {
                await context.Response.OutputStream.WriteAsync(package.AsMemory(1));
                context.Response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException) { /* 客户端已取消 */ }
        }, out var address);
        var id = "regression-stop";
        var settings = new SettingsViewModel { InstallRoot = root, CacheFolder = Path.Combine(root, "cache"), ProxyMode = "不使用代理" };
        var manifest = new UpdateManifest
        {
            Products = [new() { Id = id, Name = "测试", Version = "1", DownloadUrl = address + "x.zip",
                Components = [new() { Id = "main", Required = true, Size = package.Length }] }]
        };
        var vm = new MainWindowViewModel(manifest, settings, new UserAccount("test", "测试", null, 0));
        var product = vm.Products.Single(p => p.Id == id);
        vm.Install(product, product.Components.ToList(), Path.Combine(root, id), false);
        Wait(() => received.Task.IsCompleted);
        var stop = vm.StopAsync();
        release.SetResult();
        Wait(() => stop.IsCompleted);
        Thread.Sleep(200);
        Dispatcher.UIThread.RunJobs();
        Check(LocalInstalls.Find(id) is null && !File.Exists(Path.Combine(root, id, "a.txt")));
    });
    Run("设置保存失败时保持未保存并报错（#31）", () =>
    {
        var path = Path.Combine(LocalData.Root, "settings.json");
        var aside = path + ".regression";
        if (File.Exists(path)) File.Move(path, aside, true);
        Directory.CreateDirectory(path);
        try
        {
            var settings = new SettingsViewModel();
            settings.MarkSaved();
            settings.MaxConcurrentDownloads = 4;
            Check(settings.IsDirty);
            Assert<IOException>(settings.Save, allowDerived: true, alsoAllow: typeof(UnauthorizedAccessException));
            Check(settings.IsDirty);
            Check(!Directory.EnumerateFiles(LocalData.Root, "settings.json.*.tmp").Any());
        }
        finally
        {
            Directory.Delete(path);
            if (File.Exists(aside)) File.Move(aside, path);
        }
    });
    Run("设置改回原值后不再是未保存（#33）", () =>
    {
        var settings = new SettingsViewModel();
        settings.AskInstallLocation = !settings.AskInstallLocation;
        settings.LimitSpeed = !settings.LimitSpeed;
        settings.AskInstallLocation = !settings.AskInstallLocation;
        Check(settings.IsDirty);
        settings.LimitSpeed = !settings.LimitSpeed;
        Check(!settings.IsDirty);
        // 基准是上次保存的值，不是最初的值
        settings.MaxConcurrentDownloads = 4;
        settings.MarkSaved();
        settings.MaxConcurrentDownloads = 2;
        Check(settings.IsDirty);
        settings.MaxConcurrentDownloads = 4;
        Check(!settings.IsDirty);
    });
    Run("搜索后详情始终对应可见的软件（#34）", () =>
    {
        var vm = new MainWindowViewModel(new UpdateManifest
        {
            Products = [new() { Id = "regression-audio", Name = "Audio", Version = "1" }, new() { Id = "regression-pilot", Name = "Pilot", Version = "1" }]
        }, new SettingsViewModel(), new UserAccount("test", "测试", null, 0));
        var window = new Downloader.Views.MainWindow { DataContext = vm };
        window.Show();
        var list = window.GetVisualDescendants().OfType<Avalonia.Controls.ListBox>().First();
        void Selected(string? id)
        {
            Dispatcher.UIThread.RunJobs();
            Check(vm.SelectedProduct?.Id == id && (list.SelectedItem as ProductViewModel)?.Id == id);
        }
        vm.SelectedEntry = vm.Products.Single(p => p.Id == "regression-audio");
        Selected("regression-audio");
        vm.SearchText = "audio";
        Selected("regression-audio");
        vm.SearchText = "pilot";
        Selected("regression-pilot");
        vm.SearchText = "没有这个软件";
        Selected(null);
        vm.SearchText = "";
        Check(vm.SelectedProduct is not null);
        window.Close();
    });
    Run("自更新先完整写出新版本再替换，失败时原程序不变（#4）", () =>
    {
        var replace = typeof(SelfUpdater).GetMethod("ReplaceFile", BindingFlags.Static | BindingFlags.NonPublic)!;
        var dir = Path.Combine(root, "self-update");
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, "Downloader.exe");
        var source = target + ".new";
        File.WriteAllText(target, "OLD");
        File.WriteAllText(source, "NEW");
        replace.Invoke(null, [source, target]);
        Check(File.ReadAllText(target) == "NEW" && File.ReadAllText(target + ".old") == "OLD" && !File.Exists(target + ".tmp"));
        File.Delete(target + ".old");
        // 复制失败（新版本不存在）：原程序不动
        File.Delete(source);
        try { replace.Invoke(null, [source, target]); throw new Exception("应当失败"); }
        catch (TargetInvocationException ex) when (ex.InnerException is IOException) { }
        Check(File.ReadAllText(target) == "NEW" && !File.Exists(target + ".tmp"));
    });
    Run("同一数据目录只运行一个下载器（#6）", () =>
    {
        var first = StartChild("--instance", "4000");
        try
        {
            Thread.Sleep(1500);
            Check(!first.HasExited);
            Check(Child("--instance", "0") == 1);
            Check(first.WaitForExit(15000) && first.ExitCode == 0);
            // 第一个进程退出后锁自动释放
            Check(Child("--instance", "0") == 0);
        }
        finally { if (!first.HasExited) first.Kill(true); first.Dispose(); }
    });
    Run("对话框打开时键盘只作用于对话框，Esc 关闭并还原焦点（#29）", () =>
    {
        var vm = new MainWindowViewModel(new UpdateManifest(), new SettingsViewModel(), new UserAccount("test", "测试", null, 0));
        var window = new Downloader.Views.MainWindow { DataContext = vm };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var search = window.GetVisualDescendants().OfType<Avalonia.Controls.TextBox>().First();
        search.Focus();
        Dispatcher.UIThread.RunJobs();
        Check(window.FocusManager?.GetFocusedElement() == search);
        var dialog = new Downloader.Views.DialogView("测试", new Avalonia.Controls.TextBlock { Text = "内容" }, "确定");
        var result = window.ShowDialogAsync(dialog);
        Dispatcher.UIThread.RunJobs();
        Check(window.FocusManager?.GetFocusedElement() is Avalonia.Visual focused && dialog.IsVisualAncestorOf(focused));
        window.KeyTextInput("pilot");
        Dispatcher.UIThread.RunJobs();
        Check(vm.SearchText == "");
        window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Escape, Avalonia.Input.RawInputModifiers.None);
        Wait(() => result.IsCompleted);
        Check(result.Result == Downloader.Views.DialogResult.None);
        Dispatcher.UIThread.RunJobs();
        Check(window.FocusManager?.GetFocusedElement() == search);
        window.KeyTextInput("pilot");
        Dispatcher.UIThread.RunJobs();
        Check(vm.SearchText == "pilot");
        window.Close();
    });
    Console.WriteLine($"PASS: {count} regression scenarios");
}
finally
{
    foreach (var record in LocalData.Load<List<InstallRecord>>("installs.json") ?? [])
        if (record.Id.StartsWith("regression-", StringComparison.Ordinal)) LocalInstalls.Remove(record.Id);
    Directory.Delete(root, true);
}

void Run(string name, Action action) { action(); count++; Console.WriteLine("PASS " + name); }
Process StartChild(params string[] arguments)
{
    var info = new ProcessStartInfo("dotnet") { UseShellExecute = false };
    info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    foreach (var argument in arguments) info.ArgumentList.Add(argument);
    return Process.Start(info)!;
}
int ChildWithApi(string api, params string[] arguments)
{
    var info = new ProcessStartInfo("dotnet") { UseShellExecute = false };
    info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    foreach (var argument in arguments) info.ArgumentList.Add(argument);
    info.Environment["CAN_API_URL"] = api;
    using var child = Process.Start(info)!;
    if (!child.WaitForExit(90000)) { child.Kill(true); throw new TimeoutException("子进程超时"); }
    return child.ExitCode;
}
int FreePort()
{
    using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    probe.Start();
    return ((IPEndPoint)probe.LocalEndpoint).Port;
}
void OAuthTests()
{
    AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var api = CanApi.BaseUri.ToString().TrimEnd('/');
    // Linux：用替身 secret-tool（CI 上没有桌面会话），不动真实的密钥环；有 locked 文件时表示密钥环不可用
    var keyring = Directory.CreateTempSubdirectory("can-keyring-").FullName;
    var locked = Path.Combine(keyring, "locked");
    if (OperatingSystem.IsLinux())
    {
        var tool = Path.Combine(keyring, "secret-tool");
        File.WriteAllText(tool, """
            #!/bin/sh
            dir=$(dirname "$0")
            [ -e "$dir/locked" ] && exit 1
            action=$1
            for id; do :; done
            case "$action" in
              store) cat > "$dir/$id" ;;
              lookup) cat "$dir/$id" 2>/dev/null ;;
              clear) rm -f "$dir/$id" ;;
            esac
            """.ReplaceLineEndings("\n") + "\n");
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Environment.SetEnvironmentVariable("PATH", keyring + ":" + Environment.GetEnvironmentVariable("PATH"));
    }
    var requests = new System.Collections.Concurrent.ConcurrentQueue<(string Path, string Body)>();
    // 路径 → 状态码、内容；没有列出的按正常响应
    var overrides = new System.Collections.Concurrent.ConcurrentDictionary<string, (int Status, string Body)>();
    using var rsa = System.Security.Cryptography.RSA.Create(2048);
    using var otherRsa = System.Security.Cryptography.RSA.Create(2048);
    // 设置后暂停这个路径的响应
    (string Path, TaskCompletionSource Release)? hold = null;
    using var server = new HttpListener();
    server.Prefixes.Add(api + "/");
    server.Start();
    _ = Task.Run(async () =>
    {
        while (true)
        {
            var context = await server.GetContextAsync();
            var path = context.Request.Url!.AbsolutePath;
            using var reader = new StreamReader(context.Request.InputStream);
            requests.Enqueue((path, await reader.ReadToEndAsync()));
            var (status, body) = overrides.TryGetValue(path, out var custom) ? custom : (200, path switch
            {
                "/.well-known/openid-configuration" => Discovery(),
                "/token" => """{"access_token":"AT","refresh_token":"RT-new","expires_in":3600}""",
                "/userinfo" => """{"sub":"1000","name":"测试"}""",
                "/jwks" => Jwks(),
                _ => ""
            });
            if (hold is { } held && held.Path == path) await held.Release.Task;
            context.Response.StatusCode = status;
            if (status == 307) context.Response.RedirectLocation = api + "/stolen";
            try
            {
                await context.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(body));
                context.Response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException) { /* 客户端已取消 */ }
        }
    });
    string Discovery(string? issuer = null, string? token = null, string? authorize = null) => JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["issuer"] = issuer ?? api, ["authorization_endpoint"] = authorize ?? api + "/authorize", ["token_endpoint"] = token ?? api + "/token",
        ["userinfo_endpoint"] = api + "/userinfo", ["revocation_endpoint"] = api + "/revoke", ["jwks_uri"] = api + "/jwks"
    });
    string Url64(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    string Jwks()
    {
        var key = rsa.ExportParameters(false);
        return JsonSerializer.Serialize(new { keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = "k1", n = Url64(key.Modulus!), e = Url64(key.Exponent!) } } });
    }
    string IdToken(string nonce, string? issuer = null, string? audience = null, int expiresIn = 3600, bool forged = false, string alg = "RS256")
    {
        var head = Url64(JsonSerializer.SerializeToUtf8Bytes(new { alg, typ = "JWT", kid = "k1" }));
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = Url64(JsonSerializer.SerializeToUtf8Bytes(new
            { iss = issuer ?? api, sub = "1000", aud = audience ?? OAuthLogin.ClientId, iat = now - 7200, exp = now + expiresIn, nonce }));
        var signature = alg == "none" ? "" : Url64((forged ? otherRsa : rsa).SignData(System.Text.Encoding.ASCII.GetBytes($"{head}.{payload}"),
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1));
        return $"{head}.{payload}.{signature}";
    }
    string TokenBody(string? idToken, bool refresh = true) => JsonSerializer.Serialize(new Dictionary<string, object?>
        { ["access_token"] = "AT", ["refresh_token"] = refresh ? "RT-new" : null, ["id_token"] = idToken, ["expires_in"] = 3600 });
    Dictionary<string, string> Query(string url) =>
        new Uri(url).Query[1..].Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
    // 代替浏览器：准备好令牌响应，然后带着授权码访问回调地址
    Action<string> Browser(Func<string, string?> idToken) => url => _ = Task.Run(async () =>
    {
        var query = Query(url);
        overrides["/token"] = (200, TokenBody(idToken(query["nonce"])));
        using var browser = new HttpClient();
        using var response = await browser.GetAsync($"{query["redirect_uri"]}?code=GOOD&state={query["state"]}");
    });
    T Await<T>(Task<T> task) { Wait(() => task.IsCompleted); return task.GetAwaiter().GetResult(); }
    string? Saved() => AccountStore.LoadRefreshToken(AccountStore.Load());
    void Reset(string? path = null, int status = 200, string body = "")
    {
        typeof(OAuthLogin).GetField("_discovery", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, null);
        requests.Clear();
        overrides.Clear();
        if (path is not null) overrides[path] = (status, body);
        var settings = AccountStore.Load();
        settings.AutoLogin = true;
        AccountStore.SaveRefreshToken(settings, "RT-old");
    }
    const string wellKnown = "/.well-known/openid-configuration";
    var production = Path.Combine(AppPaths.Data, "account.json");
    var productionBefore = File.Exists(production) ? File.ReadAllText(production) : null;

    // 正常：换新并保存
    Reset();
    Check(Await(LoginViewModel.TryResumeAsync())?.CanId == "1000" && Saved() == "RT-new");
    Check(requests.Any(r => r.Path == "/token" && r.Body.Contains("refresh_token=RT-old")));
    // 联调用的令牌单独保存，不动线上的
    Check((File.Exists(production) ? File.ReadAllText(production) : null) == productionBefore);

    if (!OperatingSystem.IsWindows())
    {
        // 令牌在系统密钥环里，账号文件里只有编号
        var id = AccountStore.Load().TokenId!;
        var account = File.ReadAllText(Path.Combine(AppPaths.Data, "account.dev.json"));
        Check(AccountStore.Load().RefreshToken is null && !account.Contains("RT-new")
              && !account.Contains(Convert.ToBase64String("RT-new"u8.ToArray())));
        // 清除后真的删掉了
        AccountStore.SaveRefreshToken(AccountStore.Load(), null);
        Check(TokenVault.Load(id) is null && AccountStore.Load().TokenId is null);
        // 开发版留下的未加密令牌文件：不使用，读取或清除时删除
        var legacyDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.Create), "CAN Downloader", "credentials");
        Directory.CreateDirectory(legacyDirectory);
        foreach (var clear in new[] { false, true })
        {
            var legacyId = Guid.NewGuid().ToString("N");
            var legacy = Path.Combine(legacyDirectory, legacyId);
            File.WriteAllText(legacy, Convert.ToBase64String("RT-legacy"u8.ToArray()));
            var old = new AccountSettings { AutoLogin = true, RetentionExpiresAt = DateTimeOffset.UtcNow.AddDays(1), TokenId = legacyId };
            AccountStore.Save(old);
            if (clear) AccountStore.SaveRefreshToken(old, null);
            else Check(Await(LoginViewModel.TryResumeAsync()) is null);
            Check(!File.Exists(legacy));
        }
        // 账号文件写不进去：不抛出异常，不留下找不到的令牌
        var accountPath = Path.Combine(AppPaths.Data, "account.dev.json");
        var unsaved = AccountStore.Load();
        File.Delete(accountPath);
        Directory.CreateDirectory(accountPath);
        AccountStore.SaveRefreshToken(unsaved, "RT-lost");
        Check(unsaved.TokenId is null);
        Directory.Delete(accountPath);
        // 旧版本存在账号文件里的令牌：仍能登录，换新后移走
        AccountStore.Save(new AccountSettings
        {
            AutoLogin = true, RetentionExpiresAt = DateTimeOffset.UtcNow.AddDays(1), RefreshToken = Convert.ToBase64String("RT-old"u8.ToArray())
        });
        requests.Clear();
        Check(Await(LoginViewModel.TryResumeAsync()) is not null && Saved() == "RT-new" && AccountStore.Load().RefreshToken is null);
        Check(requests.Any(r => r.Path == "/token" && r.Body.Contains("refresh_token=RT-old")));
    }

    // 配置不是 JSON、含有不可信的地址：不抛出未处理的异常，不发出令牌，保留授权
    foreach (var body in new[]
             {
                 "<html>portal</html>", "null", """{"issuer":null,"authorization_endpoint":null,"token_endpoint":null,"userinfo_endpoint":null}""",
                 Discovery(issuer: "https://evil.example"),
                 Discovery(token: "https://evil.example/token"), Discovery(authorize: "file:///c:/windows/notepad.exe")
             })
    {
        Reset(wellKnown, 200, body);
        Check(Await(LoginViewModel.TryResumeAsync()) is null && Saved() == "RT-old");
        Check(requests.All(r => r.Path == wellKnown));
    }

    // 令牌请求不跟随重定向
    Reset("/token", 307);
    Check(Await(LoginViewModel.TryResumeAsync()) is null && requests.All(r => r.Path != "/stolen"));

    // 账号信息：暂时的错误保留授权，401 才清除；没有 sub 不算登录
    foreach (var (status, body, saved) in new (int, string, string?)[]
             { (503, "", "RT-new"), (429, "", "RT-new"), (200, "<html>", "RT-new"), (200, "{}", "RT-new"), (401, "", null) })
    {
        Reset("/userinfo", status, body);
        Check(Await(LoginViewModel.TryResumeAsync()) is null && Saved() == saved);
    }

    // 退出登录：无论吊销是否成功都清除本机授权；失败时有提示
    foreach (var (path, status, body, ok) in new[] { ("/revoke", 200, "", true), ("/revoke", 500, "", false), (wellKnown, 200, "<html>", false) })
    {
        Reset();
        Check(Await(LoginViewModel.TryResumeAsync()) is not null);
        Reset(path, status, body);
        var vm = new MainWindowViewModel(new UpdateManifest(), new SettingsViewModel(), new UserAccount("1000", "测试", null, 0));
        var left = false;
        vm.LoginRequested += (_, _) => left = true;
        var logout = vm.LogoutAsync();
        Wait(() => logout.IsCompleted);
        logout.GetAwaiter().GetResult();
        Check(left && Saved() is null && OAuthLogin.Current is null && (vm.LogoutNotice.Length == 0) == ok);
    }

    // 浏览器登录：回调路径必须完全一致；不自动登录时不申请 refresh 令牌，退出时吊销 access 令牌
    foreach (var offline in new[] { false, true })
    {
        Reset();
        var rejected = false;
        var scope = "";
        using var timeout = new CancellationTokenSource(10000);
        var tokens = Await(OAuthLogin.SignInAsync(offline, timeout.Token, url => _ = Task.Run(async () =>
        {
            var query = Query(url);
            overrides["/token"] = (200, TokenBody(IdToken(query["nonce"]), offline));
            scope = query["scope"];
            using var browser = new HttpClient();
            using var wrong = await browser.GetAsync($"{query["redirect_uri"]}EVIL?code=BAD&state={query["state"]}");
            rejected = wrong.StatusCode == HttpStatusCode.NotFound;
            using var right = await browser.GetAsync($"{query["redirect_uri"]}?code=GOOD&state={query["state"]}");
        })));
        Check(rejected && tokens.AccessToken == "AT" && tokens.Subject == "1000" && requests.Any(r => r.Path == "/token" && r.Body.Contains("code=GOOD")));
        Check(scope.Split(' ').Contains("offline_access") == offline);
        Check(Await(OAuthLogin.SignOutAsync()));
        Check(requests.Any(r => r.Path == "/revoke" && r.Body.Contains(offline ? "token=RT-new" : "token=AT")));
    }

    // id_token 校验不通过：不算登录，并吊销已经发出的令牌（#22）
    foreach (var bad in new Func<string, string?>[]
             {
                 _ => null, _ => "not-a-jwt", _ => IdToken("other-nonce"), n => IdToken(n, issuer: "https://evil.example"),
                 n => IdToken(n, audience: "other-client"), n => IdToken(n, expiresIn: -3600), n => IdToken(n, forged: true), n => IdToken(n, alg: "none")
             })
    {
        Reset();
        using var timeout = new CancellationTokenSource(10000);
        var error = Assert<ApiException>(() => Await(OAuthLogin.SignInAsync(true, timeout.Token, Browser(bad))));
        Check(error.Code == "invalid_id_token");
        Wait(() => requests.Any(r => r.Path == "/revoke" && r.Body.Contains("token=RT-new")));
        Check(OAuthLogin.Current is null);
    }

    // 登录窗口：软件清单获取失败不影响登录；账号不一致不算登录（#24）
    foreach (var (sub, ok) in new[] { ("1000", true), ("2000", false) })
    {
        Reset("/userinfo", 200, $$"""{"sub":"{{sub}}"}""");
        overrides["/api/v1/clients/latest"] = (503, "");
        UserAccount? account = null;
        var login = new LoginViewModel(null, Browser(n => IdToken(n))) { AutoLogin = true };
        login.LoggedIn += (_, a) => account = a;
        var run = login.LoginCommand.ExecuteAsync(null);
        Wait(() => run.IsCompleted);
        Check(ok ? account is { CanId: "1000", Email: null } && login.Manifest is null && Saved() == "RT-new"
            : account is null && login.HasError && Saved() == "RT-old");
        if (!ok) Wait(() => requests.Any(r => r.Path == "/revoke" && r.Body.Contains("token=RT-new")));
    }

    // 令牌保存不了：照常登录，主界面提示，不留下令牌（#25）
    foreach (var keyringLocked in OperatingSystem.IsLinux() ? new[] { false, true } : [false])
    {
        Reset();
        AccountStore.SaveRefreshToken(AccountStore.Load(), null);
        UserAccount? account = null;
        var login = new LoginViewModel(null, Browser(n => IdToken(n))) { AutoLogin = true };
        login.LoggedIn += (_, a) => account = a;
        var accountPath = Path.Combine(AppPaths.Data, "account.dev.json");
        if (keyringLocked) File.WriteAllText(locked, "");
        else
        {
            File.Delete(accountPath);
            Directory.CreateDirectory(accountPath);
        }
        var run = login.LoginCommand.ExecuteAsync(null);
        Wait(() => run.IsCompleted);
        if (keyringLocked) File.Delete(locked);
        else Directory.Delete(accountPath);
        bool Warned() => new MainWindowViewModel(null, new SettingsViewModel(), account!).Notices.Any(n => n.Text.Contains("无法安全地保存登录授权"));
        Check(account is not null && Saved() is null && AccountStore.SaveFailed && Warned());
        if (OperatingSystem.IsLinux()) Check(Directory.GetFiles(keyring).Length == 1);
        // 之后保存成功就不再提示
        Reset();
        Check(!AccountStore.SaveFailed && !Warned());
    }

    // 等待服务器响应时关闭登录窗口：之后到达的响应不会登录，也不保存令牌（#28）
    foreach (var path in new[] { "/token", "/userinfo", "/api/v1/clients/latest" })
    {
        Reset();
        AccountStore.SaveRefreshToken(AccountStore.Load(), null);
        var release = new TaskCompletionSource();
        hold = (path, release);
        var loggedIn = false;
        var login = new LoginViewModel(null, Browser(n => IdToken(n))) { AutoLogin = true };
        login.LoggedIn += (_, _) => loggedIn = true;
        var window = new Downloader.Views.LoginWindow { DataContext = login };
        window.Show();
        var run = login.LoginCommand.ExecuteAsync(null);
        Wait(() => requests.Any(r => r.Path == path));
        window.Close();
        Wait(() => run.IsCompleted);
        hold = null;
        release.SetResult();
        Thread.Sleep(100);
        Dispatcher.UIThread.RunJobs();
        Check(!loggedIn && Saved() is null && login.IsIdle);
    }

    // 还在等浏览器时关闭窗口：停止监听，之后的回调连不上（#28）
    {
        Reset();
        var callback = "";
        var login = new LoginViewModel(null, url => callback = Query(url)["redirect_uri"]);
        var window = new Downloader.Views.LoginWindow { DataContext = login };
        window.Show();
        var run = login.LoginCommand.ExecuteAsync(null);
        Wait(() => callback.Length > 0);
        window.Close();
        Wait(() => run.IsCompleted);
        using var probe = new System.Net.Sockets.TcpClient();
        Assert<System.Net.Sockets.SocketException>(() => probe.Connect("127.0.0.1", new Uri(callback).Port), allowDerived: true);
    }
    AccountStore.SaveRefreshToken(AccountStore.Load(), null);
    File.Delete(Path.Combine(AppPaths.Data, "account.dev.json"));
    Directory.Delete(keyring, true);
}
int Child(params string[] arguments)
{
    using var child = StartChild(arguments);
    if (!child.WaitForExit(15000)) { child.Kill(true); throw new TimeoutException("恢复子进程超时"); }
    return child.ExitCode;
}
void Wait(Func<bool> condition)
{
    var clock = Stopwatch.StartNew();
    while (!condition())
    {
        Dispatcher.UIThread.RunJobs();
        if (clock.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("等待异步流程超时");
        Thread.Sleep(10);
    }
}
void Check(bool condition) { if (!condition) throw new Exception("Assertion failed"); }
T Assert<T>(Action action, bool allowDerived = false, Type? alsoAllow = null) where T : Exception
{
    try { action(); }
    catch (Exception ex) when (ex.GetType() == typeof(T) || allowDerived && ex is T || alsoAllow?.IsInstanceOfType(ex) == true)
    {
        return ex as T ?? null!;
    }
    throw new Exception($"Expected {typeof(T).Name}");
}
// 本机 HTTP 服务：每个请求交给 handler 处理
HttpListener Serve(Func<HttpListenerContext, Task> handler, out string address)
{
    using var portProbe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    portProbe.Start();
    var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
    portProbe.Stop();
    var listener = new HttpListener();
    address = $"http://127.0.0.1:{port}/";
    listener.Prefixes.Add(address);
    listener.Start();
    _ = Task.Run(async () =>
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            _ = Task.Run(() => handler(context));
        }
    });
    return listener;
}
void Throws(Action action)
{
    try { action(); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
    throw new Exception("Expected IOException");
}
(ReleaseSnapshot, string) Setup(string name)
{
    var dir = Path.Combine(root, name);
    Directory.CreateDirectory(dir);
    File.WriteAllText(Path.Combine(dir, "a.txt"), "OLD");
    File.WriteAllText(Path.Combine(dir, "stale.txt"), "STALE");
    File.WriteAllText(Path.Combine(dir, "user.txt"), "USER");
    var id = "regression-" + name;
    LocalInstalls.Set(new InstallRecord { Id = id, Version = "1", Path = dir, Files = ["a.txt", "stale.txt"] });
    return (new ReleaseSnapshot(id, "2", new Uri("https://example.test/package.zip"), null, null, "package.zip", 0, ".zip", dir), dir);
}
void Old(ReleaseSnapshot release, string dir)
{
    Check(File.ReadAllText(Path.Combine(dir, "a.txt")) == "OLD");
    Check(File.ReadAllText(Path.Combine(dir, "stale.txt")) == "STALE");
    Check(LocalInstalls.Find(release.Id)?.Version == "1");
}
string Package(params (string Name, string Content)[] entries)
{
    var path = Path.Combine(root, Guid.NewGuid() + ".zip");
    using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
    foreach (var (name, content) in entries)
    {
        using var writer = new StreamWriter(zip.CreateEntry("app/" + name).Open());
        writer.Write(content);
    }
    return path;
}
