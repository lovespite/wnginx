using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Wnginx;
using Yarp.ReverseProxy.Forwarder;

Console.OutputEncoding = Encoding.UTF8;
try { return await RunAsync(args); }
catch (Exception error)
{
    Console.Error.WriteLine($"Wnginx 启动失败：{error.Message}");
    return 1;
}

static async Task<int> RunAsync(string[] args)
{
    var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Wnginx");
    bool reset = false, login = false, stop = false, showTask = false;
    string? listen = null, newsDirectory = null, resumePipe = null;
    int? admin = null;
    for (int i = 0; i < args.Length; ++i)
    {
        switch (args[i])
        {
            case "--resume-update" when i + 1 < args.Length: resumePipe = args[++i]; break;
            case "--data" when i + 1 < args.Length: directory = args[++i]; break;
            case "--news-dir" when i + 1 < args.Length: newsDirectory = args[++i]; break;
            case "--listen" when i + 1 < args.Length: listen = args[++i]; break;
            case "--admin-port" when i + 1 < args.Length: admin = int.Parse(args[++i]); break;
            case "--reset-password": reset = true; break;
            case "--login": login = true; break;
            case "--stop": stop = true; break;
            case "--show-task": showTask = true; break;
            case "--help":
                Console.WriteLine("""
                    Wnginx · Windows 用户模式网页服务管理器
                    --data DIR          数据目录，默认 %LOCALAPPDATA%\Wnginx
                    --news-dir DIR      News! 目录，优先于 WNGINX_NEWS_DIR，默认使用数据目录下的 news
                    --listen IP:PORT    设置并保存网关地址，默认 0.0.0.0:8080
                    --admin-port PORT   设置并保存管理面板端口，默认 9080
                    --reset-password    启动时重新生成管理密码
                    --stop              停止该数据目录对应的实例
                    --show-task         预览登录任务 XML，不进行注册

                    环境变量 WNGINX_ALLOW_REMOTE_ADMIN=1 或 true 允许通过服务器 IPv4 地址远程管理，默认仅限本机。
                    环境变量 WNGINX_LDAP_DOMAIN 指定应用中心和系统升级的 LDAP 登录域。
                    填本机名可在应用中心验证本地账号，系统升级仍需 LDAP 域。
                    """);
                return 0;
            default: throw new ArgumentException($"无法识别参数 {args[i]}，使用 --help 查看用法。");
        }
    }

    directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
    using var identity = WindowsIdentity.GetCurrent();
    var key = identity.User!.Value + "|" + directory.ToUpperInvariant();
    var instance = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..20];
    if (newsDirectory != null) newsDirectory = News.ResolveDirectory(newsDirectory);
    var task = new LoginTask(directory, instance, newsDirectory);
    if (showTask) { Console.WriteLine(task.BuildXml()); return 0; }
    var eventName = @"Local\Wnginx-" + instance;
    if (stop)
    {
        if (!EventWaitHandle.TryOpenExisting(eventName + "-stop", out var signal))
            throw new InvalidOperationException("未找到运行中的实例。");
        using (signal) signal.Set();
        return 0;
    }
    if (login && resumePipe == null && EventWaitHandle.TryOpenExisting(eventName + "-reload", out var existing))
    {
        using (existing) existing.Set();
        return 0;
    }
    using var resume = resumePipe == null ? null : new UpdateProtocol.Connection(resumePipe);
    var restore = resume == null ? null : await resume.ReadAsync(UpdateJson.Default.UpdateResume);
    if (restore != null)
    {
        if (restore.Version != ProductInfo.BackendVersion)
            throw new InvalidOperationException("升级后的运行版本与预期不符。");
        // A previous installation may legitimately be missing a separately deployed asset.
        if (!restore.Rollback) UpdatePackage.CheckAssets(AppContext.BaseDirectory);
    }
    var domain = Environment.GetEnvironmentVariable("WNGINX_LDAP_DOMAIN");
    using var update = new SelfUpdate(directory, newsDirectory, login, restore != null, domain);
    Directory.CreateDirectory(directory);
    using var singleInstance = new FileStream(Path.Join(directory, "running.lock"), FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None);
    using var shutdown = new EventWaitHandle(false, EventResetMode.AutoReset, eventName + "-stop");
    using var reload = new EventWaitHandle(false, EventResetMode.AutoReset, eventName + "-reload");
    var file = Path.Join(directory, "settings.json");
    var original = Files.Load(file, AppJson.Default.Settings, new Settings());
    var settings = original with { AdminPort = admin ?? original.AdminPort };
    if (listen != null)
    {
        var parts = listen.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[1], out var port))
            throw new ArgumentException("请使用 IP:端口，例如 --listen 10.42.0.1:8080");
        settings = settings with { Address = parts[0], Port = port };
    }
    settings.Validate();
    var credential = ControlPanel.LoadCredential(directory, reset, login || restore != null);
    using var processes = new ProcessManager(directory, settings.Address);
    using var traffic = new TrafficStore(directory);
    var notices = new NoticeStore(directory);
    var news = new News(newsDirectory ?? News.ResolveDirectory(Environment.GetEnvironmentVariable("WNGINX_NEWS_DIR"))
        ?? Path.Join(directory, "news"));
    var services = new Services(directory, settings, processes, traffic);
    var remoteAdmin = Environment.GetEnvironmentVariable("WNGINX_ALLOW_REMOTE_ADMIN")?.Trim();
    var allowRemoteAdmin = remoteAdmin == "1" || string.Equals(remoteAdmin, "true", StringComparison.OrdinalIgnoreCase);
    var panel = new ControlPanel(settings, services, task, credential, notices, news, allowRemoteAdmin, update);

    var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
    {
        ContentRootPath = AppContext.BaseDirectory,
        EnvironmentName = Environments.Production
    });
    builder.Configuration.Sources.Clear();
    builder.Logging.ClearProviders();
    builder.Logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning);
    builder.WebHost.ConfigureKestrel(server =>
    {
        server.AddServerHeader = false;
        server.Listen(IPAddress.Parse(settings.Address), settings.Port, e => e.Protocols = HttpProtocols.Http1);
        server.Listen(allowRemoteAdmin ? IPAddress.Any : IPAddress.Loopback, settings.AdminPort,
            e => e.Protocols = HttpProtocols.Http1);
    });
    builder.Services.AddHttpForwarder();
    await using var app = builder.Build();
    using var auth = new DashboardAuth(directory, settings.Port, domain);
    using var gateway = new Gateway(services, processes, app.Services.GetRequiredService<IHttpForwarder>(), traffic, notices, news, auth);
    app.UseWebSockets();
    app.Run(context => context.Connection.LocalPort == settings.AdminPort
        ? panel.HandleAsync(context) : gateway.HandleAsync(context));

    await app.StartAsync();
    if (settings != original) Files.Save(file, AppJson.Default.Settings, settings);
    var failures = services.StartConfigured(restore?.Running.ToHashSet(StringComparer.Ordinal));
    Console.WriteLine($"管理面板  {settings.Panel}/");
    if (allowRemoteAdmin)
        Console.WriteLine($"已开启远程管理，面板监听所有 IPv4 网卡的 {settings.AdminPort} 端口。HTTP 不加密，请仅在可信网络中使用。");
    Console.WriteLine($"应用中心  http://{(settings.Address == "0.0.0.0" ? "127.0.0.1" : settings.Address)}:{settings.Port}/_wnginx/");
    Console.WriteLine($"网站监听  {settings.Listen}/");
    if (settings.Address == "0.0.0.0") Console.WriteLine("网站监听所有 IPv4 网卡。仅限本机使用时请设置 --listen 127.0.0.1:8080。");
    Console.WriteLine($"数据目录  {directory}");
    Console.WriteLine("Wnginx ready. 使用 Ctrl+C 或 Wnginx.exe --stop 停止。");
    Console.WriteLine($"{ProductInfo.Label} · Powered by mailto:{ProductInfo.SupportEmail}");
    if (login) NativeMethods.FreeConsole();
    var onStop = ThreadPool.RegisterWaitForSingleObject(shutdown, (_, _) => app.Lifetime.StopApplication(),
        null, Timeout.Infinite, true);
    var onReload = ThreadPool.RegisterWaitForSingleObject(reload, (_, _) =>
    {
        using var write = update.TryWrite();
        if (write != null) services.StartConfigured();
    }, null, Timeout.Infinite, false);
    if (resume != null)
    {
        await resume.ConfirmAsync(failures);
        resume.Dispose();
        update.Ready();
    }
    try { await app.WaitForShutdownAsync(); }
    finally
    {
        onStop.Unregister(null);
        onReload.Unregister(null);
    }
    return 0;
}

internal static partial class NativeMethods
{
    [LibraryImport("kernel32.dll")]
    internal static partial int FreeConsole();
}
