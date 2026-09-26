using AudioNovelify.Gateway;
using AudioNovelify.Hybrid.Services;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
using BlazorHybrid.TitleBarKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AudioNovelify.Hybrid;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .UseBlazorHybridTitleBar(options =>
            {
                options.HideNativeTitleBar = true;
                options.IsMinimizable = true;
                options.IsMaximizable = true;
                options.IsResizable = true;
                options.IsClosable = true;
            })
            .ConfigureFonts(fonts => { });

        builder.Services.AddMauiBlazorWebView();
        var dbPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AudioNovelify", "novel.db");
        builder.Services.AddDbContext<NovelDbContext>(o =>
            o.UseSqlite($"Data Source={dbPath}"));
        builder.Services.AddSingleton(new HttpClient());
        builder.Services.AddSingleton(sp => new LlmScriptAnnotator(
            sp.GetRequiredService<HttpClient>(),
            "http://localhost:1234/v1", "local", "qwen",
            "Split book text into JSON chunks with speaker, text, emotion, intensity, instruct.",
            "Annotate this book text as a JSON array:"));
        builder.Services.AddSingleton(sp => new LlmScriptReviewer(
            sp.GetRequiredService<HttpClient>(),
            "http://localhost:1234/v1", "local", "qwen"));
        builder.Services.AddSingleton(sp => new PersonaService(
            sp.GetRequiredService<HttpClient>(),
            "http://localhost:1234/v1", "local", "qwen"));
        builder.Services.AddSingleton(sp => new LoraGateway(
            sp.GetRequiredService<HttpClient>(), "http://127.0.0.1:4200"));
        builder.Services.AddSingleton<ConfigurationStore>();
        builder.Services.AddSingleton(sp => new SidecarProcess(
            "python",
            "C:\\Users\\nguye\\Desktop\\AudioNovelify\\engine\\shim.py",
            "http://127.0.0.1:4200/health"));
        builder.Services.AddSingleton<RenderQueue>();
        builder.Services.AddSingleton<UiProgress>();
        builder.Services.AddSingleton<IRenderProgress>(sp => sp.GetRequiredService<UiProgress>());
        builder.Services.AddSingleton<JobStore>();
        builder.Services.AddSingleton(sp => new TtsGateway(
            sp.GetRequiredService<HttpClient>(), "http://127.0.0.1:4200"));
        builder.Services.AddSingleton(sp => new BatchRenderer(
            sp.GetRequiredService<TtsGateway>(),
            sp.GetRequiredService<NovelDbContext>(),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioNovelify", "wav")));
        builder.Services.AddSingleton<AppHost>();
#if DEBUG
        builder.Services.AddBlazorWebViewDeveloperTools();
        builder.Logging.AddDebug();
#endif
        return builder.Build();
    }
}
