using AudioNovelify.Infrastructure;

namespace AudioNovelify.Gateway;

/// <summary>
/// Sequential pipeline stages (M0 backbone), executed in declaration order for a
/// PipelineRunRow. Stage names are persisted in pipeline_stages.Stage.
/// </summary>
public enum PipelineStage
{
    Parse,
    Annotate,
    Cast,
    Tts,
    Mix,
    Images,
    Video,
}

public static class PipelineStageNames
{
    public static IReadOnlyDictionary<PipelineStage, string> All { get; } = new Dictionary<PipelineStage, string>
    {
        [PipelineStage.Parse] = "parse",
        [PipelineStage.Annotate] = "annotate",
        [PipelineStage.Cast] = "cast",
        [PipelineStage.Tts] = "tts",
        [PipelineStage.Mix] = "mix",
        [PipelineStage.Images] = "images",
        [PipelineStage.Video] = "video",
    };

    public static string ToName(PipelineStage stage) =>
        All.TryGetValue(stage, out var name) ? name : stage.ToString().ToLowerInvariant();

    public static bool TryParse(string? name, out PipelineStage stage)
    {
        foreach (var (s, n) in All)
        {
            if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
            {
                stage = s;
                return true;
            }
        }

        stage = default;
        return false;
    }
}

/// <summary>Outcome of one pipeline stage execution.</summary>
public enum PipelineStageOutcome
{
    Success,
    Failed,
}

/// <summary>
/// Work performed by one pipeline stage. Implementations receive the run/project ids and a
/// cancellation token; exceptions signal failure (retried per the stage retry policy).
/// </summary>
public interface IPipelineStage
{
    PipelineStage Stage { get; }

    Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct);
}

/// <summary>Context handed to each stage execution.</summary>
public sealed record PipelineStageContext(
    int RunId,
    int ProjectId,
    PipelineStage Stage,
    int Attempt);

/// <summary>Progress reporting for a running pipeline.</summary>
public interface IPipelineProgress
{
    /// <summary>Raised when a stage starts (including retry attempts).</summary>
    void StageStarted(PipelineStage stage, int attempt);

    /// <summary>Raised when a stage finishes successfully.</summary>
    void StageCompleted(PipelineStage stage);

    /// <summary>Raised when a stage fails permanently (after retries).</summary>
    void StageFailed(PipelineStage stage, Exception error);
}

public sealed class NoOpPipelineProgress : IPipelineProgress
{
    public void StageStarted(PipelineStage stage, int attempt) { }
    public void StageCompleted(PipelineStage stage) { }
    public void StageFailed(PipelineStage stage, Exception error) { }
}

/// <summary>Pluggable mix stage (M2: SoundStage BGM/ambience). Default is a no-op.</summary>
public interface IMixStage : IPipelineStage
{
}

public sealed class NoOpMixStage : IMixStage
{
    public PipelineStage Stage => PipelineStage.Mix;

    public Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct) =>
        Task.FromResult(PipelineStageOutcome.Success);
}

/// <summary>Pluggable image stage (M2: ImageStudio scene illustrations). Default is a no-op.</summary>
public interface IImageStage : IPipelineStage
{
}

public sealed class NoOpImageStage : IImageStage
{
    public PipelineStage Stage => PipelineStage.Images;

    public Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct) =>
        Task.FromResult(PipelineStageOutcome.Success);
}

/// <summary>Pluggable video stage (M2: VisualExport episode MP4). Default is a no-op.</summary>
public interface IVideoStage : IPipelineStage
{
}

public sealed class NoOpVideoStage : IVideoStage
{
    public PipelineStage Stage => PipelineStage.Video;

    public Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct) =>
        Task.FromResult(PipelineStageOutcome.Success);
}