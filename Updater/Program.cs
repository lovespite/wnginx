using System.Diagnostics;
using System.Security.Cryptography;
using Wnginx;
using static Wnginx.UpdateProtocol;

if (args is not ["--apply", var nonce])
{
    Console.Error.WriteLine("请在 Wnginx 管理面板中发起升级。");
    return 1;
}

try
{
    using var channel = new Connection(nonce);
    var plan = await channel.ReadAsync(UpdateJson.Default.UpdatePlan);
    using var parent = Process.GetProcessById(plan.Parent);
    var transaction = new Installation(plan);
    FileStream gate;
    try
    {
        if (!string.Equals(parent.MainModule?.FileName, Path.Join(Root, Server), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("升级请求与本机安装不匹配。");
        gate = BeginSwitch(parent.Id);
        transaction.Check();
        await channel.ConfirmAsync();
    }
    catch (Exception e)
    {
        channel.Reject(e);
        throw;
    }
    using (gate)
    {
        if (!parent.WaitForExit(60000))
        {
            Record(plan, "failed", "等待 Wnginx 退出超时，未替换任何文件。");
            return 1;
        }
        return await transaction.RunAsync();
    }
}
catch (Exception e)
{
    Console.Error.WriteLine($"升级未完成：{e.Message}");
    return 1;
}

internal sealed class Installation(UpdatePlan plan)
{
    private readonly string _job = Job(plan.Id);
    private readonly string _config = PathUnder(plan.Data, "updates/" + plan.Id);
    private readonly List<(string Target, string? Backup)> _changed = [];
    private readonly List<(string Target, string? Backup)> _configs = [];
    private string Stage => PathUnder(_job, "stage");
    private string Backup => PathUnder(_job, "backup");

    public void Check()
    {
        if (!Path.IsPathFullyQualified(plan.Data) || !plan.Files.ContainsKey(Server) ||
            !plan.Files.ContainsKey(Manifest) || !plan.Files.Keys.All(AllowedFile) ||
            Version.Parse(plan.Version) <= Version.Parse(plan.Current))
            throw new InvalidDataException("升级任务的文件或版本无效。");
        foreach (var (name, hash) in plan.Files)
        {
            PathUnder(Root, name);
            Verify(PathUnder(Stage, name), hash);
        }
    }

    private static void Verify(string path, string hash)
    {
        using var file = File.OpenRead(path);
        if (Convert.ToHexStringLower(SHA256.HashData(file)) != hash)
            throw new InvalidDataException($"预检后升级文件发生变化，请重新上传：{Path.GetFileName(path)}");
    }

    private void Install()
    {
        // Only the files in this transaction can be touched. An installation
        // may contain unrelated files or even be the operator's data directory.
        Directory.CreateDirectory(_config);
        foreach (var name in new[] { "settings.json", "services.json" })
        {
            var path = PathUnder(plan.Data, name);
            var saved = File.Exists(path) ? Path.Join(_config, name) : null;
            if (saved != null) File.Copy(path, saved);
            _configs.Add((path, saved));
        }
        // Finish the backup before changing the first installed file. Keep the
        // list of additions alongside it for manual recovery after power loss.
        var originals = new Dictionary<string, string?>();
        foreach (var name in plan.Files.Keys)
        {
            var target = PathUnder(Root, name);
            string? previous = null;
            if (File.Exists(target))
            {
                previous = PathUnder(Backup, name);
                Directory.CreateDirectory(Path.GetDirectoryName(previous)!);
                File.Copy(target, previous);
            }
            originals.Add(name, previous);
        }
        File.WriteAllLines(PathUnder(_job, "added.txt"), originals.Where(kv => kv.Value == null).Select(kv => kv.Key));
        foreach (var (name, hash) in plan.Files.OrderBy(item => item.Key == Server))
        {
            var source = PathUnder(Stage, name);
            var target = PathUnder(Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var previous = originals[name];
            if (previous != null) File.Replace(source, target, null);
            else File.Move(source, target);
            _changed.Add((target, previous));
            Verify(target, hash);
        }
    }

    private void Restore(bool restoreConfig)
    {
        // Attempt every file even when a particular path has become inaccessible.
        var errors = new List<Exception>();
        foreach (var (target, backup) in _changed.AsEnumerable().Reverse())
        {
            try
            {
                if (backup == null) File.Delete(target);
                else File.Move(backup, target, overwrite: true);
            }
            catch (Exception e) { errors.Add(e); }
        }
        if (restoreConfig)
        {
            foreach (var (target, backup) in _configs)
            {
                try
                {
                    if (backup == null) File.Delete(target);
                    else if (!File.Exists(target) || !SameContents(backup, target))
                        File.Move(backup, target, overwrite: true);
                }
                catch (Exception e) { errors.Add(e); }
            }
        }
        if (errors.Count != 0) throw new AggregateException("部分文件恢复失败，已保留备份。", errors);
    }

    private static bool SameContents(string backup, string target)
    {
        using var saved = File.OpenRead(backup);
        using var current = File.OpenRead(target);
        return saved.Length == current.Length && SHA256.HashData(saved).AsSpan().SequenceEqual(SHA256.HashData(current));
    }

    private async Task<string> RestartAsync(string version)
    {
        var args = new List<string> { "--data", plan.Data };
        if (plan.News != null) args.AddRange(["--news-dir", plan.News]);
        if (plan.Login) args.Add("--login");
        var failed = await LaunchAsync(Server, "--resume-update", new UpdateResume(version, plan.Running, version == plan.Current),
            UpdateJson.Default.UpdateResume, [.. args]);
        return failed == 0 ? "" : $" 有 {failed} 项服务未能恢复，请查看服务日志。";
    }

    public async Task<int> RunAsync()
    {
        string warning;
        bool launched = false;
        try
        {
            Install();
            launched = true;
            warning = await RestartAsync(plan.Version);
        }
        catch (Exception error)
        {
            try
            {
                Restore(launched);
                warning = await RestartAsync(plan.Current);
            }
            catch (Exception rollback)
            {
                Record(plan, "failed", $"升级失败：{error.Message} 自动恢复失败：{rollback.Message} 请检查安装目录和备份。");
                return 1;
            }
            Record(plan, "rolledBack", $"升级失败，已恢复 v{plan.Current}。{error.Message}{warning}");
            RemoveDirectory(_job);
            RemoveDirectory(_config);
            return 1;
        }

        // Once the successor is ready, housekeeping failures must never trigger a rollback.
        Record(plan, "succeeded", $"已从 v{plan.Current} 升级到 v{plan.Version}。{warning}");
        RemoveDirectory(Stage);
        var marker = PathUnder(plan.Data, "updates/backup.txt");
        var previous = File.Exists(marker) ? File.ReadAllText(marker) : null;
        File.WriteAllText(marker, plan.Id);
        if (previous != plan.Id && Guid.TryParseExact(previous, "N", out _))
        {
            RemoveDirectory(Job(previous));
            RemoveDirectory(PathUnder(plan.Data, "updates/" + previous));
        }
        return 0;
    }
}
