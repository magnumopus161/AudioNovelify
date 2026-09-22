using BlazorHybrid.TitleBarKit;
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
#if DEBUG
        builder.Services.AddBlazorWebViewDeveloperTools();
        builder.Logging.AddDebug();
#endif
        return builder.Build();
    }
}
