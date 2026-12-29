using System.IO.Compression;
using System.IO.Hashing;

namespace Wnginx;

internal sealed class PackageException(string origin, Exception cause) : Exception(cause.Message, cause)
{
    public string Origin { get; } = origin;
}

// Validate the entire namespace before writing anything, including entries that
// will be skipped by data protection. Only create ordinary files and directories.
internal sealed class SiteArchive
{
    public const int MaxBytes = 50 * 1024 * 1024;
    private const long MaxExpanded = 512L * 1024 * 1024;
    private readonly Dictionary<string, ZipArchiveEntry> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _directories = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, ZipArchiveEntry> Files => _files;
    public ZipArchiveEntry? ManifestEntry { get; }
    public bool HasDirectory(string path) => _directories.Contains(path);

    public SiteArchive(ZipArchive archive)
    {
        if (archive.Entries.Count is 0 or > 20000)
            throw new InvalidDataException("ZIP 不能为空，且最多包含 20000 个条目。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0;
        foreach (var entry in archive.Entries)
        {
            try
            {
                var directory = entry.FullName.EndsWith('/');
                var path = directory ? entry.FullName[..^1] : entry.FullName;
                PackageFiles.ValidatePath(path);
                var mode = (entry.ExternalAttributes >> 16) & 0xf000;
                var flags = (FileAttributes)(entry.ExternalAttributes & 0xffff);
                if (entry.IsEncrypted || (mode != 0 && mode != (directory ? 0x4000 : 0x8000)) ||
                    (flags & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Encrypted)) != 0 ||
                    (!directory && flags.HasFlag(FileAttributes.Directory)) || (directory && entry.Length != 0))
                    throw new InvalidDataException("不支持加密、链接、特殊文件或无效的目录条目。");
                if (entry.Length < 0 || entry.Length > MaxExpanded - expanded)
                    throw new InvalidDataException("ZIP 解压后不能超过 512 MiB。");
                expanded += entry.Length;
                if (!seen.Add(path)) throw new InvalidDataException("ZIP 中存在同名条目（不区分大小写）。");
                for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
                {
                    var parent = path[..i];
                    if (_files.ContainsKey(parent)) throw new InvalidDataException("文件和目录路径冲突。");
                    _directories.Add(parent);
                }
                if (directory) _directories.Add(path);
                else
                {
                    if (_directories.Contains(path)) throw new InvalidDataException("文件和目录路径冲突。");
                    _files.Add(path, entry);
                }
                if (_directories.Count > 50000) throw new InvalidDataException("ZIP 目录过多。");
            }
            catch (Exception e) { throw new PackageException(entry.FullName.Length == 0 ? "ZIP" : entry.FullName, e); }
        }
        // Keep metadata in the namespace, size and duplicate checks above, but
        // never extract it into a site or include it in deployment counts.
        if (_files.Remove(DeployManifest.FileName, out var manifest)) ManifestEntry = manifest;
    }

    public void ValidateType(bool isStatic)
    {
        if (_files.Count == 0) throw new InvalidDataException("ZIP 中没有文件。");
        if (isStatic && !_files.ContainsKey("index.html") && !_files.ContainsKey("index.htm"))
            throw new PackageException("ZIP 根目录", new InvalidDataException("静态网站的 ZIP 根目录必须包含 index.html 或 index.htm。"));
        if (!isStatic && _files.ContainsKey("data"))
            throw new PackageException("data", new InvalidDataException("动态网站的 data 必须是目录。"));
    }

    public static bool IsData(string path) => path.Equals("data", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("data/", StringComparison.OrdinalIgnoreCase);

    public int Extract(string stage, bool preserveData, CancellationToken ct)
    {
        foreach (var directory in _directories)
        {
            ct.ThrowIfCancellationRequested();
            if (preserveData && IsData(directory)) continue;
            try { PackageFiles.CreateDirectory(Path.Join(stage, directory)); }
            catch (Exception e) { throw new PackageException(directory, e); }
        }
        int skipped = 0;
        var buffer = new byte[64 * 1024];
        var crc = new Crc32();
        foreach (var (path, entry) in _files)
        {
            try
            {
                var skip = preserveData && IsData(path);
                if (skip) skipped++;
                using var input = entry.Open();
                using var output = skip ? null : new FileStream(Path.Join(stage, path), FileMode.CreateNew, FileAccess.Write);
                crc.Reset();
                long written = 0;
                int read;
                while ((read = input.Read(buffer)) != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    written += read;
                    if (written > entry.Length) throw new InvalidDataException("条目超出声明的长度。");
                    crc.Append(buffer.AsSpan(0, read));
                    output?.Write(buffer, 0, read);
                }
                if (written != entry.Length || crc.GetCurrentHashAsUInt32() != entry.Crc32)
                    throw new InvalidDataException("ZIP 条目长度或 CRC 校验失败。");
            }
            catch (Exception e) { throw new PackageException(path, e); }
        }
        return skipped;
    }
}
