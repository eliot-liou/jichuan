namespace Jichuan.Core.Common;

/// <summary>滑动窗口测速器（3 秒窗口），线程安全。</summary>
public sealed class SpeedMeter
{
    private const int WindowMs = 3000;
    private readonly object _lock = new();
    private readonly List<(long Ts, long Total)> _marks = new();
    private long _total;
    private long _startTs = Environment.TickCount64;

    public void Add(long bytes)
    {
        lock (_lock)
        {
            _total += bytes;
            _marks.Add((Environment.TickCount64, _total));
            // 清理 10 秒前的样本
            var now = Environment.TickCount64;
            int drop = 0;
            while (drop < _marks.Count && now - _marks[drop].Ts > 10000) drop++;
            if (drop > 0) _marks.RemoveRange(0, drop);
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _total = 0;
            _marks.Clear();
            _startTs = Environment.TickCount64;
        }
    }

    public long Total
    {
        get { lock (_lock) return _total; }
    }

    public double Bps
    {
        get
        {
            lock (_lock)
            {
                if (_marks.Count == 0) return 0;
                var now = Environment.TickCount64;
                long baseBytes = 0;
                long baseTs = _startTs;
                for (int i = _marks.Count - 1; i >= 0; i--)
                {
                    if (now - _marks[i].Ts >= WindowMs)
                    {
                        baseBytes = _marks[i].Total;
                        baseTs = _marks[i].Ts;
                        break;
                    }
                }
                double dt = Math.Max(0.25, (now - baseTs) / 1000.0);
                return (_total - baseBytes) / dt;
            }
        }
    }
}
