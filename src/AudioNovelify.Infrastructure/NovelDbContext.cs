using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Infrastructure;

public sealed class ProjectRow
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string SourceText { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Optional series membership (M3 series memory/cast registry). Nullable: standalone
    /// books are the default.
    /// </summary>
    public int? SeriesId { get; set; }

    public List<CharacterRow> Characters { get; set; } = new();
    public List<ScriptRow> ScriptRows { get; set; } = new();
}

public sealed class CharacterRow
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public string Name { get; set; } = "";
    public string Voice { get; set; } = "";
    public string AliasOf { get; set; } = "";
    public string PersonaDescription { get; set; } = "";
    public string SampleText { get; set; } = "";
    public string ReferenceWavPath { get; set; } = "";
    public string Notes { get; set; } = "";

    public ProjectRow? Project { get; set; }
}

public sealed class SeriesRow
{
    public int Id { get; set; }
    public string Name { get; set; } = "";

    public List<SeriesCharacterRow> Characters { get; set; } = new();
}

/// <summary>
/// Minimal series character registry (M0 backbone). Voice/visual detail columns are filled
/// in by M3 (voice packs, auto-cast, ImageStudio wiring); the schema lands now so retrofit
/// migrations are never needed.
/// </summary>
public sealed class SeriesCharacterRow
{
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public string Name { get; set; } = "";
    public string VisualDescription { get; set; } = "";
    public string VoiceJson { get; set; } = "";

    public SeriesRow? Series { get; set; }
}

public sealed class ScriptRow
{
    public int Id { get; set; }
    public int? ProjectId { get; set; }
    public string Speaker { get; set; } = "";
    public string Text { get; set; } = "";
    public string Emotion { get; set; } = "neutral";
    public double Intensity { get; set; }
    public string Instruct { get; set; } = "";
    public string Status { get; set; } = "pending";
    public int? PauseAfterMs { get; set; }

    /// <summary>
    /// When the row was claimed for rendering (set when the status moves to <c>generating</c>).
    /// Null for rows that never entered a render pass; used by stuck-row recovery so live
    /// workers' rows are not reset out from under them.
    /// </summary>
    public DateTime? StartedAtUtc { get; set; }

    /// <summary>
    /// Zero-based chapter position inside the source project, for per-chapter annotation
    /// checkpointing (M0). Null for rows written before checkpointing existed or by callers
    /// that do not track chapters.
    /// </summary>
    public int? ChapterIndex { get; set; }

    /// <summary>
    /// BCP-47 language tag of this row's text (M3 i18n). Null means the project's default
    /// language; set by the translation stage when a chunk's language differs from the default.
    /// </summary>
    public string? Lang { get; set; }

    /// <summary>
    /// Id of the source row this row was translated from (M3 i18n). Null for original
    /// (non-translated) rows.
    /// </summary>
    public int? TranslationOf { get; set; }

    public ProjectRow? Project { get; set; }
}

/// <summary>
/// A rendered take of a script chunk, keyed by content hash. Re-rendering identical content
/// can reuse an active take instead of paying TTS again. Only one take per
/// (chunkHash, voiceParamsHash) pair is active at a time.
/// </summary>
public sealed class TakeRow
{
    public int Id { get; set; }
    public string ChunkHash { get; set; } = "";
    public string VoiceParamsHash { get; set; } = "";
    public string WavPath { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public bool IsActive { get; set; } = true;
}

/// <summary>
/// Snapshot/restore entry for annotation undo (M0 backbone). <c>PayloadJson</c> holds the
/// affected-row snapshot; restore semantics are owned by the undo-journal feature that
/// writes these rows.
/// </summary>
public sealed class UndoJournalRow
{
    public int Id { get; set; }
    public int? ProjectId { get; set; }
    public string OpKind { get; set; } = "";
    public string PayloadJson { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public bool IsRestored { get; set; }
}

public static class PipelineRunStatus
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}

public static class PipelineStageStatus
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}

/// <summary>
/// One pipeline execution (M0 backbone). Stages run sequentially; per-stage rows carry
/// status so a crashed run resumes from the last stage that did not complete.
/// </summary>
public sealed class PipelineRunRow
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public string Status { get; set; } = PipelineRunStatus.Pending;
    public string CurrentStage { get; set; } = "";
    public double CostSpent { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public List<PipelineStageRow> Stages { get; set; } = new();
}

/// <summary>
/// Per-stage execution record for a <see cref="PipelineRunRow"/>. <c>Stage</c> stores the
/// pipeline stage name (see PipelineStage in Gateway).
/// </summary>
public sealed class PipelineStageRow
{
    public int Id { get; set; }
    public int RunId { get; set; }
    public string Stage { get; set; } = "";
    public string Status { get; set; } = PipelineStageStatus.Pending;
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? FinishedAtUtc { get; set; }
    public string? Error { get; set; }

    public PipelineRunRow? Run { get; set; }
}

public sealed class NovelDbContext : DbContext
{
    public NovelDbContext(DbContextOptions<NovelDbContext> options) : base(options) { }

    public DbSet<ProjectRow> Projects => Set<ProjectRow>();
    public DbSet<CharacterRow> Characters => Set<CharacterRow>();
    public DbSet<ScriptRow> ScriptRows => Set<ScriptRow>();
    public DbSet<SeriesRow> Series => Set<SeriesRow>();
    public DbSet<SeriesCharacterRow> SeriesCharacters => Set<SeriesCharacterRow>();
    public DbSet<TakeRow> Takes => Set<TakeRow>();
    public DbSet<UndoJournalRow> UndoJournal => Set<UndoJournalRow>();
    public DbSet<PipelineRunRow> PipelineRuns => Set<PipelineRunRow>();
    public DbSet<PipelineStageRow> PipelineStages => Set<PipelineStageRow>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<ProjectRow>(e =>
        {
            e.ToTable("projects");
        });

        b.Entity<CharacterRow>(e =>
        {
            e.ToTable("characters");
            e.HasIndex(c => new { c.ProjectId, c.Name }).IsUnique();
            e.HasOne(c => c.Project)
                .WithMany(p => p.Characters)
                .HasForeignKey(c => c.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ScriptRow>(e =>
        {
            e.ToTable("scripts");
            e.HasIndex(s => s.ProjectId);
            e.HasIndex(s => s.TranslationOf);
            e.HasOne(s => s.Project)
                .WithMany(p => p.ScriptRows)
                .HasForeignKey(s => s.ProjectId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ProjectRow>(e =>
        {
            e.HasIndex(p => p.SeriesId);
        });

        b.Entity<SeriesRow>(e =>
        {
            e.ToTable("series");
        });

        b.Entity<SeriesCharacterRow>(e =>
        {
            e.ToTable("series_characters");
            e.HasIndex(c => new { c.SeriesId, c.Name }).IsUnique();
            e.HasOne(c => c.Series)
                .WithMany(s => s.Characters)
                .HasForeignKey(c => c.SeriesId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<TakeRow>(e =>
        {
            e.ToTable("takes");
            e.HasIndex(t => new { t.ChunkHash, t.VoiceParamsHash });
        });

        b.Entity<UndoJournalRow>(e =>
        {
            e.ToTable("undo_journal");
        });

        b.Entity<PipelineRunRow>(e =>
        {
            e.ToTable("pipeline_runs");
            e.HasIndex(r => r.ProjectId);
        });

        b.Entity<PipelineStageRow>(e =>
        {
            e.ToTable("pipeline_stages");
            e.HasIndex(s => s.RunId);
            e.HasOne(s => s.Run)
                .WithMany(r => r.Stages)
                .HasForeignKey(s => s.RunId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
