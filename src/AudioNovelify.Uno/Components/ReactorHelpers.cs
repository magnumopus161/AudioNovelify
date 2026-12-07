using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

internal static class ReactorHelpers
{
    public static Element PageScroll(string title, params Element[] children)
    {
        var items = new Element[children.Length + 1];
        items[0] = Material3.Headline(title);
        Array.Copy(children, 0, items, 1, children.Length);
        return ScrollView(VStack(12, items).Padding(24)).Background(Material3.BackgroundBrush);
    }

    public static Element BrowseFileButton(string label, Action<string> onPicked, bool isEnabled = true) =>
        RenderEachTime(ctx =>
            Button(label, () => _ = PickFilePathAsync(ctx, onPicked)).MaterialOutlined().IsEnabled(isEnabled));

    private static async Task PickFilePathAsync(RenderContext ctx, Action<string> onPicked)
    {
        var file = await ctx.UseFilePickerAsync(new FilePickerOptions());
        if (file is not null)
            onPicked(file.Path);
    }

    public static async Task RunBusyAsync(
        Action<bool> setIsBusy,
        Action<string> setStatus,
        string busyStatus,
        Func<Task> action,
        string errorPrefix)
    {
        setIsBusy(true);
        setStatus(busyStatus);
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            setStatus($"{errorPrefix}: {ex.Message}");
        }
        finally
        {
            setIsBusy(false);
        }
    }
}
