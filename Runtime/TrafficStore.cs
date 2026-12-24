using System.Text.Json;

namespace Wnginx;

internal sealed class TrafficCounter
{
    public long Clicks { get; set; }
    public long Visits { get; set; }
    public Dictionary<int, long> Days { get; init; } = [];
}

internal sealed record TrafficFile(Dictionary<string, TrafficCounter> Services);
internal readonly record struct TrafficTotals(long Clicks, long Visits, long Heat);

// Per-service aggregate counts only. Calendar days use the Windows user's time zone.
internal sealed class TrafficStore : IDisposable
{
    private readonly string _file;
    private readonly Lock _gate = new();
    private readonly TrafficFile _traffic;
    private readonly Timer _timer;
    private bool _dirty;
    private static int Today => DateOnly.FromDateTime(DateTime.Now).DayNumber;

    public TrafficStore(string directory)
    {
        _file = Path.Join(directory, "traffic.json");
        try
        {
            _traffic = Files.Load(_file, AppJson.Default.TrafficFile, new TrafficFile([]));
            if (_traffic.Services == null || _traffic.Services.Values.Any(c => c?.Days == null))
                throw new InvalidDataException("统计数据格式错误。");
        }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        {
            // A damaged counter file must not prevent the web services from starting.
            var backup = _file + "." + Guid.NewGuid().ToString("N") + ".invalid";
            File.Copy(_file, backup);
            Console.Error.WriteLine($"访问统计文件损坏，已备份到 {backup}。");
            _traffic = new TrafficFile([]);
            _dirty = true;
        }
        _timer = new Timer(_ => Flush(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public TrafficTotals Read(string id)
    {
        lock (_gate)
        {
            if (!_traffic.Services.TryGetValue(id, out var counter)) return default;
            var day = Today;
            long heat = 0;
            for (int i = 0; i < 7; i++) heat += counter.Days.GetValueOrDefault(day - i);
            return new(counter.Clicks, counter.Visits, heat);
        }
    }

    private TrafficCounter Counter(string id)
    {
        _dirty = true;
        var counters = _traffic.Services;
        if (!counters.TryGetValue(id, out var counter)) counters[id] = counter = new();
        return counter;
    }

    public void Click(string id)
    {
        lock (_gate) Counter(id).Clicks++;
    }

    public void Visit(string id)
    {
        lock (_gate)
        {
            var counter = Counter(id);
            var today = Today;
            if (!counter.Days.ContainsKey(today))
            {
                foreach (var day in counter.Days.Keys.Where(d => d < today - 6 || d > today).ToArray())
                    counter.Days.Remove(day);
            }
            counter.Days[today] = counter.Days.GetValueOrDefault(today) + 1;
            counter.Visits++;
        }
    }

    public void Remove(string id)
    {
        lock (_gate) _dirty |= _traffic.Services.Remove(id);
    }

    private void Flush()
    {
        lock (_gate)
        {
            if (!_dirty) return;
            try
            {
                Files.Save(_file, AppJson.Default.TrafficFile, _traffic);
                _dirty = false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"访问统计暂时无法保存：{e.Message}");
            }
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        Flush();
    }
}
