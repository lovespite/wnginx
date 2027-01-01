using System.Net.NetworkInformation;

namespace Wnginx;

// Writes are serialized. Readers see a complete, sorted route table, including
// disabled mounts, so stopping a child cannot expose a parent's content.
internal sealed partial class Services
{
    private readonly Lock _gate = new();
    private readonly string _directory;
    private readonly Settings _settings;
    private readonly ProcessManager _processes;
    private readonly TrafficStore _traffic;
    private readonly string _file;
    private readonly CardImages _images;
    private readonly HashSet<string> _enabled = [];
    private ServiceConfig[] _configs;
    private volatile Mount[] _routes = [];

    public Services(string directory, Settings settings, ProcessManager processes, TrafficStore traffic)
    {
        _directory = directory;
        _settings = settings;
        _processes = processes;
        _traffic = traffic;
        _file = Path.Join(directory, "services.json");
        _apiKeyFile = Path.Join(directory, "api-keys.json");
        _images = new CardImages(directory);
        var uploads = new Dictionary<string, byte[]>();
        _configs = Files.Load(_file, AppJson.Default.ServiceConfigArray, []);
        _apiKeys = LoadApiKeys(_apiKeyFile);
        var migrated = _configs.Select(c => CardImages.ExtractUploads(c, uploads)).ToArray();
        foreach (var service in migrated)
        {
            service.Validate(settings, checkFiles: false);
            CheckUnique(service, migrated.Where(other => !ReferenceEquals(other, service)));
        }
        // Keep the exact original, including every inline image, before changing any files.
        if (uploads.Count > 0)
        {
            var backup = _file + "." + Guid.NewGuid().ToString("N") + ".bak";
            File.Copy(_file, backup);
            Console.WriteLine($"卡片图片迁移前的服务配置已备份到 {backup}");
        }
        if (uploads.Count > 0 || _configs.Any(c => c.CardIllustration.Length == 0))
        {
            var usage = IllustrationUsage();
            Commit(migrated.Select(c => c.CardIllustration.Length != 0
                ? c : c with { CardIllustration = PickIllustration(usage) }).ToArray(), uploads);
        }
        Refresh();
    }

    private Dictionary<string, int> IllustrationUsage()
    {
        var usage = Dashboard.Presets.Keys.ToDictionary(key => key, _ => 0);
        foreach (var c in _configs)
            if (usage.TryGetValue(c.CardIllustration, out int count)) usage[c.CardIllustration] = count + 1;
        return usage;
    }

    // Draw at random from the least-used presets, keeping the gallery diverse
    // even if a batch of services all run on the same backend.
    private static string PickIllustration(Dictionary<string, int> usage)
    {
        int min = usage.Values.Min();
        var pool = usage.Where(pair => pair.Value == min).Select(pair => pair.Key).ToArray();
        var chosen = pool[Random.Shared.Next(pool.Length)];
        usage[chosen]++;
        return chosen;
    }

    private static void CheckUnique(ServiceConfig service, IEnumerable<ServiceConfig> others)
    {
        foreach (var other in others)
        {
            if (other.Prefix == service.Prefix || other.Id == service.Id)
                throw new ArgumentException("路径前缀或服务 ID 已被使用。");
            if (service.Managed && other.Managed && other.Port == service.Port)
                throw new ArgumentException("另一个受管进程已配置此端口。");
        }
    }

    public Mount[] Routes => _routes;

    public bool Running(Mount mount) => mount.Enabled &&
        (!mount.Config.Managed || _processes.Status(mount.Config.Id).State == "running");

    public Task ServeImageAsync(HttpContext context, string url, bool includeStopped)
    {
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.Headers.Allow = "GET, HEAD";
            context.Response.StatusCode = 405;
        }
        else if (CardImages.IsReference(url) &&
            _routes.Any(m => m.Config.UsesImage(url) && (includeStopped || Running(m))))
            return _images.ServeAsync(context, url);
        else context.Response.StatusCode = 404;
        return Task.CompletedTask;
    }

    public ServiceView[] Views()
    {
        lock (_gate)
        {
            return _configs.Select(config =>
            {
                var state = config.Managed ? _processes.Status(config.Id) :
                    new ProcessState(_enabled.Contains(config.Id) ? "active" : "disabled", null, null);
                var stats = _traffic.Read(config.Id);
                return new ServiceView(config, state.State, state.Pid, state.ExitCode,
                    stats.Clicks, stats.Visits, stats.Heat, config.Packaged ? PackageFiles.Root(_directory, config) : "");
            }).ToArray();
        }
    }

    private void Refresh() => _routes = _configs.OrderByDescending(c => c.Prefix.Length)
        .Select(c => new Mount(c, _enabled.Contains(c.Id))).ToArray();

    public string[] RunningIds()
    {
        lock (_gate) return _configs.Where(IsLive).Select(c => c.Id).ToArray();
    }

    public int StartConfigured(HashSet<string>? restore = null)
    {
        lock (_gate)
        {
            var failures = 0;
            foreach (var service in _configs.Where(s => restore?.Contains(s.Id) ?? s.AutoStart))
            {
                try
                {
                    if (service.Managed) _processes.Stop(service.Id);
                    Start(service);
                }
                catch (Exception e)
                {
                    failures++;
                    _processes.Log(service.Id, $"启动失败：{e.Message}");
                }
            }
            Refresh();
            return failures;
        }
    }

    private void Start(ServiceConfig service)
    {
        if (service.Managed)
        {
            if (_processes.Status(service.Id).State == "running") return;
            if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(ep => ep.Port == service.Port))
                throw new InvalidOperationException($"端口 {service.Port} 已有进程监听。如需接入该进程，请选择仅代理。");
            _processes.Start(service);
        }
        else _processes.Log(service.Id, "启用路由 " + service.Prefix);
        _enabled.Add(service.Id);
    }

    private void Stop(ServiceConfig config)
    {
        _enabled.Remove(config.Id);
        if (config.Managed) _processes.Stop(config.Id);
        else _processes.Log(config.Id, "停用路由 " + config.Prefix);
    }

    private void Commit(ServiceConfig[] next, Dictionary<string, byte[]>? uploads = null, ServiceConfig? previous = null)
    {
        // Publish complete files before their references. Retire old files only after
        // the JSON replacement succeeds, and only if no other service still uses them.
        var created = new List<string>();
        try
        {
            if (uploads != null) _images.Store(uploads, created);
            Files.Save(_file, AppJson.Default.ServiceConfigArray, next);
        }
        catch
        {
            foreach (var url in created) _images.RemoveUnused(url, _configs);
            throw;
        }
        _configs = next;
        if (previous == null) return;
        _images.RemoveUnused(previous.CardIcon, next);
        _images.RemoveUnused(previous.CardIllustration, next);
    }

    private ServiceConfig Prepare(ServiceConfig config, ServiceConfig? old, Dictionary<string, byte[]> uploads, bool checkFiles)
    {
        // Only the pause/resume actions change a window. A stale editor or ZIP
        // update must neither cancel a new pause nor restore a cancelled one.
        config = config with { Maintenance = old?.Maintenance is { } m && m.End > DateTimeOffset.UtcNow ? m : null };
        if (config.CardIllustration == "")
            config = config with { CardIllustration = old?.CardIllustration ?? PickIllustration(IllustrationUsage()) };
        // An edit can retain its own images. New images must pass upload validation.
        if ((CardImages.IsReference(config.CardIcon) && config.CardIcon != old?.CardIcon) ||
            (CardImages.IsReference(config.CardIllustration) && config.CardIllustration != old?.CardIllustration))
            throw new ArgumentException("图片引用无效，请重新上传。");
        config = CardImages.ExtractUploads(config, uploads);
        config.Validate(_settings, checkFiles);
        if (config.Prefix == "/" && old?.Prefix != "/")
            throw new ArgumentException("根路径已用于应用中心，请为服务指定独立路径。");
        CheckUnique(config, _configs.Where(c => c != old));
        return config;
    }

    private bool IsLive(ServiceConfig service) => service.Managed
        ? _processes.Status(service.Id).State == "running" : _enabled.Contains(service.Id);

    private ServiceConfig[] WithService(ServiceConfig config, ServiceConfig? old) => old is null
        ? [.. _configs, config] : _configs.Select(c => c == old ? config : c).ToArray();

    public void Save(ServiceConfig config)
    {
        lock (_gate)
        {
            ServiceConfig? old = null;
            if (config.Id == "") config = config with { Id = Guid.NewGuid().ToString("N") };
            else old = Find(config.Id);
            config = config with { Packaged = old?.Packaged == true, PreferHtm = old?.PreferHtm == true };
            if (config.Packaged && PackageRoot(config) != PackageRoot(old!))
                throw new ArgumentException("不能在静态网站和动态网站之间切换。");
            var uploads = new Dictionary<string, byte[]>();
            config = Prepare(config, old, uploads, checkFiles: true);
            if (config.Packaged) CheckPackagePaths(config, PackageRoot(old!));
            var run = old is null ? config.AutoStart : (!old.AutoStart && config.AutoStart) || IsLive(old);
            Commit(WithService(config, old), uploads, old);
            try
            {
                // Updating presentation or proxy options should not interrupt live connections.
                var relaunch = old is not null &&
                    (old.Managed != config.Managed || (old.Managed && !old.SameLaunchOptions(config)));
                if (relaunch) Stop(old!);
                if (run && (relaunch || !_enabled.Contains(config.Id) ||
                    (config.Managed && _processes.Status(config.Id).State != "running"))) Start(config);
            }
            catch (Exception e)
            {
                _processes.Log(config.Id, "配置已保存，应用失败：" + e.Message);
                throw new ApplyException("配置已保存，应用失败：" + e.Message, e);
            }
            finally { Refresh(); }
        }
    }

    public void SetMaintenance(string id, RouteMaintenance? maintenance)
    {
        lock (_gate)
        {
            var service = Find(id);
            if (maintenance != null)
            {
                maintenance.Validate();
                if (maintenance.End <= DateTimeOffset.UtcNow)
                    throw new ArgumentException("维护结束时间必须晚于当前时间。");
                maintenance = maintenance with { Reason = maintenance.Reason.Trim() };
            }
            if (service.Maintenance == maintenance) return;
            Commit(WithService(service with { Maintenance = maintenance }, service));
            Refresh();
            _processes.Log(id, maintenance == null ? "已取消路由维护" :
                $"已设置路由维护：{maintenance.Start:O} 至 {maintenance.End:O}");
        }
    }

    public void Execute(string id, string action)
    {
        lock (_gate)
        {
            var service = Find(id);
            try
            {
                if (action == "delete")
                {
                    Commit(_configs.Where(c => c != service).ToArray(), previous: service);
                    _traffic.Remove(service.Id);
                    Stop(service);
                    RemoveApiKeys(service.Id);
                }
                else if (action == "stop") Stop(service);
                else if (action is "start" or "restart")
                {
                    if (action == "restart") Stop(service);
                    Start(service);
                }
                else throw new ArgumentException("未知操作。");
            }
            catch (Exception e)
            {
                _processes.Log(id, e.Message);
                throw;
            }
            finally { Refresh(); }
        }
    }

    private ServiceConfig Find(string id) => _configs.FirstOrDefault(c => c.Id == id)
        ?? throw new KeyNotFoundException("服务不存在。");

    public LogView Logs(string id)
    {
        lock (_gate) return new(_processes.ReadLog(Find(id).Id, 300));
    }
}

internal sealed record Mount(ServiceConfig Config, bool Enabled)
{
    public string Destination { get; } = $"http://127.0.0.1:{Config.Port}";
    public int Depth { get; } = Config.Prefix == "/" ? 0 : Config.Prefix.Count(c => c == '/');
    public bool Matches(string path) => Matches(Config.Prefix, path);
    public static bool Matches(string prefix, string path) => prefix == "/" ||
        (path.StartsWith(prefix, StringComparison.Ordinal) &&
            (path.Length == prefix.Length || path[prefix.Length] == '/'));
}
