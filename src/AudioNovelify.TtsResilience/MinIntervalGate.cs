using System.Diagnostics;

namespace AudioNovelify.TtsResilience;

/// <summary>
/// Token bucket of capacity one: guarantees a minimum wall-clock interval
/// between successive passes, so a batch render cannot fire cloud TTS
/// requests back-to-back and earn itself a 429 storm. Zero or negative
/// interval disables the gate entirely.
/// </summary>
/// <remarks>
/// A single shared gate should be used per provider endpoint; each
/// <see cref="ResilientTtsSender"/> owns one by default and exposes it so
/// wiring code can share gates across senders pointed at the same endpoint.
/// </remarks>
public sealed class MinIntervalGate
{
    private readonly TimeSpan _interval;
    private readonly Func<TimeSpan, CancellationToken, Task>? _delayOverride;
    private readonly object _sync = new();
    private readonly Stopwatch _watch = new();
    private bool _armed;
    private long _lastReleaseTicks;

    public MinIntervalGate(TimeSpan interval, Func<TimeSpan, CancellationToken, Task>? delayOverride = null)
    {
        _interval = interval;
        _delayOverride = delayOverride;
    }

    /// <summary>Whether the gate actually throttles (false when interval &lt;= 0).</summary>
    public bool Enabled => _interval > TimeSpan.Zero;

    /// <summary>
    /// Test seam: fake clock the gate advances instead of wall time, so
    /// spacing assertions are exact and instant. Only set in tests; production
    /// leaves it null and the gate reads the real stopwatch.
    /// </summary>
    internal Func<TimeSpan>? TestClock { get; set; }

    /// <summary>
    /// Blocks until at least <see cref="_interval"/> has elapsed since the
    /// previous pass, then lets the caller through. The first pass is free;
    /// each later pass waits out the remainder of its slot.
    /// </summary>
    public async Task WaitAsync(CancellationToken ct = default)
    {
        if (!Enabled)
            return;

        TimeSpan remaining;
        lock (_sync)
        {
            // Production: real stopwatch. Test mode (a clock override is set):
            // virtual elapsed time so spacing math is exact and instant.
            TimeSpan elapsed;
            if (TestClock is not null)
            {
                elapsed = TestClock();
            }
            else
            {
                _watch.Start();
                elapsed = _watch.Elapsed;
            }

            if (_armed)
            {
                var sinceLast = elapsed - TimeSpan.FromTicks(Interlocked.Read(ref _lastReleaseTicks));
                remaining = sinceLast < _interval ? _interval - sinceLast : TimeSpan.Zero;
            }
            else
            {
                _armed = true;
                remaining = TimeSpan.Zero;
            }

            Interlocked.Exchange(ref _lastReleaseTicks, (elapsed + remaining).Ticks);
        }

        if (remaining > TimeSpan.Zero)
        {
            if (_delayOverride is not null)
                await _delayOverride(remaining, ct);
            else
                await Task.Delay(remaining, ct);
        }
    }
}