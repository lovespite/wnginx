using System.Text;

namespace Wnginx;

internal sealed class ServiceLogs(string dataDirectory)
{
    private const int FileLimit = 1024 * 1024;
    private const int LineLimit = 4096;
    private readonly string _directory = Directory.CreateDirectory(Path.Combine(dataDirectory, "logs")).FullName;
    private readonly Lock _gate = new();
    private bool _reportedError;

    private string FileFor(string id)
    {
        if (id.Length is 0 or > 128 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException("服务 ID 无效。");
        return Path.Combine(_directory, $"service-{id}.log");
    }

    public string[] Tail(string id, int lines)
    {
        var path = FileFor(id);
        lock (_gate)
        {
            return new[] { path + ".1", path }.Where(File.Exists)
                .SelectMany(file => File.ReadLines(file, Encoding.UTF8))
                .TakeLast(Math.Clamp(lines, 0, 2000)).ToArray();
        }
    }

    public void Write(string id, string message)
    {
        if (message.Length > LineLimit)
            message = message[..LineLimit] + "…";
        Append(FileFor(id), Format("system", message.ReplaceLineEndings(" ")));
    }

    private static string Format(string source, string text) =>
        $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{source}] {text}{Environment.NewLine}";

    public async Task PumpAsync(string id, StreamReader reader, string source)
    {
        // Bound even a single unterminated line. Batch many short lines into
        // one append to avoid opening a file once per console message.
        var path = FileFor(id);
        var buffer = new char[LineLimit];
        var line = new StringBuilder();
        var batch = new StringBuilder();
        try
        {
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
            {
                for (int i = 0; i < count; i++)
                {
                    char c = buffer[i];
                    if (c is not '\r' and not '\n')
                    {
                        line.Append(c);
                        if (line.Length < LineLimit) continue;
                    }
                    if (line.Length == 0) continue;
                    batch.Append(Format(source, line.ToString()));
                    line.Clear();
                }
                if (batch.Length == 0) continue;
                Append(path, batch.ToString());
                batch.Clear();
            }
            if (line.Length > 0) Append(path, Format(source, line.ToString()));
        }
        catch (IOException error)
        {
            Write(id, $"读取 {source} 失败：{error.Message}");
        }
    }

    private void Append(string path, string text)
    {
        lock (_gate)
        {
            try
            {
                var file = new FileInfo(path);
                if (file.Exists && file.Length + Encoding.UTF8.GetByteCount(text) > FileLimit)
                    File.Move(path, path + ".1", overwrite: true);
                File.AppendAllText(path, text);
                _reportedError = false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A full disk must not block the child on a full stdout pipe.
                if (!_reportedError) Console.Error.WriteLine($"写入日志失败：{error.Message}");
                _reportedError = true;
            }
        }
    }
}
