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

    public ProjectRow? Project { get; set; }
}

public sealed class NovelDbContext : DbContext
{
    public NovelDbContext(DbContextOptions<NovelDbContext> options) : base(options) { }

    public DbSet<ProjectRow> Projects => Set<ProjectRow>();
    public DbSet<CharacterRow> Characters => Set<CharacterRow>();
    public DbSet<ScriptRow> ScriptRows => Set<ScriptRow>();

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
            e.HasOne(s => s.Project)
                .WithMany(p => p.ScriptRows)
                .HasForeignKey(s => s.ProjectId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
