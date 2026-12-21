using AudioNovelify.Uno.Components;
using AudioNovelify.Uno.Services;
using Microsoft.UI.Reactor;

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
        configure: _ => StudioTheme.InstallTheme());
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
