using System.Diagnostics;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using Microsoft.Data.Sqlite;

namespace AudioNovelify.UiTests;

/// <summary>
/// One test's sandbox: a fresh data directory, fake providers, and the app process
/// pointed at both through AUDIONOVELIFY_DATA_DIR. Disposing closes the app.
/// </summary>
internal sealed class AppSession : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(120);

    private readonly UIA3Automation _automation = new();
    private Process? _process;
    private AutomationElement? _window;

    public AppSession()
    {
        DataDir = Directory.CreateTempSubdirectory("audionovelify-ui-").FullName;
        File.WriteAllText(Path.Combine(DataDir, "config.json"), JsonSerializer.Serialize(new
        {
            LlmProvider = "openai",
            LlmBaseUrl = Providers.BaseUrl,
            LlmApiKey = "test",
            LlmModel = "fake-model",
            TtsProvider = "openai",
            TtsBaseUrl = Providers.BaseUrl,
            TtsApiKey = "test",
            TtsModel = "fake-model",
            UseFullLlmAnnotation = true,
        }));
        // A fresh data directory is a first run; skip onboarding so tests start on Projects.
        File.WriteAllText(Path.Combine(DataDir, "onboarding-done"), "");
    }

    public FakeProviderServer Providers { get; } = new();

    public string DataDir { get; }

    public void Start()
    {
        var start = new ProcessStartInfo(AppExePath()) { UseShellExecute = false };
        start.Environment["AUDIONOVELIFY_DATA_DIR"] = DataDir;
        _process = Process.Start(start) ?? throw new InvalidOperationException("App did not start.");

        _window = WaitFor("the main window", () =>
        {
            if (_process.HasExited)
                throw new InvalidOperationException($"App exited during startup with code {_process.ExitCode}.");
            _process.Refresh();
            return _process.MainWindowHandle == 0 ? null : _automation.FromHandle(_process.MainWindowHandle);
        }, StartTimeout);
        WaitForText("Audiobook Studio", StartTimeout);

        // Proof the override took effect before any test interacts with the app.
        if (!File.Exists(Path.Combine(DataDir, "novel.db")))
            throw new InvalidOperationException("The app ignored AUDIONOVELIFY_DATA_DIR.");
    }

    /// <summary>Closes the app and starts it again on the same data directory.</summary>
    public void Restart()
    {
        Close();
        Start();
    }

    public void Close()
    {
        if (_process is null)
            return;
        if (!_process.HasExited)
        {
            _process.CloseMainWindow();
            if (!_process.WaitForExit(10_000))
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit();
            }
        }
        _process.Dispose();
        _process = null;
        _window = null;
    }

    // ----- UI -----

    /// <summary>
    /// Clicks the first enabled button labelled <paramref name="label"/>: by its accessible
    /// name, or (sidebar buttons without one) by the text block inside it.
    /// </summary>
    public void Click(string label) =>
        WaitFor($"button '{label}'", () =>
        {
            var button = Window.FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
                .FirstOrDefault(b => b.IsEnabled
                    && (b.Properties.Name.ValueOrDefault == label
                        || b.FindFirstDescendant(cf => cf.ByControlType(ControlType.Text).And(cf.ByName(label))) is not null));
            button?.Patterns.Invoke.Pattern.Invoke();
            return button;
        });

    public void WaitForText(string text, TimeSpan? timeout = null) =>
        WaitFor($"text '{text}'", () => FindText(name => name == text || IsTruncationOf(name, text)), timeout);

    public void WaitForTextContaining(string fragment) =>
        WaitFor($"text containing '{fragment}'", () => FindText(name => name.Contains(fragment)));

    private AutomationElement? FindText(Func<string, bool> matches) =>
        Window.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
            .FirstOrDefault(t => matches(t.Properties.Name.ValueOrDefault ?? ""));

    // Uno cuts a TextBlock's accessible name off at about 100 characters.
    private static bool IsTruncationOf(string name, string text) =>
        name.Length >= 90 && text.StartsWith(name, StringComparison.Ordinal);

    /// <summary>The first text box on screen (in a dialog or page, in tree order).</summary>
    private AutomationElement FirstEdit() =>
        WaitFor("a text box", () => Window.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit)));

    /// <summary>
    /// Sets the first text box through the UIA Value pattern, which raises TextChanged like
    /// typing does, without taking keyboard focus from whatever else is on the desktop.
    /// </summary>
    public void SetText(string value) => FirstEdit().Patterns.Value.Pattern.SetValue(value);

    public string ReadText() => FirstEdit().Patterns.Value.Pattern.Value.Value;

    private AutomationElement Window => _window ?? throw new InvalidOperationException("App is not running.");

    private T WaitFor<T>(string what, Func<T?> probe, TimeSpan? timeout = null) where T : class
    {
        var clock = Stopwatch.StartNew();
        Exception? last = null;
        while (clock.Elapsed < (timeout ?? Timeout))
        {
            try
            {
                if (probe() is { } found)
                    return found;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException
                or FlaUI.Core.Exceptions.ElementNotAvailableException
                or TimeoutException) // FlaUI's "UIA Timeout": the app was too busy to answer
            {
                // The tree is unavailable during startup and changes while the app works; retry.
                last = ex;
            }
            Thread.Sleep(250);
        }
        throw new TimeoutException($"Timed out waiting for {what}. On screen: {ScreenText()}", last);
    }

    private string ScreenText()
    {
        try
        {
            return _window is null ? "(no window)" : string.Join(" | ", _window
                .FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
                .Select(t => t.Properties.Name.ValueOrDefault));
        }
        catch (Exception ex)
        {
            return $"(unreadable: {ex.Message})";
        }
    }

    // ----- Data -----

    public IReadOnlyList<string> Query(string sql)
    {
        using var db = OpenDb();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
            values.Add(Convert.ToString(reader.GetValue(0))!);
        return values;
    }

    public void Execute(string sql, string value)
    {
        using var db = OpenDb();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    private SqliteConnection OpenDb()
    {
        var db = new SqliteConnection($"Data Source={Path.Combine(DataDir, "novel.db")};Pooling=False");
        db.Open();
        return db;
    }

    private static string AppExePath()
    {
        // tests/AudioNovelify.UiTests/bin/<Configuration>/<tfm>/ -> repository root
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var configuration = output.Parent!.Name;
        var root = output.Parent.Parent!.Parent!.Parent!.Parent!.FullName;
        var exe = Path.Combine(root, "src", "AudioNovelify.Uno", "bin", configuration, "net10.0-desktop", "AudioNovelify.Uno.exe");
        return File.Exists(exe) ? exe : throw new FileNotFoundException("Build AudioNovelify.Uno first.", exe);
    }

    public void Dispose()
    {
        try
        {
            Close();
        }
        finally
        {
            _automation.Dispose();
            Providers.Dispose();
            try
            {
                Directory.Delete(DataDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"Could not delete '{DataDir}': {ex.Message}");
            }
        }
    }
}
