using AudioNovelify.Core;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
using AudioNovelify.Uno.Services;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

/// <summary>
/// Player page: plays the project's merged/mixed wav with transport controls
/// (play/pause/stop), a position slider, volume, a fixed speed selector
/// (0.75/1/1.25/1.5), a clickable scene/chapter list derived from
/// <see cref="Timeline.ComputeStarts"/>, and a sleep timer (fixed minutes or
/// the next scene boundary). One <see cref="PlayerService"/> per page visit;
/// it (and its NAudio device) is disposed when the page unmounts, so switching
/// pages always releases the audio endpoint.
/// </summary>
public sealed class PlayerComponent : Component
{
    private static readonly (string Label, double Minutes)[] SleepOptions =
    [
        ("Off", 0), ("5 min", 5), ("10 min", 10), ("15 min", 15),
        ("30 min", 30), ("60 min", 60), ("Next scene", -1),
    ];

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        if (projectCtx.ActiveProject is not { } project)
            return ReactorHelpers.NoProjectSelected("Player", projectCtx.NavigateTo, projectCtx.OpenCreateProject);

        var (status, setStatus) = UseState("");
        var (audioPath, setAudioPath) = UseState<string?>(null);
        var (state, setState) = UseState(PlayerState.Idle);
        var (positionMs, setPositionMs) = UseState(0L);
        var (durationMs, setDurationMs) = UseState(0L);
        var (volume, setVolume) = UseState(1.0);
        var (speedIndex, setSpeedIndex) = UseState(1); // 1.0x default
        var (sleepIndex, setSleepIndex) = UseState(0); // Off default
        var (scenes, setScenes) = UseState<IReadOnlyList<PlayerScene>>(Array.Empty<PlayerScene>());

        var playerRef = UseRef<PlayerService?>(null);

        var safeName = StoragePaths.SanitizeFileName(project.Name, $"project_{project.Id}");
        var exportsDir = services.ProjectExportsDir(project.Id);
        var mixedWav = Path.Combine(exportsDir, $"{safeName}_mixed.wav");
        var mergedWav = Path.Combine(exportsDir, $"{safeName}.wav");

        PlayerService EnsurePlayer()
        {
            if (playerRef.Current is not null)
                return playerRef.Current;

            var service = new PlayerService();
            service.StateChanged += s => setState(s);
            service.PositionChanged += (pos, total) =>
            {
                setPositionMs(pos);
                if (total > 0)
                    setDurationMs(total);
            };
            service.SleepTimerElapsed += msg => setStatus(msg);
            playerRef.Current = service;
            return service;
        }

        // Page unmount: dispose the service (stops playback, releases the device).
        UseEffect(() =>
        {
            var current = playerRef;
            return () =>
            {
                current.Current?.Dispose();
                current.Current = null;
            };
        }, []);

        // Scene list: rendered chunks in row order, durations from the same
        // file-size estimate the mix/merge path uses, starts from Timeline.
        UseEffect(() =>
        {
            var disposed = false;
            async Task LoadScenesAsync()
            {
                try
                {
                    var rows = (await services.Projects.GetScriptRowsAsync(project.Id)).ToList();
                    var pairs = rows
                        .Select(r => (Row: r, Wav: Path.Combine(services.ProjectWavDir(project.Id), $"chunk_{r.Id:D4}.wav")))
                        .Where(p => File.Exists(p.Wav))
                        .ToList();
                    if (disposed)
                        return;

                    var clips = pairs
                        .Select(p => new RenderedClip(p.Row.Id, p.Wav, DurationMs: 0, p.Row.Text, p.Row.Speaker))
                        .ToList();
                    var durations = OutputPlan.ComputeDurationsMs(clips);
                    var chunks = pairs
                        .Select(p => new ScriptChunk(
                            p.Row.Id, p.Row.Speaker, p.Row.Text, p.Row.Emotion,
                            p.Row.Intensity, p.Row.Instruct, p.Row.Status, p.Row.PauseAfterMs))
                        .ToList();
                    var starts = Timeline.ComputeStarts(chunks, durations);

                    var built = new List<PlayerScene>(pairs.Count);
                    for (var i = 0; i < pairs.Count; i++)
                        built.Add(new PlayerScene(
                            pairs[i].Row.Id,
                            $"Chunk {pairs[i].Row.Id} · {pairs[i].Row.Speaker}",
                            starts[i],
                            durations[i]));
                    setScenes(built);
                }
                catch (Exception ex)
                {
                    if (!disposed)
                        setStatus($"Scene list unavailable: {ex.Message}");
                }
            }
            _ = LoadScenesAsync();
            return () => disposed = true;
        }, [project.Id]);

        void OpenFile(string path)
        {
            try
            {
                var player = EnsurePlayer();
                player.Open(path);
                setAudioPath(path);
                setDurationMs(player.DurationMs);
                setPositionMs(0);
                player.SetVolume(volume);
                player.SetSpeed(PlayerSpeeds.Options[speedIndex]);
                setStatus($"Loaded {Path.GetFileName(path)}.");
            }
            catch (Exception ex)
            {
                setStatus($"Could not open '{path}': {ex.Message}");
            }
        }

        void TogglePlayPause()
        {
            try
            {
                var player = EnsurePlayer();
                if (audioPath is null)
                {
                    // Default to the project's mixed (or merged) wav when present.
                    var fallback = File.Exists(mixedWav) ? mixedWav : File.Exists(mergedWav) ? mergedWav : null;
                    if (fallback is null)
                    {
                        setStatus("No merged/mixed wav found. Run Merge All (or Mix with BGM) on the Result page first, or browse for a file.");
                        return;
                    }
                    OpenFile(fallback);
                }

                if (player.State == PlayerState.Playing)
                    player.Pause();
                else
                    player.Play();
            }
            catch (Exception ex)
            {
                setStatus($"Playback failed (no audio device?): {ex.Message}");
            }
        }

        void StopPlayback()
        {
            try { playerRef.Current?.Stop(); }
            catch (Exception ex) { setStatus($"Stop failed: {ex.Message}"); }
        }

        void OnSpeedSelected(int index)
        {
            setSpeedIndex(index);
            try { playerRef.Current?.SetSpeed(PlayerSpeeds.Options[index]); }
            catch (Exception ex) { setStatus($"Speed change failed: {ex.Message}"); }
        }

        void OnSleepSelected(int index)
        {
            setSleepIndex(index);
            var player = playerRef.Current;
            if (player is null)
                return;
            try
            {
                if (SleepOptions[index].Minutes < 0)
                {
                    player.SleepAtNextSceneBoundary(scenes);
                    setStatus("Sleep timer: will stop at the next scene boundary.");
                }
                else if (SleepOptions[index].Minutes <= 0)
                {
                    player.CancelSleepTimer();
                }
                else
                {
                    player.SetSleepTimer(SleepOptions[index].Minutes);
                    setStatus($"Sleep timer: stopping in {SleepOptions[index].Label}.");
                }
            }
            catch (Exception ex) { setStatus($"Sleep timer failed: {ex.Message}"); }
        }

        void SeekToScene(PlayerScene scene)
        {
            try
            {
                var player = EnsurePlayer();
                if (audioPath is null)
                {
                    setStatus("Load a file first (Play starts the default merged wav).");
                    return;
                }
                player.Seek(scene.StartMs);
                player.Play();
            }
            catch (Exception ex) { setStatus($"Seek failed: {ex.Message}"); }
        }

        var durationSec = Math.Max(1, durationMs / 1000);
        var isPlaying = state == PlayerState.Playing;

        var transportCard = StudioUI.Panel(StudioUI.Rows(12,
            (GridSize.Auto, StudioUI.Columns(12,
                (GridSize.Star(1), StudioUI.FieldLabel("TRANSPORT")),
                (GridSize.Auto, StudioUI.Badge(
                    state switch
                    {
                        PlayerState.Playing => "Playing",
                        PlayerState.Paused => "Paused",
                        PlayerState.Stopped => "Loaded",
                        _ => "No file",
                    },
                    isPlaying ? BadgeTone.Success
                        : state == PlayerState.Paused ? BadgeTone.Warning
                        : BadgeTone.Neutral)))),
            (GridSize.Auto, StudioUI.Columns(8,
                (GridSize.Auto, Button(isPlaying ? "Pause" : "Play", TogglePlayPause).PrimaryButton()),
                (GridSize.Auto, Button("Stop", StopPlayback).SecondaryButton().IsEnabled(state != PlayerState.Idle && state != PlayerState.Stopped)),
                (GridSize.Star(1), Slider(
                        Optional<double>.Of(Math.Min(positionMs, durationMs) / 1000.0),
                        0, durationSec, v =>
                        {
                            try { playerRef.Current?.Seek((long)(v * 1000)); }
                            catch (Exception ex) { setStatus($"Seek failed: {ex.Message}"); }
                        }).HAlign(HorizontalAlignment.Stretch)))),
            (GridSize.Auto, HStack(8,
                StudioUI.MicroText(FormatMs(positionMs)),
                StudioUI.MicroText(" / "),
                StudioUI.MicroText(FormatMs(durationMs))))));

        var settingsCard = StudioUI.Panel(StudioUI.Rows(12,
            (GridSize.Auto, StudioUI.FieldLabel("VOLUME & SPEED")),
            (GridSize.Auto, StudioUI.Columns(8,
                (GridSize.Px(120), StudioUI.MicroText($"Volume {volume:P0}").VAlign(VerticalAlignment.Center)),
                (GridSize.Star(1), Slider(
                    Optional<double>.Of(volume), 0, 1, v =>
                    {
                        setVolume(v);
                        try { playerRef.Current?.SetVolume(v); }
                        catch { /* device not open yet; applied on load */ }
                    }).HAlign(HorizontalAlignment.Stretch)))),
            (GridSize.Auto, StudioUI.Columns(8,
                (GridSize.Px(120), StudioUI.MicroText("Speed").VAlign(VerticalAlignment.Center)),
                (GridSize.Auto, ComboBox(
                    PlayerSpeeds.Options.Select(s => $"{s:0.##}x").ToArray(),
                    Optional<int>.Of(speedIndex), OnSpeedSelected)))),
            (GridSize.Auto, StudioUI.Columns(8,
                (GridSize.Px(120), StudioUI.MicroText("Sleep timer").VAlign(VerticalAlignment.Center)),
                (GridSize.Auto, ComboBox(
                    SleepOptions.Select(o => o.Label).ToArray(),
                    Optional<int>.Of(sleepIndex), OnSleepSelected))))));

        var fileCard = StudioUI.Panel(StudioUI.Rows(10,
            (GridSize.Auto, StudioUI.FieldLabel("AUDIO FILE")),
            (GridSize.Auto, StudioUI.MutedText(
                audioPath ?? $"Default: {(File.Exists(mixedWav) ? mixedWav : File.Exists(mergedWav) ? mergedWav : "(no merged wav yet)")}")),
            (GridSize.Auto, HStack(8,
                ReactorHelpers.BrowseFileButton("Browse...", OpenFile),
                StudioUI.MicroText("WAV files only (the merged/mixed master recommended).").VAlign(VerticalAlignment.Center)))));

        var sceneRows = scenes.Count == 0
            ? (Element)StudioUI.EmptyState("No scenes yet", "Render chunks on the Editor page and their scene list will appear here.")
            : StudioUI.VScroll(VStack(6, scenes
                .Select(scene => Button(
                    $"{scene.Label}  ·  {FormatMs(scene.StartMs)}",
                    () => SeekToScene(scene))
                    .SecondaryButton()
                    .HAlign(HorizontalAlignment.Stretch)
                    .HorizontalContentAlignment(HorizontalAlignment.Left))
                .Cast<Element>()
                .ToArray()))
            .Height(360);

        var sceneCard = StudioUI.Panel(StudioUI.Rows(10,
            (GridSize.Auto, StudioUI.Columns(8,
                (GridSize.Star(1), StudioUI.CardTitle("Chapters / Scenes")),
                (GridSize.Auto, StudioUI.Badge(
                    $"{scenes.Count} scene(s)",
                    scenes.Count > 0 ? BadgeTone.Accent : BadgeTone.Neutral)))),
            (GridSize.Auto, sceneRows)));

        return StudioUI.ProjectWorkspacePage(
            projectCtx,
            project,
            "Player",
            "Play the merged/mixed narration with transport controls, scene seek, speed and a sleep timer.",
            actions: null,
            status,
            VStack(16, transportCard, settingsCard, fileCard, sceneCard),
            maxWidth: 900);
    }

    internal static string FormatMs(long ms)
    {
        if (ms < 0)
            ms = 0;
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }
}