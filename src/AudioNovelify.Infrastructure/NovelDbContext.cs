using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Infrastructure;

public sealed class ScriptRow
{
    public int Id { get; set; }
    public string Speaker { get; set; } = "";
    public string Text { get; set; } = "";
    public string Emotion { get; set; } = "neutral";
    public double Intensity { get; set; }
    public string Instruct { get; set; } = "";
    public string Status { get; set; } = "pending";
    public int? PauseAfterMs { get; set; }
}

public sealed class NovelDbContext : DbContext
{
    public NovelDbContext(DbContextOptions<NovelDbContext> options) : base(options) { }

    public DbSet<ScriptRow> ScriptRows => Set<ScriptRow>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<ScriptRow>().ToTable("scripts");
    }
}
