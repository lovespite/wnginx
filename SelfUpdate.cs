using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using static Wnginx.UpdateProtocol;

namespace Wnginx;

internal sealed record UpdateState(string Version, bool Available, string? Reason, UpdateResult? Last);
internal sealed record UpdateInspection(string Id, string Version, long Size);
internal sealed record UpdateRequest([property: JsonRequired] string Id, [property: JsonRequired] string Encrypted);
internal sealed record UpdateAccepted(string Id);

internal sealed class SelfUpdate : IDisposable
{
    private sealed record Staged(string Id, string Version, Dictionary<string, string> Files, long Expires);
    private sealed class WriteLease(SelfUpdate owner) : IDisposable
    {
        public void Dispose() { lock (owner._gate) owner._writes--; }
    }

    private readonly Lock _gate = new();
    private readonly string _data;
    private readonly string? _news;
    private readonly bool _login;
    private readonly DomainLogin _approval;
    private readonly FileStream? _registration;
    private readonly Timer _expiry;
    private bool _switching;
    private int _writes;
    private Staged? _staged;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    public SelfUpdate(string data, string? news, bool login, bool resuming, string? domain)
    {
        _data = data;
        _news = news;
        _login = login;
        _approval = new(domain, ldapOnly: true);
        _switching = resuming;
        try { _registration = Register(resuming); }
        catch (Exception e) when (!resuming && e is UnauthorizedAccessException or IOException)
        {
            // Read-only installations can still serve sites.
            Console.Error.WriteLine($"无法登记安装目录，已禁用自升级：{e.Message}");
        }
        _expiry = new Timer(_ => Expire(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Ready() { lock (_gate) _switching = false; }

    // Other management requests can run concurrently. Applying an update requires
    // exclusive access from the service-state snapshot through process shutdown.
    public IDisposable? TryWrite()
    {
        lock (_gate)
        {
            if (_switching) return null;
            _writes++;
            return new WriteLease(this);
        }
    }

    private static string? CheckHelper()
    {
        try
        {
            var path = PathUnder(Root, Helper);
            if (!File.Exists(path)) return $"请将发布包中的 {Helper} 放在程序目录。";
            var info = FileVersionInfo.GetVersionInfo(path);
            if (info.ProductName != "Wnginx.Updater" || info.FileMajorPart != 1 || info.FileMinorPart < 1)
                return "安装目录中的升级程序无法识别或协议不兼容，请手动更新。";
            return null;
        }
        catch (Exception e) { return $"无法检查升级程序：{e.Message}"; }
    }

    private string? DisabledReason()
    {
        if (_approval.DisabledReason is { } reason) return reason;
        if (_registration == null || !string.Equals(Environment.ProcessPath, Path.Join(Root, Server),
            StringComparison.OrdinalIgnoreCase) || File.Exists(Path.Join(Root, "Wnginx.runtimeconfig.json")))
            return "请从可写目录运行完整的 Windows x64 原生发布版。";
        return CheckHelper();
    }

    public UpdateState State()
    {
        UpdateResult? result = null;
        var path = History(_data);
        if (File.Exists(path))
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            result = JsonSerializer.Deserialize(file, UpdateJson.Default.UpdateResult);
            if (result?.State == "pending" && File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddMinutes(-3))
                result = result with { State = "failed", Message = "未收到升级结果，请检查当前版本和升级日志。" };
        }
        var reason = DisabledReason();
        lock (_gate) return new(ProductInfo.BackendVersion, !_switching && reason == null, reason, result);
    }

    private void Expire()
    {
        lock (_gate)
        {
            if (_staged != null && _staged.Expires <= Environment.TickCount64) Discard();
        }
    }

    private void Discard()
    {
        if (_staged == null) return;
        var id = _staged.Id;
        _staged = null;
        try { RemoveDirectory(Job(id)); }
        catch (Exception e) { Console.Error.WriteLine($"无法清理升级暂存目录：{e.Message}"); }
    }

    private void CheckSpace(IEnumerable<string> files)
    {
        var news = _news ?? News.ResolveDirectory(Environment.GetEnvironmentVariable("WNGINX_NEWS_DIR"))
            ?? Path.Join(_data, "news");
        long required = 4 * 1024 * 1024;
        foreach (var name in files)
        {
            var target = PathUnder(Root, name);
            if (target.StartsWith(Path.TrimEndingDirectorySeparator(news) + '\\', StringComparison.OrdinalIgnoreCase) ||
                (!string.Equals(Path.TrimEndingDirectorySeparator(Root), _data, StringComparison.OrdinalIgnoreCase) &&
                 _data.StartsWith(Root, StringComparison.OrdinalIgnoreCase) &&
                 target.StartsWith(_data + '\\', StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("程序文件与数据或 News! 目录重叠，请先调整目录。");
            if (File.Exists(target)) required += new FileInfo(target).Length;
        }
        if (new DriveInfo(Root).AvailableFreeSpace < required)
            throw new InvalidOperationException("程序目录所在磁盘空间不足，无法备份旧版。");
        var configSize = new[] { "settings.json", "services.json" }
            .Select(name => PathUnder(_data, name)).Where(File.Exists).Sum(file => new FileInfo(file).Length);
        if (ServiceConfig.IsLocalPath(_data))
        {
            var dataDrive = new DriveInfo(_data);
            if (dataDrive.Name.Equals(new DriveInfo(Root).Name, StringComparison.OrdinalIgnoreCase))
                configSize += required;
            if (dataDrive.AvailableFreeSpace < configSize + 1024 * 1024)
                throw new InvalidOperationException("数据目录所在磁盘空间不足，无法备份配置。");
        }
    }

    public UpdateInspection Inspect(Stream stream, long size, CancellationToken ct)
    {
        lock (_gate)
        {
            if (DisabledReason() is { } reason) throw new InvalidOperationException(reason);
            Discard();
            var id = Guid.NewGuid().ToString("N");
            var job = Job(id);
            try
            {
                var stage = PackageFiles.CreateDirectory(Path.Join(job, "stage"));
                var (version, files) = UpdatePackage.Extract(stream, stage, ct);
                CheckSpace(files.Keys);
                _staged = new(id, version, files, Environment.TickCount64 + (long)Lifetime.TotalMilliseconds);
                _expiry.Change(Lifetime, Timeout.InfiniteTimeSpan);
                return new(id, version, size);
            }
            catch
            {
                RemoveDirectory(job);
                throw;
            }
        }
    }

    public void RequireDomain() => _approval.RequireConfigured();

    private Staged RequireStaged(string id)
    {
        if (_staged == null || id != _staged.Id || Environment.TickCount64 >= _staged.Expires)
            throw new InvalidOperationException("预检已失效，请重新上传升级包。");
        return _staged;
    }

    public LoginKey IssueKey(string id, IPAddress remote)
    {
        RequireDomain();
        lock (_gate) RequireStaged(id);
        return _approval.Issue(remote, $"{id}/{remote}");
    }

    public async Task ApplyAsync(UpdateRequest input, Services services, IPAddress remote, CancellationToken ct)
    {
        RequireDomain();
        var id = input.Id;
        lock (_gate) RequireStaged(id);
        // A browser's existing session cannot authorize a system update. Recheck
        // the exact ticket after the LDAP round trip before consuming the stage.
        var name = await _approval.VerifyAsync(remote, input.Encrypted, ct, $"{id}/{remote}");
        UpdatePlan plan;
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (_switching || _writes != 0)
                throw new InvalidOperationException("有其他管理操作正在进行，请稍后再试。");
            var stage = RequireStaged(id);
            if (DisabledReason() is { } reason) throw new InvalidOperationException(reason);
            CheckSpace(stage.Files.Keys);
            plan = new(id, Environment.ProcessId, ProductInfo.BackendVersion, stage.Version, _data, _news,
                _login, services.RunningIds(), stage.Files, $"{_approval.Domain}\\{name}", remote.ToString(), DateTimeOffset.Now);
            _switching = true;
            _staged = null; // The helper owns these files after a successful hand-off.
        }
        try
        {
            Record(plan, "pending", $"正在升级至 v{plan.Version}，请等待服务恢复。");
            await LaunchAsync(Helper, "--apply", plan, UpdateJson.Default.UpdatePlan);
        }
        catch (Exception error)
        {
            try
            {
                RemoveDirectory(Job(plan.Id));
                Record(plan, "failed", $"未能启动升级，当前版本继续运行。{error.Message}");
            }
            finally { Ready(); }
            throw new InvalidOperationException($"升级程序未就绪，当前版本继续运行。{error.Message}", error);
        }
    }

    public void Dispose()
    {
        _approval.Dispose();
        _expiry.Dispose();
        lock (_gate) Discard();
        _registration?.Dispose();
    }
}
