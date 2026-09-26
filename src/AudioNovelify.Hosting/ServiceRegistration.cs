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
        services.AddDbContextFactory<NovelDbContext>(o => o.UseSqlite($"Data Source={AppPaths.DbPath}"));
        services.AddScoped<NovelDbContext>(sp =>
            sp.GetRequiredService<IDbContextFactory<NovelDbContext>>().CreateDbContext());
        services.AddSingleton(new HttpClient());
        services.AddSingleton(config);

        services.AddSingleton(sp => new LlmScriptAnnotator(
            sp.GetRequiredService<HttpClient>(), config.LlmBaseUrl, config.LlmApiKey, config.LlmModel,
            config.AnnotateSystemPrompt, config.AnnotateUserPrompt));
        services.AddSingleton(sp => new LlmScriptReviewer(
            sp.GetRequiredService<HttpClient>(), config.LlmBaseUrl, config.LlmApiKey, config.LlmModel));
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
        services.AddSingleton(sp => new BatchRenderer(
            sp.GetRequiredService<TtsGateway>(),
            sp.GetRequiredService<NovelDbContext>(),
            AppPaths.WavDir));
        services.AddSingleton<AppHost>();
        return services;
    }
}
