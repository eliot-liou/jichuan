namespace Jichuan.Core.Common;

/// <summary>令牌桶限速器（字节/秒）。0 表示不限速。</summary>
public sealed class RateLimiter
{
    private readonly double _rate;
    private double _tokens;
    private long _last;

    public RateLimiter(long bytesPerSecond)
    {
        _rate = Math.Max(0, bytesPerSecond);
        _tokens = 0; // 初始空桶，避免瞬时突发绕过限速
        _last = Environment.TickCount64;
    }

    public bool Enabled => _rate > 0;

    public double Rate => _rate;

    public async ValueTask AcquireAsync(int bytes, CancellationToken ct = default)
    {
        if (_rate <= 0) return;
        while (true)
        {
            double waitMs;
            lock (this)
            {
                var now = Environment.TickCount64;
                var dt = (now - _last) / 1000.0;
                _last = now;
                _tokens = Math.Min(_rate, _tokens + dt * _rate);
                if (_tokens >= bytes)
                {
                    _tokens -= bytes;
                    return;
                }
                waitMs = (bytes - _tokens) / _rate * 1000.0;
            }
            ct.ThrowIfCancellationRequested();
            await Task.Delay((int)Math.Max(1, waitMs), ct);
        }
    }
}
