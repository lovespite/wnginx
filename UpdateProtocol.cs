using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Wnginx;

// Version 1 is shared by the installed helper and both versions of the web server.
// No command, executable path or installation root is supplied by a browser.
internal sealed record UpdatePlan(string Id, int Parent, string Current, string Version, string Data,
    string? News, bool Login, string[] Running, Dictionary<string, string> Files,
    string Operator, string ClientIp, DateTimeOffset AuthorizedAt);
internal sealed record UpdateResume(string Version, string[] Running, bool Rollback);
internal sealed record UpdateResult(string Id, string State, string Message, string Version,
    string? Operator, string? ClientIp, DateTimeOffset? Time);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UpdatePlan))]
[JsonSerializable(typeof(UpdateResume))]
[JsonSerializable(typeof(UpdateResult))]
internal partial class UpdateJson : JsonSerializerContext;

internal static class UpdateProtocol
{
    public static string Root => AppContext.BaseDirectory;
    public const string Helper = "Wnginx.Updater.exe";
    public const string Server = "Wnginx.exe";
    public const string Manifest = "wnginx.update.json";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static bool AllowedFile(string path)
    {
        if (path is Server or Manifest or "README.md" or "docs/developer-guide.html" or
            "examples/site.cjs" or "examples/wnginx.deploy.xml" or "schemas/v1/wnginx.deploy.xsd") return true;
        var parts = path.Split('/');
        if (parts.Any(p => p.Length is 0 or > 128 || p[0] == '.' || p[^1] == '.' ||
            p.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))) return false;
        return parts switch
        {
            ["Panel" or "Dashboard", var name] => Path.GetExtension(name) is ".html" or ".js" or ".css" or ".svg",
            ["Dashboard", "art", var name] => Path.GetExtension(name) == ".svg",
            ["Dashboard", "vendor", var name] => Path.GetExtension(name) is ".js" or ".LICENSE",
            ["notices", _, "LICENSE.txt" or "THIRD-PARTY-NOTICES.txt"] => true,
            _ => false
        };
    }

    // Only called with fixed, GUID or allowlisted relative paths. Refuse existing
    // junctions and symlinks even if only a parent of the destination exists.
    public static string PathUnder(string root, string relative)
    {
        var path = root;
        foreach (var part in relative.Split('/'))
        {
            path = Path.Join(path, part);
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException($"升级路径不能包含链接：{part}");
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        }
        return path;
    }

    public static string Job(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("无效的升级任务编号。");
        return PathUnder(Root, ".wnginx-update/" + id);
    }

    public static void RemoveDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { Console.Error.WriteLine($"清理升级文件失败：{e.Message}"); }
    }

    public static string History(string data) => PathUnder(data, "updates/last.json");

    public static void Record(UpdatePlan plan, string state, string message)
    {
        var path = History(plan.Data);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var result = new UpdateResult(plan.Id, state, message, plan.Version,
            plan.Operator, plan.ClientIp, plan.AuthorizedAt);
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(result, UpdateJson.Default.UpdateResult));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
        try
        {
            File.AppendAllText(PathUnder(plan.Data, "updates/history.log"),
                $"{DateTimeOffset.Now:O} {plan.Id} {plan.Current} -> {plan.Version} {state} " +
                $"operator={plan.Operator.ReplaceLineEndings(" ")} clientIp={plan.ClientIp} {message.ReplaceLineEndings(" ")}\n");
        }
        // Do not hand over to the helper if the operation cannot be audited.
        catch (Exception e) when (state != "pending") { Console.Error.WriteLine(e.Message); }
    }

    // A per-installation gate, independent of the per-data-directory running.lock.
    // Each running server locks a byte indexed by PID. Byte 0 gates new starts.
    public static FileStream Register(bool resuming)
    {
        var path = PathUnder(Root, ".wnginx-update.lock");
        var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite);
        try
        {
            file.Lock(1L + Environment.ProcessId, 1);
            if (!resuming)
            {
                file.Lock(0, 1);
                file.Unlock(0, 1);
            }
            return file;
        }
        catch
        {
            file.Dispose();
            throw new InvalidOperationException("当前安装目录正在升级，请稍后再启动。");
        }
    }

    public static FileStream BeginSwitch(int parent)
    {
        var file = new FileStream(PathUnder(Root, ".wnginx-update.lock"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        try
        {
            file.Lock(0, 1);
            // Exclude only the requesting server. No new instance can finish
            // registration until this handle closes, except our own successor.
            file.Lock(1, parent);
            file.Unlock(1, parent);
            file.Lock(parent + 2L, (long)uint.MaxValue - parent);
            file.Unlock(parent + 2L, (long)uint.MaxValue - parent);
            return file;
        }
        catch
        {
            file.Dispose();
            throw new InvalidOperationException("同一安装目录还有其他实例运行或正在升级，请先停止其他实例。");
        }
    }

    // The server and the installed helper use this same two-way handshake in
    // opposite directions. A lost connection before COMMIT cancels the hand-off.
    public static async Task<int> LaunchAsync<T>(string exe, string mode, T payload, JsonTypeInfo<T> type,
        params string[] args)
    {
        var nonce = Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream("Wnginx-update-" + nonce, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var info = new ProcessStartInfo(PathUnder(Root, exe))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.CurrentDirectory
        };
        info.ArgumentList.Add(mode);
        info.ArgumentList.Add(nonce);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var child = Process.Start(info) ?? throw new InvalidOperationException($"无法启动 {exe}。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            child.Exited += (_, _) => { try { timeout.Cancel(); } catch (ObjectDisposedException) { } };
            child.EnableRaisingEvents = true;
            if (child.HasExited) throw new InvalidOperationException($"{exe} 意外退出。");
            var ct = timeout.Token;
            await pipe.WaitForConnectionAsync(ct);
            using var output = new StreamWriter(pipe, Utf8, leaveOpen: true) { AutoFlush = true };
            using var input = new StreamReader(pipe, Utf8, leaveOpen: true);
            await output.WriteLineAsync(JsonSerializer.Serialize(payload, type).AsMemory(), ct);
            var line = await input.ReadLineAsync(ct);
            if (!int.TryParse(line, out int failed) || failed < 0)
                throw new InvalidOperationException(line ?? $"{exe} 未能完成启动检查。");
            await output.WriteLineAsync("COMMIT".AsMemory(), ct);
            return failed;
        }
        catch (Exception e)
        {
            // Stop only the child we just launched, never a PID supplied by a request.
            if (!child.HasExited)
            {
                try { child.Kill(); } catch (InvalidOperationException) { }
                if (!child.WaitForExit(10000)) throw new IOException($"{exe} 未能退出，文件可能仍被占用。");
            }
            throw new InvalidOperationException(e is OperationCanceledException
                ? $"{exe} 启动超时或提前退出。" : e.Message, e);
        }
    }

    public sealed class Connection(string nonce) : IDisposable
    {
        private readonly NamedPipeClientStream _pipe = new(".", "Wnginx-update-" + nonce,
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(35));

        public async Task<T> ReadAsync<T>(JsonTypeInfo<T> type)
        {
            if (!Guid.TryParseExact(nonce, "N", out _)) throw new ArgumentException("无效的升级连接。");
            await _pipe.ConnectAsync(_timeout.Token);
            using var reader = new StreamReader(_pipe, Utf8, leaveOpen: true);
            var message = await reader.ReadLineAsync(_timeout.Token);
            return JsonSerializer.Deserialize(message ?? "", type) ?? throw new InvalidDataException("升级信息缺失。");
        }

        public async Task ConfirmAsync(int failed = 0)
        {
            using var writer = new StreamWriter(_pipe, Utf8, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(_pipe, Utf8, leaveOpen: true);
            await writer.WriteLineAsync(failed.ToString().AsMemory(), _timeout.Token);
            if (await reader.ReadLineAsync(_timeout.Token) != "COMMIT")
                throw new InvalidOperationException("升级未得到确认。");
        }

        public void Reject(Exception error)
        {
            if (!_pipe.IsConnected) return;
            try { _pipe.Write(Utf8.GetBytes(error.Message.ReplaceLineEndings(" ") + "\n")); }
            catch (IOException) { }
        }

        public void Dispose()
        {
            _pipe.Dispose();
            _timeout.Dispose();
        }
    }
}
