namespace AudioNovelify.Uno.Services;

/// <summary>Playback transport states exposed by <see cref="PlayerService"/>.</summary>
public enum PlayerState
{
    Idle,
    Playing,
    Paused,
    Stopped,
}

/// <summary>One chapter/scene entry shown in the player's scene list.</summary>
public sealed record PlayerScene(int RowId, string Label, int StartMs, int DurationMs);

/// <summary>Playback speeds the UI offers (v1 fixed set).</summary>
public static class PlayerSpeeds
{
    public static readonly IReadOnlyList<double> Options = [0.75, 1.0, 1.25, 1.5];
}

/// <summary>
/// Audio playback backend seam. The NAudio-backed implementation
/// (<see cref="NAudioPlayerBackend"/>) owns the device; tests and the
/// no-audio-device path use <see cref="PlayerService.FakePlayerBackend"/>.
/// All calls are expected to be quick and non-blocking; the device pumping
/// happens inside the backend's own threads.
/// </summary>
public interface IPlayerBackend : IDisposable
{
    /// <summary>Raised when the backend finishes the current track on its own (natural end).</summary>
    event Action? PlaybackEnded;

    /// <summary>Opens the file and reports its duration. Throws when undecodable.</summary>
    void Open(string wavPath);

    /// <summary>Total wall-clock duration of the opened file in ms (0 when nothing is open).</summary>
    long DurationMs { get; }

    /// <summary>Current wall-clock position in ms of the opened file.</summary>
    long PositionMs { get; }

    /// <summary>Starts playback from the current position.</summary>
    void Play();

    /// <summary>Pauses playback (position retained).</summary>
    void Pause();

    /// <summary>Stops playback and rewinds to 0.</summary>
    void Stop();

    /// <summary>Seeks to a wall-clock position in ms (clamped to [0, DurationMs]).</summary>
    void Seek(long positionMs);

    /// <summary>Sets output volume, 0..1.</summary>
    void SetVolume(double volume);

    /// <summary>Sets playback speed; backends that cannot vary rate throw NotSupportedException.</summary>
    void SetSpeed(double speed);
}

/// <summary>
/// WAV playback state machine for the Player page: single open file at a time,
/// play/pause/stop/seek, volume, speed, position polling, and a sleep timer
/// (by minutes or at the next scene boundary). Owns its backend and disposes it
/// with the service, so dropping the page tears the device down cleanly.
/// Thread-safe: transport calls may come from the UI thread while the backend
/// raises PlaybackEnded on its own callback thread.
/// </summary>
public sealed class PlayerService : IDisposable
{
    private const int PositionPollMs = 250;

    private readonly IPlayerBackend _backend;
    private readonly Timer _positionTimer;
    private readonly object _gate = new();

    // Sleep timer: wall-clock deadline plus the scene boundary it stops at, if any.
    private DateTimeOffset? _sleepUntilUtc;
    private long? _sleepBoundaryMs;
    private bool _sleepFired;

    private string? _currentPath;
    private PlayerState _state = PlayerState.Idle;
    private long _durationMs;
    private double _volume = 1.0;
    private double _speed = 1.0;

    public PlayerService(IPlayerBackend? backend = null)
    {
        _backend = backend ?? new NAudioPlayerBackend();
        _backend.PlaybackEnded += OnBackendPlaybackEnded;
        _positionTimer = new Timer(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Raised on every state transition.</summary>
    public event Action<PlayerState>? StateChanged;

    /// <summary>Raised on each position tick while playing (throttled to ~250 ms).</summary>
    public event Action<long, long>? PositionChanged;

    /// <summary>Raised when the sleep timer stops playback.</summary>
    public event Action<string>? SleepTimerElapsed;

    public PlayerState State { get { lock (_gate) return _state; } }
    public string? CurrentPath { get { lock (_gate) return _currentPath; } }
    public long DurationMs { get { lock (_gate) return _durationMs; } }
    public double Volume { get { lock (_gate) return _volume; } }
    public double Speed { get { lock (_gate) return _speed; } }

    /// <summary>Current wall-clock position in ms; 0 when nothing is open or the backend faults.</summary>
    public long PositionMs
    {
        get
        {
            lock (_gate)
                return SafePositionLocked();
        }
    }

    /// <summary>Opens a wav file (stops any current playback first). Throws on undecodable input.</summary>
    public void Open(string wavPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wavPath);
        lock (_gate)
        {
            DisposePlaybackLocked();
            _backend.Open(wavPath);
            _currentPath = wavPath;
            _durationMs = Math.Max(0, _backend.DurationMs);
            _state = PlayerState.Stopped;
            RaiseStateChangedLocked();
        }
        _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
        PositionChanged?.Invoke(0, _durationMs);
    }

    public void Play()
    {
        lock (_gate)
        {
            if (_currentPath is null)
                throw new InvalidOperationException("No file is open.");
            _backend.Play();
            _state = PlayerState.Playing;
            RaiseStateChangedLocked();
        }
        _positionTimer.Change(PositionPollMs, PositionPollMs);
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_state != PlayerState.Playing)
                return;
            _backend.Pause();
            _state = PlayerState.Paused;
            RaiseStateChangedLocked();
        }
        _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_currentPath is null)
                return;
            _backend.Stop();
            _state = PlayerState.Stopped;
            RaiseStateChangedLocked();
        }
        _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
        PositionChanged?.Invoke(0, _durationMs);
    }

    public void Seek(long positionMs)
    {
        lock (_gate)
        {
            if (_currentPath is null)
                throw new InvalidOperationException("No file is open.");
            var clamped = Math.Clamp(positionMs, 0, _durationMs);
            _backend.Seek(clamped);
            RaisePositionLocked(clamped);
        }
    }

    public void SetVolume(double volume)
    {
        var clamped = Math.Clamp(volume, 0.0, 1.0);
        lock (_gate)
            _volume = clamped;
        _backend.SetVolume(clamped);
    }

    public void SetSpeed(double speed)
    {
        if (speed <= 0)
            throw new ArgumentOutOfRangeException(nameof(speed), "Speed must be positive.");
        lock (_gate)
            _speed = speed;
        _backend.SetSpeed(speed);
    }

    /// <summary>Stops playback after <paramref name="minutes"/> of wall-clock time (0 cancels).</summary>
    public void SetSleepTimer(double minutes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minutes);
        lock (_gate)
        {
            _sleepUntilUtc = minutes <= 0 ? null : DateTimeOffset.UtcNow.AddMinutes(minutes);
            _sleepBoundaryMs = null;
            _sleepFired = false;
        }
    }

    /// <summary>
    /// Stops playback at the next scene boundary strictly ahead of the current
    /// position (the "sleep at next chapter" option). When no boundary is ahead,
    /// playback simply runs to the end of the track.
    /// </summary>
    public void SleepAtNextSceneBoundary(IReadOnlyList<PlayerScene> scenes)
    {
        ArgumentNullException.ThrowIfNull(scenes);
        long position;
        lock (_gate)
        {
            position = SafePositionLocked();
            _sleepUntilUtc = null;
            _sleepBoundaryMs = null;
            _sleepFired = false;
        }

        var next = scenes
            .Where(s => s.StartMs > position)
            .Select(s => (long)s.StartMs)
            .DefaultIfEmpty()
            .First();
        if (next is { } boundary && boundary > 0)
        {
            lock (_gate)
                _sleepBoundaryMs = boundary;
        }
        // No boundary ahead: the track-end PlaybackEnded path ends playback.
    }

    public void CancelSleepTimer()
    {
        lock (_gate)
        {
            _sleepUntilUtc = null;
            _sleepBoundaryMs = null;
            _sleepFired = false;
        }
    }

    /// <summary>Stops playback and releases the backend. Safe to call multiple times.</summary>
    public void Dispose()
    {
        DisposePlaybackLocked();
        _positionTimer.Dispose();
        _backend.PlaybackEnded -= OnBackendPlaybackEnded;
        _backend.Dispose();
    }

    private long SafePositionLocked()
    {
        try
        {
            return Math.Max(0, _backend.PositionMs);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"Player position read failed: {ex.Message}");
            return 0;
        }
    }

    private void OnBackendPlaybackEnded()
    {
        bool fireSleep;
        lock (_gate)
        {
            // The backend ended the track on its own. A boundary sleep stops here
            // too (the boundary is always at or before the end): same code path.
            fireSleep = _state == PlayerState.Playing &&
                        (_sleepUntilUtc is not null || _sleepBoundaryMs is not null) &&
                        !_sleepFired;
            if (_state == PlayerState.Playing)
            {
                _state = PlayerState.Stopped;
                RaiseStateChangedLocked();
            }
            if (fireSleep)
                _sleepFired = true;
        }
        _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
        if (_currentPath is not null)
            PositionChanged?.Invoke(0, _durationMs);
        if (fireSleep)
            SleepTimerElapsed?.Invoke("Sleep timer: playback stopped.");
    }

    private void Tick()
    {
        bool shouldFireSleep = false;
        lock (_gate)
        {
            if (_state != PlayerState.Playing || _currentPath is null)
            {
                _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
                return;
            }

            var position = SafePositionLocked();

            if (_sleepUntilUtc is { } until && DateTimeOffset.UtcNow >= until && !_sleepFired)
            {
                _sleepFired = true;
                shouldFireSleep = true;
                _backend.Stop();
                _state = PlayerState.Stopped;
                RaiseStateChangedLocked();
            }
            else if (_sleepBoundaryMs is { } boundary && position >= boundary && !_sleepFired)
            {
                _sleepFired = true;
                shouldFireSleep = true;
                _backend.Stop();
                _state = PlayerState.Stopped;
                RaiseStateChangedLocked();
            }

            if (_state == PlayerState.Playing)
                RaisePositionLocked(position);
        }

        if (shouldFireSleep)
        {
            _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
            SleepTimerElapsed?.Invoke("Sleep timer: playback stopped.");
        }
    }

    private void RaisePositionLocked(long position) =>
        PositionChanged?.Invoke(position, _durationMs);

    private void RaiseStateChangedLocked() =>
        StateChanged?.Invoke(_state);

    private void DisposePlaybackLocked()
    {
        if (_currentPath is null)
        {
            // Nothing open: no device call needed, state is already Idle.
            _sleepUntilUtc = null;
            _sleepBoundaryMs = null;
            _sleepFired = false;
            return;
        }
        try
        {
            _backend.Stop();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"Player stop-on-dispose failed: {ex.Message}");
        }
        _currentPath = null;
        _durationMs = 0;
        _sleepUntilUtc = null;
        _sleepBoundaryMs = null;
        _sleepFired = false;
        if (_state != PlayerState.Idle)
        {
            _state = PlayerState.Idle;
            RaiseStateChangedLocked();
        }
    }

    /// <summary>
    /// In-memory fake backend for tests and audio-less environments: tracks state
    /// transitions without touching a device. Position only advances when
    /// <see cref="Advance"/> is called, so tests stay deterministic.
    /// </summary>
    public sealed class FakePlayerBackend : IPlayerBackend
    {
        public event Action? PlaybackEnded;

        public string? OpenedPath { get; private set; }
        public long DurationMs { get; private set; }
        public long PositionMs { get; private set; }
        public double Volume { get; private set; } = 1.0;
        public double Speed { get; private set; } = 1.0;

        /// <summary>When false, SetSpeed throws like a device with no rate support.</summary>
        public bool SupportsSpeed { get; set; } = true;

        public List<string> Calls { get; } = [];

        public void Open(string wavPath)
        {
            Calls.Add("open");
            OpenedPath = wavPath;
            DurationMs = 60_000;
            PositionMs = 0;
        }

        public void Play() => Calls.Add("play");
        public void Pause() => Calls.Add("pause");

        public void Stop()
        {
            Calls.Add("stop");
            PositionMs = 0;
        }

        public void Seek(long positionMs)
        {
            Calls.Add("seek");
            PositionMs = positionMs;
        }

        public void SetVolume(double volume)
        {
            Calls.Add("volume");
            Volume = volume;
        }

        public void SetSpeed(double speed)
        {
            Calls.Add("speed");
            if (!SupportsSpeed)
                throw new NotSupportedException("Fake backend does not support speed.");
            Speed = speed;
        }

        /// <summary>Moves the position as if audio played; fires PlaybackEnded at the end.</summary>
        public void Advance(long deltaMs)
        {
            PositionMs = Math.Min(DurationMs, PositionMs + deltaMs);
            if (PositionMs >= DurationMs)
                PlaybackEnded?.Invoke();
        }

        public void Dispose() => Calls.Add("dispose");
    }
}

/// <summary>
/// NAudio-backed playback backend (NAudio 3.x, WASAPI shared mode).
/// Chain (rebuilt per file): WaveFileReader -> ToSampleProvider -> SpeedSampleProvider ->
/// VolumeSampleProvider -> SampleToWaveProvider16 -> WasapiOut.
/// Speed is a time-scale resample (the chain consumes source frames at
/// speed x, so 1.25x drains the file 25% faster with pitch following the
/// rate, the audiobook-listener convention). Position/seek math stays in
/// source-file frames so wall-clock position is speed-correct. Constructing
/// the device can throw on machines without an audio endpoint; callers guard it.
/// </summary>
public sealed class NAudioPlayerBackend : IPlayerBackend
{
    private const int LatencyMs = 200;

    private readonly SpeedSampleProvider _speed = new();
    private NAudio.Wave.SampleProviders.VolumeSampleProvider? _volume;
    private float _level = 1f;
    private NAudio.Wave.WaveFileReader? _reader;
    private NAudio.Wave.WasapiOut? _out;

    public event Action? PlaybackEnded;

    public long DurationMs => WallClockMs(_reader?.SampleCount ?? 0);

    /// <summary>Wall-clock position of the next source sample to be played (ms).</summary>
    public long PositionMs => _reader is null ? 0 : WallClockMs(_reader.Position / _reader.BlockAlign);

    public void Open(string wavPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wavPath);
        CloseCore();

        _speed.Source = null;
        var reader = new NAudio.Wave.WaveFileReader(wavPath);
        _speed.Source = NAudio.Wave.WaveExtensionMethods.ToSampleProvider(reader);
        _reader = reader;

        // Built per file: the converter fixes sample rate and channels at construction.
        _volume = new NAudio.Wave.SampleProviders.VolumeSampleProvider(_speed) { Volume = _level };

        _out = new NAudio.Wave.WasapiOut(
            NAudio.CoreAudioApi.AudioClientShareMode.Shared, useEventSync: true, latency: LatencyMs);
        _out.Init(new NAudio.Wave.SampleProviders.SampleToWaveProvider16(_volume));
        _out.PlaybackStopped += OnBackendPlaybackStopped;
    }

    public void Play() => EnsureOut().Play();

    public void Pause() => EnsureOut().Pause();

    public void Stop()
    {
        _out?.Stop();
        _reader?.Position = 0;
    }

    public void Seek(long positionMs)
    {
        if (_reader is null)
            throw new InvalidOperationException("No file is open.");
        // Wall-clock ms -> source frames: position x speed, clamped to the file.
        var wall = Math.Clamp(positionMs, 0, WallClockMs(_reader.SampleCount));
        var frames = (long)(wall * _speed.Rate) * _reader.WaveFormat.SampleRate / 1000;
        _reader.Position = Math.Min(frames * _reader.BlockAlign, _reader.Length);
    }

    public void SetVolume(double volume)
    {
        _level = (float)Math.Clamp(volume, 0.0, 1.0);
        _volume?.Volume = _level;
    }

    public void SetSpeed(double speed)
    {
        if (speed <= 0)
            throw new ArgumentOutOfRangeException(nameof(speed), "Speed must be positive.");
        // Rate change applies from the next read; no device rebuild needed.
        _speed.Rate = speed;
    }

    public void Dispose() => CloseCore();

    private NAudio.Wave.WasapiOut EnsureOut()
    {
        if (_out is null || _reader is null)
            throw new InvalidOperationException("No file is open.");
        return _out;
    }

    /// <summary>Maps a source-file position (frames) to wall-clock playback ms.</summary>
    private long WallClockMs(long sourceFrames)
    {
        if (_reader is null || _reader.WaveFormat.SampleRate <= 0)
            return 0;
        var sourceMs = sourceFrames * 1000L / _reader.WaveFormat.SampleRate;
        return (long)(sourceMs / Math.Max(0.01, _speed.Rate));
    }

    private void OnBackendPlaybackStopped(object? sender, NAudio.Wave.StoppedEventArgs e)
    {
        // NAudio raises this for explicit Stop() teardown too; the service only
        // treats it as a natural end while it is Playing, and a spurious event
        // there is harmless (state is already terminal).
        PlaybackEnded?.Invoke();
    }

    private void CloseCore()
    {
        if (_out is not null)
        {
            _out.PlaybackStopped -= OnBackendPlaybackStopped;
            _out.Dispose();
            _out = null;
        }
        _speed.Source = null;
        _reader?.Dispose();
        _reader = null;
    }

    /// <summary>
    /// Sample provider that consumes its source at <see cref="Rate"/> x: each
    /// output frame is read at cursor k*rate with linear interpolation across
    /// channels (a time-scale resample; pitch follows the rate change, the
    /// standard audiobook speed behavior). Source-attached construction with a
    /// mutable rate so the chain can be built once and Open() swaps readers.
    /// </summary>
    private sealed class SpeedSampleProvider : NAudio.Wave.ISampleProvider
    {
        private readonly List<float[]> _pending = [];
        private double _carry;

        public NAudio.Wave.ISampleProvider? Source { get; set; }

        /// <summary>Time-scale factor: 1.0 normal, 1.25 plays 25% faster.</summary>
        public double Rate { get; set; } = 1.0;

        public NAudio.Wave.WaveFormat WaveFormat => Source?.WaveFormat ?? new NAudio.Wave.WaveFormat(44_100, 16, 2);

        public int Read(System.Span<float> buffer)
        {
            var source = Source;
            if (source is null || buffer.Length <= 0)
                return 0;

            var channels = Math.Max(1, source.WaveFormat.Channels);
            var framesRequested = buffer.Length / channels;
            var framesProduced = 0;

            while (framesProduced < framesRequested)
            {
                if (_pending.Count == 0 && !PullSourceFrames(source, channels))
                    break; // source exhausted

                var frame = ReadFrameInterpolated(_carry);
                for (var c = 0; c < channels && framesProduced < framesRequested; c++)
                    buffer[framesProduced * channels + c] = frame[c];
                framesProduced++;
                _carry += Rate;
                if (_carry >= 1.0)
                {
                    _carry -= 1.0;
                    DiscardPendingFrame();
                }
            }

            return framesProduced * channels;
        }

        private bool PullSourceFrames(NAudio.Wave.ISampleProvider source, int channels)
        {
            var needed = (int)Math.Ceiling(Math.Max(1.0, Rate)) + 1;
            var scratch = new float[needed * channels];
            var read = source.Read(scratch);
            var framesRead = read / channels;
            if (framesRead <= 0)
                return false;
            for (var i = 0; i < framesRead; i++)
            {
                var frame = new float[channels];
                Array.Copy(scratch, i * channels, frame, 0, channels);
                _pending.Add(frame);
            }
            return true;
        }

        private float[] ReadFrameInterpolated(double cursor)
        {
            var lower = (int)cursor;
            var frac = (float)(cursor - lower);
            var a = _pending[Math.Min(lower, _pending.Count - 1)];
            if (frac <= 0f || lower + 1 >= _pending.Count)
                return a;
            var b = _pending[lower + 1];
            var blended = new float[a.Length];
            for (var i = 0; i < a.Length; i++)
                blended[i] = a[i] + (b[i] - a[i]) * frac;
            return blended;
        }

        private void DiscardPendingFrame()
        {
            if (_pending.Count > 0)
                _pending.RemoveAt(0);
        }
    }
}