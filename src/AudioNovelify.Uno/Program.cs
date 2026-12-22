using AudioNovelify.Uno.Components;
using AudioNovelify.Uno.Services;
using Microsoft.UI.Reactor;

namespace AudioNovelify.Uno;

internal static class Program
{
    // [STAThread] is required, not cosmetic: top-level statements compile to a Main
    // without it, so the thread is MTA. Uno's Win32 host calls OleInitialize() on this
    // thread (fails on MTA) and its file picker calls IFileOpenDialog::Show on it,
    // which then blocks forever with no dialog window ever created — the app freezes
    // the moment "Load .txt..." is clicked.
    [STAThread]
    private static void Main(string[] args)
    {
        var services = AppServices.Create();
        AppServices.Current = services;

        // Observe the background host-start task so a startup fault is logged instead of
        // surfacing later as an unobserved-task crash on finalization.
        _ = Task.Run(services.Host.StartAsync).ContinueWith(
            t => System.Diagnostics.Trace.TraceError(
                $"Host start failed: {t.Exception?.GetBaseException().Message}"),
            TaskContinuationOptions.OnlyOnFaulted);

        try
        {
            ReactorApp.Run<AudioNovelifyApp>(
                "AudioNovelify",
                width: 1280,
                height: 840,
                configure: host =>
                {
                    StudioTheme.InstallTheme();

                    // Default window mode: always start maximized (full screen). The app is a
                    // desktop studio tool meant to be used at full size; the user can still
                    // restore/resize manually, but every launch opens maximized.
                    try
                    {
                        if (host?.Window is Microsoft.UI.Xaml.Window window)
                        {
                            window.Activate();
                            if (window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
                            {
                                presenter.Maximize();
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        // Never let a window-manager quirk break startup; worst case the
                        // window opens at its default size.
                        System.Diagnostics.Trace.TraceWarning(
                            $"Could not start maximized: {ex.Message}");
                    }
                });
        }
        finally
        {
            // Never let shutdown disposal replace or mask the exception that is already propagating,
            // and never block indefinitely on a faulted/canceled disposal task.
            try
            {
                services.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Dispose during shutdown failed: {ex.Message}");
            }
        }
    }
}
