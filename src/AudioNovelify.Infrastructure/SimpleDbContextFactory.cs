using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Infrastructure;

public sealed class SimpleDbContextFactory(DbContextOptions<NovelDbContext> options)
    : IDbContextFactory<NovelDbContext>
{
    public NovelDbContext CreateDbContext() => new(options);
}
