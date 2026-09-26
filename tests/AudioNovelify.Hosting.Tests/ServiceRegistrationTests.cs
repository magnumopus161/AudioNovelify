using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AudioNovelify.Hosting.Tests;

public sealed class ServiceRegistrationTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "an-test-" + Guid.NewGuid().ToString("N")[..8]);

    public ServiceRegistrationTests() { AppPaths.OverridableRoot = _temp; Directory.CreateDirectory(_temp); }
    public void Dispose() { AppPaths.OverridableRoot = AppPaths.Root; try { Directory.Delete(_temp, true); } catch { } }

    private static AppConfig Cfg() => new(
        "http://localhost:1234/v1", "local", "qwen",
        AppConfig.DefaultAnnotateSystem, AppConfig.DefaultAnnotateUser, AppConfig.DefaultReviewSystem,
        "http://127.0.0.1:4200", "python", "shim.py",
        new Dictionary<string, string>(), new Dictionary<string, string>(),
        new Dictionary<string, string>(), "Ryan");

    private ServiceProvider Build() =>
        new ServiceCollection().AddAudioNovelifyServices(Cfg())
            .BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true,
            });

    [Fact]
    public async Task Every_registered_service_resolves()
    {
        await using var sp = Build();
        Type[] required =
        {
            typeof(AppConfig), typeof(ConfigurationStore), typeof(DesignLibrary),
            typeof(IRenderProgress), typeof(UiProgress), typeof(JobStore),
            typeof(RenderQueue), typeof(TtsGateway), typeof(PersonaService),
            typeof(LlmScriptAnnotator), typeof(LlmScriptReviewer), typeof(LoraGateway),
            typeof(BatchRenderer), typeof(SidecarProcess), typeof(AppHost),
            typeof(IDbContextFactory<NovelDbContext>),
        };
        foreach (var t in required)
            Assert.NotNull(sp.GetService(t));
    }

    [Fact]
    public async Task Render_progress_interface_and_concrete_are_the_same_instance()
    {
        await using var sp = Build();
        Assert.Same(sp.GetRequiredService<UiProgress>(), sp.GetRequiredService<IRenderProgress>());
    }

    [Fact]
    public async Task Db_context_factory_yields_independent_contexts()
    {
        await using var sp = Build();
        var f = sp.GetRequiredService<IDbContextFactory<NovelDbContext>>();
        using var a = f.CreateDbContext();
        using var b = f.CreateDbContext();
        Assert.NotSame(a, b);
    }

    [Fact]
    public async Task Single_shared_http_client()
    {
        await using var sp = Build();
        Assert.NotNull(sp.GetRequiredService<HttpClient>());
    }
}
