using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;

namespace Wnginx;

internal sealed record PackageResult(bool Ok, string Id, int Created, int Updated, int Skipped, int Removed);

internal sealed partial class Services
{
    public int AvailablePort()
    {
        var used = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(ep => ep.Port).ToHashSet();
        used.Add(_settings.AdminPort);
        used.Add(_settings.Port);
        used.UnionWith(Routes.Select(m => m.Config.Port));
        return Enumerable.Range(8000, 65536 - 8000).FirstOrDefault(p => !used.Contains(p));
    }

    public PackageSuggestion Inspect(SiteArchive archive, string kind, DeployManifest? manifest)
    {
        var isStatic = manifest != null ? !manifest.Config.Managed : kind switch
        {
            "static" => true,
            "dynamic" => false,
            _ => throw new ArgumentException("请选择静态网站或动态网站。")
        };
        archive.ValidateType(isStatic);
        if (manifest != null)
        {
            var c = manifest.Config;
            return new(c.Kind, c.Entry, c.WorkingDirectory, c.Arguments, c.Environment, c.Port,
                "已读取 wnginx.deploy.xml，请核对配置后再部署。", c, manifest.AutoPort);
        }
        if (isStatic) return new("static", "", "", [], [], 0, "已确认 ZIP 根目录包含首页。");
        return PackageDetection.Detect(archive.Files, AvailablePort());
    }

    private string PackageRoot(ServiceConfig config)
    {
        if (!config.Packaged) throw new ArgumentException("仅支持通过 ZIP 创建的网站。");
        return PackageFiles.Root(_directory, config);
    }

    public PackageDirectory ListFiles(string id, string path)
    {
        lock (_gate) return PackageFiles.List(PackageRoot(Find(id)), path);
    }

    public PackageText Text(string id, string path, PackageText? edit = null)
    {
        lock (_gate) return PackageFiles.Text(PackageRoot(Find(id)), path, edit);
    }

    private static void CheckPackagePaths(ServiceConfig config, string root)
    {
        if (config.Kind == "static" && config.Entry.Equals(root, StringComparison.OrdinalIgnoreCase)) return;
        if (!config.Managed || !config.Entry.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) ||
            !(config.WorkingDirectory.Equals(root, StringComparison.OrdinalIgnoreCase) ||
              config.WorkingDirectory.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("网站类型不能改变，入口和工作目录必须位于包内。");
        PackageFiles.ValidatePath(config.Entry[(root.Length + 1)..].Replace('\\', '/'));
        if (config.WorkingDirectory.Length > root.Length)
            PackageFiles.ValidatePath(config.WorkingDirectory[(root.Length + 1)..].Replace('\\', '/'));
        using var directory = PackageFiles.OpenDirectory(config.WorkingDirectory);
        using var entry = File.OpenHandle(config.Entry, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (!StaticSite.MatchesOpenedPath(entry, config.Entry)) throw new ArgumentException("入口不能是链接或短文件名。");
    }

    public PackageResult Deploy(ServiceConfig config, SiteArchive archive, bool full, bool overwriteData, CancellationToken ct)
    {
        if (config.Kind != "static" && !config.Managed) throw new ArgumentException("请选择静态网站或受管进程。");
        archive.ValidateType(config.Kind == "static");
        var create = config.Id == "";
        if (!create && !Guid.TryParseExact(config.Id, "N", out _)) throw new ArgumentException("无效的服务 ID。");
        config = config with { Packaged = true, Id = create ? Guid.NewGuid().ToString("N") : config.Id };
        var root = PackageRoot(config);
        var preserve = config.Managed && !create && !overwriteData;
        config = config with
        {
            PreferHtm = !config.Managed && !archive.Files.ContainsKey("index.html"),
            Entry = config.Managed ? PackageFiles.Resolve(root, config.Entry) : root,
            WorkingDirectory = config.Managed ? PackageFiles.Resolve(root, config.WorkingDirectory, allowRoot: true) : ""
        };
        // Decompression is independent of the live tree. Do it outside the service
        // lock and before stopping a running backend. All moves stay on one volume.
        var parent = PackageFiles.CreateDirectory(Path.GetDirectoryName(root)!);
        var stage = PackageFiles.CreateDirectory(Path.Join(parent, ".stage-" + Guid.NewGuid().ToString("N")));
        try
        {
            int skipped = archive.Extract(stage, preserve, ct);
            if (config.Managed) PackageFiles.CreateDirectory(Path.Join(stage, "data"));
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                var old = create ? null : Find(config.Id);
                if (old != null && PackageRoot(old) != root)
                    throw new ArgumentException("不能在静态网站和动态网站之间切换。");
                var uploads = new Dictionary<string, byte[]>();
                config = Prepare(config, old, uploads, checkFiles: false);
                var result = new PackageResult(true, config.Id, archive.Files.Count - skipped, 0, skipped, 0);
                return ActivatePackage(config, old, uploads, archive, stage, root, full, preserve, result);
            }
        }
        finally { CleanTemporaryDirectory(stage); }
    }

    private static void CleanTemporaryDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception e) { Console.Error.WriteLine($"未能清理临时目录 {path}：{e.Message}"); }
    }

    // Overlay in reverse: the extracted files are already in stage. Copy only
    // missing old paths, never following junctions or touching the live files.
    private static PackageResult Merge(string root, string stage, SiteArchive archive,
        bool full, bool preserve, PackageResult result)
    {
        int updated = 0, removed = 0;
        void Visit(string directory, string prefix)
        {
            using var handle = PackageFiles.OpenDirectory(directory);
            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                var path = prefix + item.Name;
                try
                {
                    var target = PackageFiles.Resolve(stage, path);
                    if ((item.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                        throw new InvalidDataException("旧目录中存在链接或特殊文件，不能安全更新。");
                    var keep = preserve && SiteArchive.IsData(path);
                    if (item is DirectoryInfo)
                    {
                        if (!full || keep) PackageFiles.CreateDirectory(target);
                        Visit(item.FullName, path + "/");
                    }
                    // Older versions extracted the manifest as an ordinary file.
                    // Keep that copy in the backup, outside the new site's root.
                    else if (archive.ManifestEntry != null && path.Equals(DeployManifest.FileName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    else if (!keep && archive.Files.ContainsKey(path)) updated++;
                    else if (full && !keep) removed++;
                    else File.Copy(item.FullName, target);
                }
                catch (Exception e) when (e is not PackageException) { throw new PackageException(path, e); }
            }
        }
        Visit(root, "");
        return result with { Updated = updated, Created = result.Created - updated, Removed = removed };
    }

    private string BackupFolder(string id)
    {
        var backups = PackageFiles.CreateDirectory(Path.Join(_directory, "backups"));
        var service = PackageFiles.CreateDirectory(Path.Join(backups, id));
        return PackageFiles.CreateDirectory(Path.Join(service, Guid.NewGuid().ToString("N")));
    }

    private void StartPackage(ServiceConfig config)
    {
        Start(config);
        if (!config.Managed) return;
        // Process.Start may succeed even if the script immediately fails to load.
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(8))
        {
            var status = _processes.Status(config.Id);
            if (status.State != "running")
                throw new InvalidOperationException($"进程在启动期间退出（退出码 {status.ExitCode}），请检查服务日志。");
            if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(ep =>
                ep.Port == config.Port && (config.Redirect || ep.Address.Equals(IPAddress.Loopback) ||
                    ep.Address.Equals(IPAddress.Any) || ep.Address.Equals(IPAddress.IPv6Any)))) return;
            Thread.Sleep(100);
        }
        throw new InvalidOperationException($"启动后 8 秒内未监听端口 {config.Port}，请检查入口、依赖和端口设置。");
    }

    private PackageResult ActivatePackage(ServiceConfig config, ServiceConfig? old, Dictionary<string, byte[]> uploads,
        SiteArchive archive, string stage, string root, bool full, bool preserve, PackageResult result)
    {
        var wasLive = old != null && IsLive(old);
        var run = wasLive || (old?.AutoStart != true && config.AutoStart);
        string? backup = null;
        bool movedOld = false, installed = false;
        var source = "原网站";
        try
        {
            if (old != null)
            {
                Stop(old);
                Refresh();
                result = Merge(root, stage, archive, full, preserve, result);
            }
            source = config.Managed ? config.Entry[(root.Length + 1)..] : "ZIP 根目录";
            var staged = config with
            {
                Entry = stage + config.Entry[root.Length..],
                WorkingDirectory = config.Managed ? stage + config.WorkingDirectory[root.Length..] : ""
            };
            staged.Validate(_settings, checkFiles: true);
            CheckPackagePaths(staged, stage);
            if (old != null)
            {
                source = "网站备份";
                backup = BackupFolder(old.Id);
                Files.Save(Path.Join(backup, "service.json"), AppJson.Default.ServiceConfig, old);
                Directory.Move(root, Path.Join(backup, "site"));
                movedOld = true;
            }
            source = "切换网站目录";
            Directory.Move(stage, root);
            installed = true;
            if (run)
            {
                source = config.Managed ? config.Entry : "启用路由";
                StartPackage(config);
            }
            // Publish the new config last, so failed launches cannot persist it
            // or retire images still in use by the previous service.
            source = "services.json";
            Commit(WithService(config, old), uploads, old);
            return result;
        }
        catch (Exception error)
        {
            var cause = error as PackageException ?? new PackageException(source, error);
            try
            {
                if (installed)
                {
                    Stop(config);
                    Directory.Move(root, stage);
                }
                if (movedOld) Directory.Move(Path.Join(backup!, "site"), root);
                if (backup != null) CleanTemporaryDirectory(backup);
                if (wasLive) StartPackage(old!);
            }
            catch (Exception rollback)
            {
                throw new PackageException(cause.Origin, new IOException(
                    $"{cause.Message} 回退失败：{rollback.Message}，请检查 {backup ?? root}。", rollback));
            }
            throw cause;
        }
        finally { Refresh(); }
    }
}
