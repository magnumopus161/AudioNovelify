using Microsoft.Data.Sqlite;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

internal static class ReactorHelpers
{
    public static Element NoProjectSelected(string pageTitle, Action<string> navigateTo, Action? onCreateProject = null) =>
        StudioUI.WorkspacePage(
            pageTitle,
            "Select or create a project before working in this workspace.",
            actions: null,
            status: null,
            body: StudioUI.Panel(VStack(12,
                StudioUI.CardTitle("No active project selected."),
                StudioUI.MutedText("Create or select a project to manage its script, characters, voices, and audio independently."),
                onCreateProject is not null
                    ? HStack(8,
                        Button("+ New Project", onCreateProject).PrimaryButton(),
                        Button("Go to Projects", () => navigateTo("projects")).SecondaryButton())
                    : HStack(0, Button("Go to Projects", () => navigateTo("projects")).PrimaryButton())
            )),
            maxWidth: 560);

    public static Element BrowseFileButton(string label, Action<string> onPicked, bool isEnabled = true) =>
        RenderEachTime(ctx =>
            Button(label, () => _ = PickFilePathAsync(ctx, onPicked)).SecondaryButton().IsEnabled(isEnabled));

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
            var services = AudioNovelify.Uno.Services.AppServices.Current;
            var detail = FormatExceptionDetail(ex, services?.DbPath);
            services?.LogError($"{errorPrefix} [db={services.DbPath}]: {ex}");
            setStatus($"{errorPrefix}: {detail}");
        }
        finally
        {
            setIsBusy(false);
        }
    }

    private static string FormatExceptionDetail(Exception ex, string? dbPath)
    {
        if (ex.Message.Contains("SQLite error", StringComparison.OrdinalIgnoreCase))
            return ex.Message;

        var sqliteEx = FindSqliteException(ex);
        if (sqliteEx is not null)
        {
            return string.IsNullOrWhiteSpace(dbPath)
                ? $"{ex.Message} (SQLite {sqliteEx.SqliteErrorCode}/{sqliteEx.SqliteExtendedErrorCode}: {sqliteEx.Message})"
                : $"{ex.Message} (SQLite {sqliteEx.SqliteErrorCode}/{sqliteEx.SqliteExtendedErrorCode}: {sqliteEx.Message} [db: {dbPath}])";
        }

        return ex.InnerException is { Message.Length: > 0 } inner
            ? $"{ex.Message} ({inner.Message})"
            : ex.Message;
    }

    private static SqliteException? FindSqliteException(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqliteEx)
                return sqliteEx;
        }

        return null;
    }
}
