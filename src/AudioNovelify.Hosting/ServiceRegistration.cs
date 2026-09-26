using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AudioNovelify.Hosting;

public static class ServiceRegistration
{
    public static IServiceCollection AddAudioNovelifyServices(
        this IServiceCollection services, AppConfig config)
    {
        // A bare connection string with no busy timeout makes concurrent
        // read/write from 4 render workers fail with SQLITE_BUSY.
        services.AddDbContextFactory<NovelDbContext>(o =>
            o.UseSqlite($"Data Source={AppPaths.DbPath};Default Timeout=30"));
        services.AddSingleton(new HttpClient());
        services.AddSingleton(config);

        services.AddSingleton(sp => new LlmScriptAnnotator(
            sp.GetRequiredService<HttpClient>(), config.LlmBaseUrl, config.LlmApiKey, config.LlmModel,
            config.AnnotateSystemPrompt, config.AnnotateUserPrompt));
        services.AddSingleton(sp => new LlmScriptReviewer(
            sp.GetRequiredService<HttpClient>(), config.LlmBaseUrl, config.LlmApiKey, config.LlmModel,
            config.ReviewSystemPrompt));
        services.AddSingleton(sp => new PersonaService(
            sp.GetRequiredService<HttpClient>(), config.LlmBaseUrl, config.LlmApiKey, config.LlmModel));
        services.AddSingleton(sp => new LoraGateway(
            sp.GetRequiredService<HttpClient>(), config.SidecarBaseUrl));
        services.AddSingleton(sp => new TtsGateway(
            sp.GetRequiredService<HttpClient>(), config.SidecarBaseUrl));

        services.AddSingleton<ConfigurationStore>();
        services.AddSingleton<DesignLibrary>();
        services.AddSingleton(new SidecarProcess(
            config.SidecarPythonExe, config.SidecarScriptPath, config.SidecarBaseUrl + "/health"));
        services.AddSingleton<RenderQueue>();
        services.AddSingleton<UiProgress>();
        services.AddSingleton<IRenderProgress>(sp => sp.GetRequiredService<UiProgress>());
        services.AddSingleton<JobStore>();
        services.AddSingleton<BatchRenderer>();
        services.AddSingleton<AppHost>();
        return services;
    }
}
