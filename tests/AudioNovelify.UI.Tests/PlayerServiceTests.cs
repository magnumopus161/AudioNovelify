using AudioNovelify.Uno.Services;
using Xunit;

namespace AudioNovelify.UI.Tests;

/// <summary>
/// PlayerService state-machine coverage against the fake backend (the NAudio
/// device path is environment-dependent, so CI exercises the seam, not the
/// endpoint). Covers the full transport lifecycle, seek clamping, volume/speed
/// passthrough, both sleep-timer modes, natural-end handling, and clean disposal.
/// </summary>
public class PlayerServiceTests
{
    private static PlayerService NewService(out PlayerService.FakePlayerBackend fake)
    {
        fake = new PlayerService.FakePlayerBackend();
        return new PlayerService(fake);
    }

    [Fact]
    public void Open_ReportsDurationAndStoppedState()
    {
        using var service = NewService(out var fake);

        service.Open("C:\\audio\\merged.wav");

        Assert.Equal(PlayerState.Stopped, service.State);
        Assert.Equal("C:\\audio\\merged.wav", service.CurrentPath);
        Assert.Equal(60_000, service.DurationMs);
        Assert.Equal("open", fake.Calls[0]);
    }

    [Fact]
    public void Open_RejectsBlankPath()
    {
        using var service = NewService(out _);
        Assert.ThrowsAny<ArgumentException>(() => service.Open(" "));
    }

    [Fact]
    public void Play_WithoutOpenFile_Throws()
    {
        using var service = NewService(out _);
        Assert.Throws<InvalidOperationException>(() => service.Play());
    }

    [Fact]
    public void PlayPauseStop_FollowTheStateMachine()
    {
        using var service = NewService(out var fake);
        var transitions = new List<PlayerState>();
        service.StateChanged += transitions.Add;

        service.Open("a.wav");
        service.Play();
        Assert.Equal(PlayerState.Playing, service.State);
        service.Pause();
        Assert.Equal(PlayerState.Paused, service.State);
        service.Play();
        Assert.Equal(PlayerState.Playing, service.State);
        service.Pause(); // idempotent guard: only Playing pauses
        service.Stop();
        Assert.Equal(PlayerState.Stopped, service.State);

        Assert.Contains(PlayerState.Playing, transitions);
        Assert.Contains(PlayerState.Paused, transitions);
        Assert.Contains(PlayerState.Stopped, transitions);
        // The player was playing again when paused, so a real pause reaches the backend.
        Assert.Equal(["open", "play", "pause", "play", "pause", "stop"], fake.Calls);
    }

    [Fact]
    public void Pause_WhileNotPlaying_IsNoOp()
    {
        using var service = NewService(out var fake);
        service.Open("a.wav");

        service.Pause(); // Stopped: nothing to pause

        Assert.Equal(PlayerState.Stopped, service.State);
        Assert.DoesNotContain("pause", fake.Calls);
    }

    [Fact]
    public void Seek_ClampsToDurationAndFiresPosition()
    {
        using var service = NewService(out var fake);
        long? lastPos = null;
        service.PositionChanged += (pos, _) => lastPos = pos;

        service.Open("a.wav");
        service.Seek(-5_000);
        Assert.Equal(0, lastPos);
        service.Seek(20_000);
        Assert.Equal(20_000, lastPos);
        Assert.Equal(20_000, fake.PositionMs);
        service.Seek(999_999); // clamped to the 60s duration
        Assert.Equal(60_000, lastPos);
    }

    [Fact]
    public void SetVolume_ClampsToUnitRange()
    {
        using var service = NewService(out var fake);
        service.Open("a.wav");

        service.SetVolume(1.5);
        Assert.Equal(1.0, service.Volume);
        Assert.Equal(1.0, fake.Volume);
        service.SetVolume(-0.2);
        Assert.Equal(0.0, service.Volume);
        service.SetVolume(0.4);
        Assert.Equal(0.4, service.Volume);
    }

    [Fact]
    public void SetSpeed_RequiresPositiveAndPassesThrough()
    {
        using var service = NewService(out var fake);
        service.Open("a.wav");

        Assert.Throws<ArgumentOutOfRangeException>(() => service.SetSpeed(0));
        service.SetSpeed(1.25);
        Assert.Equal(1.25, service.Speed);
        Assert.Equal(1.25, fake.Speed);
    }

    [Fact]
    public void SetSpeed_RaisesThroughWhenBackendLacksRateSupport()
    {
        var fake = new PlayerService.FakePlayerBackend { SupportsSpeed = false };
        using var service = new PlayerService(fake);
        service.Open("a.wav");

        Assert.Throws<NotSupportedException>(() => service.SetSpeed(1.5));
    }

    [Fact]
    public async Task SleepTimer_ByMinutes_StopsPlaybackAndFiresElapsed()
    {
        using var service = NewService(out var fake);
        string? elapsed = null;
        service.SleepTimerElapsed += msg => elapsed = msg;

        service.Open("a.wav");
        service.Play();
        service.SetSleepTimer(0.05); // 3 seconds
        await Task.Delay(400);       // let a few ticks run, well inside the window
        Assert.Equal(PlayerState.Playing, service.State);

        await Task.Delay(3_000);     // past the deadline

        Assert.Equal(PlayerState.Stopped, service.State);
        Assert.NotNull(elapsed);
        Assert.Contains(fake.Calls, c => c == "stop");
    }

    [Fact]
    public void SleepAtNextSceneBoundary_StopsWhenPositionReachesBoundary()
    {
        var scenes = new[]
        {
            new PlayerScene(1, "Chunk 1", 0, 10_000),
            new PlayerScene(2, "Chunk 2", 10_000, 10_000),
            new PlayerScene(3, "Chunk 3", 20_000, 10_000),
        };
        using var service = NewService(out var fake);
        string? elapsed = null;
        service.SleepTimerElapsed += msg => elapsed = msg;

        service.Open("a.wav");
        service.Play();
        service.SleepAtNextSceneBoundary(scenes); // next boundary ahead of 0 is 10s

        fake.Advance(9_000);  // still before the boundary
        // The timer polls every 250ms; give it a beat, then cross the boundary.
        Thread.Sleep(300);
        Assert.Equal(PlayerState.Playing, service.State);

        fake.Advance(2_000);  // position 11s >= 10s boundary
        Thread.Sleep(500);    // let the poll tick fire

        Assert.Equal(PlayerState.Stopped, service.State);
        Assert.NotNull(elapsed);
    }

    [Fact]
    public async Task NaturalEnd_StopsWithoutSleepTimer()
    {
        using var service = NewService(out var fake);
        service.Open("a.wav");
        service.Play();

        fake.Advance(60_000); // backend reaches the end on its own
        Thread.Sleep(100);

        Assert.Equal(PlayerState.Stopped, service.State);
    }

    [Fact]
    public async Task NaturalEnd_WithSleepTimer_ArmsElapsed()
    {
        using var service = NewService(out var fake);
        string? elapsed = null;
        service.SleepTimerElapsed += msg => elapsed = msg;

        service.Open("a.wav");
        service.Play();
        service.SetSleepTimer(30); // long deadline; track ends first
        fake.Advance(60_000);
        await Task.Delay(100);

        Assert.Equal(PlayerState.Stopped, service.State);
        Assert.NotNull(elapsed);
    }

    [Fact]
    public void CancelSleepTimer_ClearsTheDeadline()
    {
        using var service = NewService(out _);
        service.Open("a.wav");
        service.Play();
        service.SetSleepTimer(0.02);
        service.CancelSleepTimer();

        // The deadline passed, but cancellation must keep playback running.
        Thread.Sleep(150);
        Assert.Equal(PlayerState.Playing, service.State);
    }

    [Fact]
    public void Open_ReplacesCurrentFile()
    {
        using var service = NewService(out var fake);
        service.Open("a.wav");
        service.Play();

        service.Open("b.wav"); // switches files mid-playback

        Assert.Equal(PlayerState.Stopped, service.State);
        Assert.Equal("b.wav", service.CurrentPath);
        Assert.Equal(0, service.PositionMs);
        Assert.Contains("stop", fake.Calls);
    }

    [Fact]
    public void Dispose_StopsPlaybackAndReleasesBackend()
    {
        var fake = new PlayerService.FakePlayerBackend();
        var service = new PlayerService(fake);
        service.Open("a.wav");
        service.Play();

        service.Dispose();

        Assert.Equal(PlayerState.Idle, service.State);
        Assert.Null(service.CurrentPath);
        Assert.Contains("stop", fake.Calls);
        Assert.Contains("dispose", fake.Calls);

        // Idempotent: disposing twice must not throw.
        service.Dispose();
    }
}