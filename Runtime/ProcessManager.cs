using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Wnginx;

internal sealed record ProcessState(string State, int? Pid, int? ExitCode);

internal sealed class ProcessManager(string dataDirectory, string listenAddress) : IDisposable
{
    private sealed record Child(int Pid, SafeFileHandle Job, Task<int?> Exit);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Child> _children = new();
    private readonly ServiceLogs _logs = new(dataDirectory);
    private bool _disposed;

    public void Log(string id, string message) => _logs.Write(id, message);
    public string[] ReadLog(string id, int lines) => _logs.Tail(id, lines);

    public ProcessState Status(string id)
    {
        lock (_gate)
        {
            if (!_children.TryGetValue(id, out var child))
                return new("stopped", null, null);
            return child.Exit.IsCompleted
                ? new("exited", null, child.Exit.GetAwaiter().GetResult())
                : new("running", child.Pid, null);
        }
    }

    public void Start(ServiceConfig service)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (service.Kind is "static" or "proxy") return;
            string id = service.Id;
            if (_children.TryGetValue(id, out var child) && !child.Exit.IsCompleted)
                return;

            Log(id, $"正在启动 {service.Kind} 服务，端口 {service.Port}。");
            try
            {
                _children[id] = Launch(id, CreateStartInfo(service));
            }
            catch (Exception error)
            {
                Log(id, $"启动失败：{error.Message}");
                throw new InvalidOperationException($"服务启动失败：{error.Message}", error);
            }
        }
    }

    public void Stop(string id)
    {
        lock (_gate)
        {
            if (!_children.TryGetValue(id, out var child)) return;
            if (!child.Exit.IsCompleted)
            {
                Log(id, $"正在停止服务，PID {child.Pid}。");
                child.Job.Dispose();
                if (!child.Exit.Wait(TimeSpan.FromSeconds(5)))
                    throw new InvalidOperationException("服务尚未结束，请稍后重试。");
            }
            _children.Remove(id);
        }
    }

    public void Restart(ServiceConfig service)
    {
        lock (_gate)
        {
            Stop(service.Id);
            Start(service);
        }
    }

    private Child Launch(string id, ProcessStartInfo info)
    {
        var job = WindowsJob.Create();
        Process? process = null;
        try
        {
            process = Process.Start(info) ?? throw new InvalidOperationException("无法创建进程。");
            WindowsJob.Attach(job, process);
            int pid = process.Id;
            Log(id, $"已创建进程，PID {pid}。");
            return new Child(pid, job, ObserveAsync(id, process, job));
        }
        catch
        {
            job.Dispose();
            if (process != null)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { } // Exited during cleanup.
                catch (Win32Exception error) { Log(id, $"清理进程失败：{error.Message}"); }
                finally { process.Dispose(); }
            }
            throw;
        }
    }

    // The observer owns the process and never takes _gate. Stop can wait for
    // the final output without racing disposal or blocking a log callback.
    private async Task<int?> ObserveAsync(string id, Process process, SafeFileHandle job)
    {
        using (process)
        using (job)
        {
            try
            {
                var stdout = Task.Run(() => _logs.PumpAsync(id, process.StandardOutput, "stdout"));
                var stderr = Task.Run(() => _logs.PumpAsync(id, process.StandardError, "stderr"));
                await process.WaitForExitAsync().ConfigureAwait(false);
                job.Dispose(); // Descendants may still hold the write ends of the pipes.
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
                Log(id, $"进程已退出，退出码 {process.ExitCode}。");
                return process.ExitCode;
            }
            catch (Exception error)
            {
                Log(id, $"监控进程失败：{error.Message}");
                return null;
            }
        }
    }

    private ProcessStartInfo CreateStartInfo(ServiceConfig service)
    {
        if (!Path.IsPathFullyQualified(service.Entry) || !File.Exists(service.Entry))
            throw new FileNotFoundException($"找不到入口文件，请使用绝对路径：{service.Entry}");
        var directory = string.IsNullOrWhiteSpace(service.WorkingDirectory)
            ? Path.GetDirectoryName(service.Entry)! : service.WorkingDirectory;
        if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
            throw new DirectoryNotFoundException($"找不到工作目录，请使用绝对路径：{directory}");

        var info = new ProcessStartInfo
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        // In particular, don't forward the control panel's credentials.
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("WNGINX_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment["HOST"] = service.Redirect ? listenAddress : "127.0.0.1";
        info.Environment["PORT"] = service.Port.ToString(CultureInfo.InvariantCulture);
        info.Environment["WNGINX_PREFIX"] = service.Redirect ? "/" : service.Prefix;
        if (service.Packaged)
            info.Environment["WNGINX_DATA_DIR"] = Path.Join(dataDirectory, "servers", service.Id, "data");
        if (service.Kind == "python")
        {
            info.Environment["PYTHONUNBUFFERED"] = "1";
            info.Environment["PYTHONIOENCODING"] = "utf-8";
        }
        foreach (var (name, value) in service.Environment)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Contains('=') || name.Contains('\0') || value.Contains('\0'))
                throw new ArgumentException("环境变量的名称或值无效。");
            info.Environment[name] = value;
        }

        if (service.Kind == "exe")
        {
            if (!Path.GetExtension(service.Entry).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("本机程序必须为 .exe 文件。");
            info.FileName = service.Entry;
        }
        else
        {
            if (service.Kind is not ("node" or "bun" or "python"))
                throw new ArgumentException("不支持的服务类型。");
            info.Environment.TryGetValue("PATH", out var path);
            info.FileName = ResolveRuntime(service.Kind + ".exe", path);
            info.ArgumentList.Add(service.Entry);
        }
        foreach (var arg in service.Arguments)
        {
            if (arg.Contains('\0')) throw new ArgumentException("命令行参数无效。");
            info.ArgumentList.Add(arg);
        }
        return info;
    }

    private static string ResolveRuntime(string executable, string? path)
    {
        // Avoid searching an arbitrary current directory before PATH.
        foreach (var item in (path ?? "").Split(Path.PathSeparator, StringSplitOptions.TrimEntries))
        {
            var folder = item.Trim('"');
            if (!Path.IsPathFullyQualified(folder)) continue;
            var candidate = Path.Combine(folder, executable);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"在 PATH 中找不到 {executable}，请安装运行时或配置服务的 PATH。");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var child in _children.Values) child.Job.Dispose();
            Task.WaitAll(_children.Values.Select(child => (Task)child.Exit).ToArray(), TimeSpan.FromSeconds(5));
            _children.Clear();
        }
    }
}
