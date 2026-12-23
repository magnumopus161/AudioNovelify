using System.Diagnostics;
using System.Security;
using System.Text;

namespace AudioNovelify.Gateway;

/// <summary>
/// Unified LLM client supporting OpenAI-compatible HTTP endpoints and authenticated local agent CLIs
/// (<c>codex</c>, <c>opencode</c>, <c>agy</c>, and <c>claude</c>).
/// </summary>
public sealed class LlmGateway : ILlmCompletionClient
{
    private const int InlineArgCharLimit = 6000;

    private readonly Func<LlmProviderSettings> _getSettings;
    private readonly OpenAiCompatibleLlmClient _openAiClient;
    private readonly HttpClient _http;
    private readonly CliProcessRunner _processRunner;
    private readonly bool _useCustomProcessRunner;
    private readonly Func<LlmProviderKind, string?, string?> _executableResolver;
    private readonly Func<string, IReadOnlyList<string>, CancellationToken, Task<int>> _interactiveRunner;
    private readonly bool _useCustomInteractiveRunner;
    private readonly Func<string, string?> _toolResolver;
    private readonly string? _appDataDir;
    private readonly Func<string, bool> _directoryWritableChecker;

    /// <summary>
    /// Creates an <see cref="LlmGateway"/> backed by real HTTP requests and OS process execution.
    /// </summary>
    public LlmGateway(HttpClient http, Func<LlmProviderSettings> getSettings, string? appDataDir = null)
        : this(http, getSettings, null, null, null, null, appDataDir, null)
    {
    }

    /// <summary>
    /// Creates an <see cref="LlmGateway"/> with optional test delegates for CLI process execution and path discovery.
    /// </summary>
    public LlmGateway(
        HttpClient http,
        Func<LlmProviderSettings> getSettings,
        CliProcessRunner? processRunner,
        Func<LlmProviderKind, string?, string?>? executableResolver = null,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<int>>? interactiveRunner = null,
        Func<string, string?>? toolResolver = null,
        string? appDataDir = null,
        Func<string, bool>? directoryWritableChecker = null)
    {
        _http = http;
        _getSettings = getSettings;
        _openAiClient = new OpenAiCompatibleLlmClient(http, getSettings);
        _useCustomProcessRunner = processRunner is not null;
        _processRunner = processRunner ?? ((exe, args, stdin, ct) => RunProcessAsync(exe, args, stdin, null, ct));
        _appDataDir = appDataDir;
        _directoryWritableChecker = directoryWritableChecker ?? IsDirectoryWritable;
        _executableResolver = executableResolver ?? ((provider, customPath) => ResolveExecutable(provider, customPath, _appDataDir));
        _useCustomInteractiveRunner = interactiveRunner is not null;
        _interactiveRunner = interactiveRunner ?? ((exe, args, ct) => RunInteractiveProcessAsync(exe, args, null, ct));
        _toolResolver = toolResolver ?? ResolveToolExecutable;
    }

    /// <summary>Provider, endpoint and model currently configured; part of annotation cache keys.</summary>
    public string ModelIdentity
    {
        get
        {
            var s = _getSettings();
            return $"{s.Provider}|{s.BaseUrl}|{s.Model}";
        }
    }

    /// <inheritdoc />
    public Task<string> CompleteAsync(
        string systemPrompt,
        string userPrompt,
        double temperature = 0.7,
        CancellationToken ct = default)
    {
        var settings = _getSettings();
        return settings.Provider switch
        {
            LlmProviderKind.CodexCli => CompleteCodexAsync(settings, systemPrompt, userPrompt, ct),
            LlmProviderKind.OpenCodeCli => CompleteOpenCodeAsync(settings, systemPrompt, userPrompt, ct),
            LlmProviderKind.AntigravityCli => CompleteAntigravityAsync(settings, systemPrompt, userPrompt, ct),
            LlmProviderKind.ClaudeCli => CompleteClaudeAsync(settings, systemPrompt, userPrompt, ct),
            _ => _openAiClient.CompleteAsync(systemPrompt, userPrompt, temperature, ct),
        };
    }

    /// <summary>
    /// Discovers available model identifiers from the configured HTTP endpoint or CLI tool.
    /// </summary>
    public async Task<ModelDiscoveryResult> ListModelsAsync(
        LlmProviderSettings? overrideSettings = null,
        CancellationToken ct = default)
    {
        var settings = overrideSettings ?? _getSettings();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(15));

        try
        {
            return settings.Provider switch
            {
                LlmProviderKind.CodexCli => await ListCodexModelsAsync(settings, linked.Token),
                LlmProviderKind.OpenCodeCli => await ListOpenCodeModelsAsync(settings, linked.Token),
                LlmProviderKind.AntigravityCli => await ListAntigravityModelsAsync(settings, linked.Token),
                LlmProviderKind.ClaudeCli => await ListClaudeModelsAsync(settings, linked.Token),
                _ => await ListOpenAiModelsAsync(settings, linked.Token),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            Trace.TraceWarning($"LLM model discovery timed out ({settings.Provider}): {ex.Message}");
            return new ModelDiscoveryResult([], "Model discovery timed out.");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"LLM model discovery failed ({settings.Provider}): {ex.Message}");
            return new ModelDiscoveryResult([], ex.Message);
        }
    }

    /// <summary>
    /// Checks CLI installation and authentication state (or HTTP reachability for manual OpenAI endpoints).
    /// </summary>
    public async Task<LlmAuthStatus> CheckStatusAsync(
        LlmProviderSettings? overrideSettings = null,
        CancellationToken ct = default)
    {
        var settings = overrideSettings ?? _getSettings();
        return settings.Provider switch
        {
            LlmProviderKind.CodexCli => await CheckCodexStatusAsync(settings, ct),
            LlmProviderKind.OpenCodeCli => await CheckOpenCodeStatusAsync(settings, ct),
            LlmProviderKind.AntigravityCli => await CheckAntigravityStatusAsync(settings, ct),
            LlmProviderKind.ClaudeCli => await CheckClaudeStatusAsync(settings, ct),
            _ => await CheckOpenAiStatusAsync(settings, ct),
        };
    }

    /// <summary>
    /// Launches the provider's official interactive login flow and returns the refreshed authentication status.
    /// </summary>
    public async Task<LlmAuthStatus> LoginAsync(
        LlmProviderSettings? overrideSettings = null,
        CancellationToken ct = default)
    {
        var settings = overrideSettings ?? _getSettings();
        if (!LlmProviderSettings.IsCliProvider(settings.Provider))
            return await CheckStatusAsync(settings, ct);

        var exe = _executableResolver(settings.Provider, settings.CliExecutablePath);
        if (exe is null)
            return await CheckStatusAsync(settings, ct);

        IReadOnlyList<string> args = settings.Provider switch
        {
            LlmProviderKind.CodexCli => ["login"],
            LlmProviderKind.OpenCodeCli => ["auth", "login", "--standalone"],
            LlmProviderKind.AntigravityCli => [],
            LlmProviderKind.ClaudeCli => ["auth", "login"],
            _ => [],
        };

        var envOverrides = settings.Provider == LlmProviderKind.CodexCli
            ? BuildCodexEnvironment(forLogin: true)
            : null;

        await RunInteractiveAsync(exe, args, envOverrides, ct);
        return await CheckStatusAsync(settings, ct);
    }

    /// <summary>
    /// Installs the selected provider's official CLI tool and returns updated detection and auth status.
    /// </summary>
    public async Task<LlmCliInstallResult> InstallCliAsync(
        LlmProviderSettings? overrideSettings = null,
        CancellationToken ct = default)
    {
        var settings = overrideSettings ?? _getSettings();
        if (!LlmProviderSettings.IsCliProvider(settings.Provider))
        {
            var manualStatus = await CheckStatusAsync(settings, ct);
            return new LlmCliInstallResult(
                Succeeded: false,
                Summary: "Manual OpenAI-compatible endpoints do not require a CLI installation.",
                Status: manualStatus);
        }

        var (installExe, installArgs, missingToolError) = ResolveInstallCommand(settings.Provider);
        if (installExe is null)
        {
            var currentStatus = await CheckStatusAsync(settings, ct);
            return new LlmCliInstallResult(
                Succeeded: false,
                Summary: missingToolError ?? $"No compatible installer tool was found for {LlmProviderSettings.DisplayName(settings.Provider)}.",
                Status: currentStatus);
        }

        var result = await RunHeadlessAsync(installExe, installArgs, null, null, ct);
        var status = await CheckStatusAsync(settings, ct);

        if (result.ExitCode != 0)
        {
            var detail = ExtractCliErrorDetail(result.StdErr, result.StdOut);
            return new LlmCliInstallResult(
                Succeeded: false,
                Summary: $"Install failed (exit {result.ExitCode}): {detail}",
                Status: status);
        }

        if (status.CliFound)
        {
            return new LlmCliInstallResult(
                Succeeded: true,
                Summary: $"Installed {LlmProviderSettings.DisplayName(settings.Provider)} at '{status.ExecutablePath}'. {status.Summary}",
                Status: status);
        }

        return new LlmCliInstallResult(
            Succeeded: false,
            Summary: $"Installer completed, but {LlmProviderSettings.DisplayName(settings.Provider)} was not detected yet. Browse to its path or click Check Status.",
            Status: status);
    }

    /// <summary>
    /// Logs out cached credentials when supported by the provider and returns the updated authentication status.
    /// </summary>
    public async Task<LlmAuthStatus> LogoutAsync(
        LlmProviderSettings? overrideSettings = null,
        CancellationToken ct = default)
    {
        var settings = overrideSettings ?? _getSettings();
        switch (settings.Provider)
        {
            case LlmProviderKind.CodexCli:
            {
                var exe = _executableResolver(settings.Provider, settings.CliExecutablePath);
                if (exe is not null)
                    await RunHeadlessAsync(exe, ["logout"], null, BuildCodexEnvironment(), ct);
                return await CheckStatusAsync(settings, ct);
            }
            case LlmProviderKind.ClaudeCli:
            {
                var exe = _executableResolver(settings.Provider, settings.CliExecutablePath);
                if (exe is not null)
                    await RunHeadlessAsync(exe, ["auth", "logout"], null, null, ct);
                return await CheckStatusAsync(settings, ct);
            }
            case LlmProviderKind.OpenCodeCli:
            {
                var exe = _executableResolver(settings.Provider, settings.CliExecutablePath);
                if (exe is not null)
                    await RunInteractiveAsync(exe, ["auth", "logout", "--standalone"], null, ct);
                return await CheckStatusAsync(settings, ct);
            }
            case LlmProviderKind.AntigravityCli:
            {
                var exe = _executableResolver(settings.Provider, settings.CliExecutablePath);
                return new LlmAuthStatus(
                    CliFound: exe is not null,
                    IsAuthenticated: false,
                    Summary: "Antigravity credentials live in your OS keyring / GEMINI_API_KEY and must be cleared there.",
                    ExecutablePath: exe,
                    SupportsLogout: false);
            }
            default:
                return new LlmAuthStatus(
                    CliFound: true,
                    IsAuthenticated: false,
                    Summary: "Manual endpoint credentials are managed via the LLM API Key field.",
                    SupportsLogout: false);
        }
    }

    /// <summary>
    /// Searches an optional custom path, <c>PATH</c>, and common install locations for the provider's CLI executable.
    /// </summary>
    public static string? ResolveExecutable(LlmProviderKind provider, string? customPath = null) =>
        ResolveExecutable(provider, customPath, appDataDir: null);

    /// <summary>
    /// Searches an optional custom path, app-local CLI tools directory, <c>PATH</c>, and common install locations.
    /// </summary>
    public static string? ResolveExecutable(LlmProviderKind provider, string? customPath, string? appDataDir)
    {
        if (!LlmProviderSettings.IsCliProvider(provider))
            return null;

        if (!string.IsNullOrWhiteSpace(customPath))
        {
            var trimmed = customPath.Trim().Trim('"');
            if (File.Exists(trimmed))
                return trimmed;
        }

        var names = GetCandidateExecutableNames(provider);
        foreach (var dir in GetSearchDirectories(appDataDir))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Verifies that files can be created inside <paramref name="directoryPath"/>.
    /// </summary>
    public static bool IsDirectoryWritable(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return false;

        try
        {
            Directory.CreateDirectory(directoryPath);
            var probePath = Path.Combine(directoryPath, $".write-probe-{Guid.NewGuid():N}.tmp");
            using (new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceInformation($"Directory '{directoryPath}' is not writable: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Resolves an app-local writable <c>CODEX_HOME</c> directory when <c>~/.codex</c> cannot be written.
    /// </summary>
    public string? ResolveCodexHome(bool forLogin = false)
    {
        var defaultCodexHome = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".codex");
        if (_directoryWritableChecker(defaultCodexHome))
            return null;

        if (string.IsNullOrWhiteSpace(_appDataDir))
            return null;

        var appLocalCodexHome = Path.Combine(_appDataDir, "cli-tools", "codex-home");
        var hasAppLocalAuth = File.Exists(Path.Combine(appLocalCodexHome, "auth.json"));
        var hasDefaultAuth = File.Exists(Path.Combine(defaultCodexHome, "auth.json"));
        if (!forLogin && !hasAppLocalAuth && hasDefaultAuth)
            return null;

        try
        {
            Directory.CreateDirectory(appLocalCodexHome);
            return appLocalCodexHome;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceWarning($"Unable to prepare app-local CODEX_HOME '{appLocalCodexHome}': {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Builds a Windows <c>cmd.exe /c</c> command string with optional scoped environment variables.
    /// </summary>
    public static string BuildWindowsCmdCommandLine(
        string executablePath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environmentOverrides = null)
    {
        var sb = new StringBuilder();
        if (environmentOverrides is { Count: > 0 })
        {
            foreach (var kv in environmentOverrides)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                    continue;

                var sanitizedKey = kv.Key.Trim().Replace("\"", string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);
                var sanitizedVal = (kv.Value ?? string.Empty).Replace("\"", string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);
                sb.Append($"set \"{sanitizedKey}={sanitizedVal}\" && ");
            }
        }

        sb.Append(BuildCmdCommandLine(executablePath, arguments));
        return sb.ToString();
    }

    private IReadOnlyDictionary<string, string>? BuildCodexEnvironment(bool forLogin = false)
    {
        var codexHome = ResolveCodexHome(forLogin);
        return codexHome is null
            ? null
            : new Dictionary<string, string> { ["CODEX_HOME"] = codexHome };
    }

    private Task<CliProcessResult> RunHeadlessAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string? standardInput,
        IReadOnlyDictionary<string, string>? environmentOverrides,
        CancellationToken ct) =>
        _useCustomProcessRunner
            ? _processRunner(executablePath, arguments, standardInput, ct)
            : RunProcessAsync(executablePath, arguments, standardInput, environmentOverrides, ct);

    private Task<int> RunInteractiveAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environmentOverrides,
        CancellationToken ct) =>
        _useCustomInteractiveRunner
            ? _interactiveRunner(executablePath, arguments, ct)
            : RunInteractiveProcessAsync(executablePath, arguments, environmentOverrides, ct);

    private async Task<ModelDiscoveryResult> ListOpenAiModelsAsync(LlmProviderSettings settings, CancellationToken ct)
    {
        var baseUrl = settings.BaseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new ModelDiscoveryResult([], "Configure a valid HTTP/HTTPS Base URL first.");
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/models");
        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
            req.Headers.Add("Authorization", "Bearer " + settings.ApiKey.Trim());

        using var res = await _http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
            return new ModelDiscoveryResult([], $"HTTP {(int)res.StatusCode} ({res.ReasonPhrase})");

        var body = await res.Content.ReadAsStringAsync(ct);
        var models = LlmJsonHelper.ParseOpenAiModelsJson(body)
            .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return models.Count > 0
            ? new ModelDiscoveryResult(models)
            : new ModelDiscoveryResult([], "No models returned by endpoint.");
    }

    private async Task<ModelDiscoveryResult> ListCodexModelsAsync(LlmProviderSettings settings, CancellationToken ct)
    {
        var exe = _executableResolver(LlmProviderKind.CodexCli, settings.CliExecutablePath);
        if (exe is null)
            return new ModelDiscoveryResult([], "Codex CLI not found.");

        var codexHome = ResolveCodexHome();
        var env = codexHome is null ? null : new Dictionary<string, string> { ["CODEX_HOME"] = codexHome };
        var result = await RunHeadlessAsync(exe, ["debug", "models"], null, env, ct);
        if (result.ExitCode == 0)
        {
            var liveModels = LlmJsonHelper.ParseCodexModelsJson(result.StdOut);
            if (liveModels.Count > 0)
                return new ModelDiscoveryResult(liveModels);
        }

        var cacheCandidates = new List<string>();
        if (codexHome is not null)
            cacheCandidates.Add(Path.Combine(codexHome, "models_cache.json"));

        var defaultCache = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".codex",
            "models_cache.json");
        if (!cacheCandidates.Contains(defaultCache, StringComparer.OrdinalIgnoreCase))
            cacheCandidates.Add(defaultCache);

        foreach (var cachePath in cacheCandidates)
        {
            if (!File.Exists(cachePath))
                continue;

            try
            {
                var cacheJson = await File.ReadAllTextAsync(cachePath, ct);
                var cachedModels = LlmJsonHelper.ParseCodexModelsJson(cacheJson);
                if (cachedModels.Count > 0)
                    return new ModelDiscoveryResult(cachedModels);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                Trace.TraceInformation($"Unable to read Codex models cache '{cachePath}': {ex.Message}");
            }
        }

        return new ModelDiscoveryResult(
            [],
            result.ExitCode != 0
                ? ExtractCliErrorDetail(result.StdErr, result.StdOut)
                : "No Codex models returned.");
    }

    private async Task<ModelDiscoveryResult> ListOpenCodeModelsAsync(LlmProviderSettings settings, CancellationToken ct)
    {
        var exe = _executableResolver(LlmProviderKind.OpenCodeCli, settings.CliExecutablePath);
        if (exe is null)
            return new ModelDiscoveryResult([], "OpenCode CLI not found.");

        var result = await RunHeadlessAsync(exe, ["models", "--standalone"], null, null, ct);
        if (result.ExitCode != 0)
            return new ModelDiscoveryResult([], ExtractCliErrorDetail(result.StdErr, result.StdOut));

        var models = LlmJsonHelper.ParseCliModelsOutput(result.StdOut);
        return models.Count > 0
            ? new ModelDiscoveryResult(models)
            : new ModelDiscoveryResult([], "No OpenCode models returned.");
    }

    private async Task<ModelDiscoveryResult> ListAntigravityModelsAsync(LlmProviderSettings settings, CancellationToken ct)
    {
        var exe = _executableResolver(LlmProviderKind.AntigravityCli, settings.CliExecutablePath);
        if (exe is null)
            return new ModelDiscoveryResult([], "Antigravity CLI (agy) not found.");

        var result = await RunHeadlessAsync(exe, ["models"], null, null, ct);
        if (result.ExitCode != 0)
            return new ModelDiscoveryResult([], ExtractCliErrorDetail(result.StdErr, result.StdOut));

        var models = LlmJsonHelper.ParseCliModelsOutput(result.StdOut);
        return models.Count > 0
            ? new ModelDiscoveryResult(models)
            : new ModelDiscoveryResult([], "No Antigravity models returned.");
    }

    // Claude Code has no model-listing command. The catalog comes back from the same "initialize"
    // control request the Agent SDK uses, which makes no model call and costs nothing.
    private async Task<ModelDiscoveryResult> ListClaudeModelsAsync(LlmProviderSettings settings, CancellationToken ct)
    {
        var exe = _executableResolver(LlmProviderKind.ClaudeCli, settings.CliExecutablePath);
        if (exe is null)
            return new ModelDiscoveryResult([], "Claude Code CLI not found.");

        string[] args =
        [
            "-p",
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--verbose",
            "--safe-mode",
            "--no-session-persistence",
            "--tools", "",
        ];
        const string request = """{"type":"control_request","request_id":"models","request":{"subtype":"initialize"}}""";
        var result = await RunHeadlessAsync(exe, args, request + "\n", null, ct);

        var models = LlmJsonHelper.ParseClaudeModels(result.StdOut);
        if (models.Count > 0)
            return new ModelDiscoveryResult(models);

        return new ModelDiscoveryResult(
            [],
            result.ExitCode != 0 ? ExtractCliErrorDetail(result.StdErr, string.Empty) : "No Claude models returned.");
    }

    private async Task<string> CompleteClaudeAsync(
        LlmProviderSettings settings,
        string systemPrompt,
        string userPrompt,
        CancellationToken ct)
    {
        var exe = RequireExecutable(LlmProviderKind.ClaudeCli, settings.CliExecutablePath, "npm i -g @anthropic-ai/claude-code");
        // --safe-mode keeps the user's hooks, plugins and CLAUDE.md out of the output,
        // and --tools "" makes this a plain text completion with no file or shell access.
        var args = new List<string>
        {
            "-p",
            "--output-format", "json",
            "--safe-mode",
            "--no-session-persistence",
            "--system-prompt", "You process text for an audiobook app. Follow the instructions and output only what they ask for.",
            "--tools", "",
        };

        if (!string.IsNullOrWhiteSpace(settings.Model))
        {
            args.Add("--model");
            args.Add(settings.Model.Trim());
        }

        var result = await RunHeadlessAsync(exe, args, CombinePrompts(systemPrompt, userPrompt), null, ct);
        if (result.ExitCode != 0)
        {
            var detail = ExtractCliErrorDetail(result.StdErr, result.StdOut);
            throw new InvalidOperationException($"Claude Code CLI failed (exit {result.ExitCode}): {detail}");
        }

        return LlmJsonHelper.ParseClaudeJsonOutput(result.StdOut);
    }

    private async Task<LlmAuthStatus> CheckClaudeStatusAsync(LlmProviderSettings settings, CancellationToken ct)
    {
        var exe = _executableResolver(LlmProviderKind.ClaudeCli, settings.CliExecutablePath);
        if (exe is null)
        {
            return new LlmAuthStatus(
                CliFound: false,
                IsAuthenticated: false,
                Summary: "Claude Code CLI not found. Click Install Claude Code CLI below.");
        }

        try
        {
            var result = await RunHeadlessAsync(exe, ["auth", "status"], null, null, ct);
            // The status payload carries account details, so report only the signed-in state.
            var signedIn = result.ExitCode == 0;
            return new LlmAuthStatus(
                CliFound: true,
                IsAuthenticated: signedIn,
                Summary: signedIn ? "Logged in to Claude Code" : "Not signed in. Click Login to authenticate.",
                ExecutablePath: exe);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new LlmAuthStatus(
                CliFound: true,
                IsAuthenticated: false,
                Summary: $"Unable to query Claude status ({ex.Message}).",
                ExecutablePath: exe);
        }
    }

    private async Task<string> CompleteCodexAsync(
        LlmProviderSettings settings,
        string systemPrompt,
        string userPrompt,
        CancellationToken ct)
    {
        var exe = RequireExecutable(LlmProviderKind.CodexCli, settings.CliExecutablePath, "npm i -g @openai/codex");
        var tempDir = Path.GetTempPath();
        if (!_directoryWritableChecker(tempDir) && TryPrepareAppLocalDirs(out _, out var appTmpDir))
            tempDir = appTmpDir;

        var outputPath = Path.Combine(tempDir, $"audionovelify-codex-{Guid.NewGuid():N}.txt");
        try
        {
            var args = new List<string>
            {
                "exec",
                "--skip-git-repo-check",
                "--ephemeral",
                "--sandbox",
                "read-only",
                "--color",
                "never",
                "-o",
                outputPath,
            };

            if (!string.IsNullOrWhiteSpace(settings.Model))
            {
                args.Add("-m");
                args.Add(settings.Model.Trim());
            }

            args.Add("-");
            var combinedPrompt = CombinePrompts(systemPrompt, userPrompt);
            var result = await RunHeadlessAsync(exe, args, combinedPrompt, BuildCodexEnvironment(), ct);

            if (result.ExitCode != 0)
            {
                var detail = ExtractCliErrorDetail(result.StdErr, result.StdOut);
                throw new InvalidOperationException(
                    $"Codex CLI failed (exit {result.ExitCode}): {detail}");
            }

            if (File.Exists(outputPath))
            {
                var fileText = (await File.ReadAllTextAsync(outputPath, ct)).Trim();
                if (fileText.Length > 0)
                    return fileText;
            }

            return result.StdOut.Trim();
        }
        finally
        {
            if (File.Exists(outputPath))
            {
                try
                {
                    File.Delete(outputPath);
                }
                catch (IOException ex)
                {
                    Trace.TraceInformation($"Unable to delete Codex temp output '{outputPath}': {ex.Message}");
                }
            }
        }
    }

    private async Task<string> CompleteOpenCodeAsync(
        LlmProviderSettings settings,
        string systemPrompt,
        string userPrompt,
        CancellationToken ct)
    {
        var exe = RequireExecutable(LlmProviderKind.OpenCodeCli, settings.CliExecutablePath, "opencode.ai");
        var args = new List<string>
        {
            "run",
            "--standalone",
            "--archived",
            "--format",
            "json",
        };

        if (!string.IsNullOrWhiteSpace(settings.Model))
        {
            args.Add("-m");
            args.Add(settings.Model.Trim());
        }

        var combinedPrompt = CombinePrompts(systemPrompt, userPrompt);
        var result = await RunHeadlessAsync(exe, args, combinedPrompt, null, ct);

        // Check the exit code BEFORE parsing stdout, like the Codex and Antigravity paths,
        // so a CLI failure is not masked by partial or unparseable output.
        if (result.ExitCode != 0)
        {
            // With --format json the reason arrives as an "error" event on stdout, after the step events.
            var detail = LlmJsonHelper.FindOpenCodeError(result.StdOut)
                ?? ExtractCliErrorDetail(result.StdErr, result.StdOut);
            throw new InvalidOperationException(
                $"OpenCode CLI failed (exit {result.ExitCode}): {detail}");
        }

        return LlmJsonHelper.ParseOpenCodeJsonlOutput(result.StdOut, result.StdErr);
    }

    private async Task<string> CompleteAntigravityAsync(
        LlmProviderSettings settings,
        string systemPrompt,
        string userPrompt,
        CancellationToken ct)
    {
        var exe = RequireExecutable(LlmProviderKind.AntigravityCli, settings.CliExecutablePath, "antigravity.google");
        var combinedPrompt = CombinePrompts(systemPrompt, userPrompt);

        List<string> args;
        string? stdinPrompt;
        if (combinedPrompt.Length <= InlineArgCharLimit)
        {
            args = ["-p", combinedPrompt, "--output-format", "json", "--disable-slash-commands"];
            stdinPrompt = null;
        }
        else
        {
            args =
            [
                "-p",
                "Follow all instructions provided on stdin and output only the requested JSON.",
                "--output-format",
                "json",
                "--disable-slash-commands",
            ];
            stdinPrompt = combinedPrompt;
        }

        if (!string.IsNullOrWhiteSpace(settings.Model))
        {
            args.Add("--model");
            args.Add(settings.Model.Trim());
        }

        var result = await RunHeadlessAsync(exe, args, stdinPrompt, null, ct);
        if (result.ExitCode != 0)
        {
            var detail = ExtractCliErrorDetail(result.StdErr, result.StdOut);
            throw new InvalidOperationException(
                $"Antigravity CLI failed (exit {result.ExitCode}): {detail}");
        }

        return LlmJsonHelper.ParseAntigravityJsonOutput(result.StdOut);
    }

    private string RequireExecutable(LlmProviderKind provider, string customPath, string installHint)
    {
        var exe = _executableResolver(provider, customPath);
        if (exe is not null)
            return exe;

        throw new InvalidOperationException(
            $"{LlmProviderSettings.DisplayName(provider)} was not found. Install it ({installHint}) or browse to its executable in Setup.");
    }

    private async Task<LlmAuthStatus> CheckOpenAiStatusAsync(LlmProviderSettings settings, CancellationToken ct)
    {
        var baseUrl = settings.BaseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new LlmAuthStatus(
                CliFound: true,
                IsAuthenticated: false,
                Summary: "Invalid LLM Base URL (must be http:// or https://).",
                SupportsLogout: false);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/models");
            if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                req.Headers.Add("Authorization", "Bearer " + settings.ApiKey.Trim());

            using var res = await _http.SendAsync(req, linked.Token);
            if (res.IsSuccessStatusCode)
            {
                return new LlmAuthStatus(
                    CliFound: true,
                    IsAuthenticated: true,
                    Summary: $"Connected to {baseUrl}",
                    SupportsLogout: false);
            }

            return new LlmAuthStatus(
                CliFound: true,
                IsAuthenticated: false,
                Summary: $"Endpoint returned HTTP {(int)res.StatusCode} ({res.ReasonPhrase}).",
                SupportsLogout: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new LlmAuthStatus(
                CliFound: true,
                IsAuthenticated: false,
                Summary: $"Endpoint unreachable ({ex.Message}).",
                SupportsLogout: false);
        }
    }

    private async Task<LlmAuthStatus> CheckCodexStatusAsync(LlmProviderSettings settings, CancellationToken ct)
    {
        var exe = _executableResolver(LlmProviderKind.CodexCli, settings.CliExecutablePath);
        if (exe is null)
        {
            return new LlmAuthStatus(
                CliFound: false,
                IsAuthenticated: false,
                Summary: "Codex CLI not found. Click Install Codex CLI below.",
                ExecutablePath: null,
                SupportsLogout: true);
        }

        try
        {
            var result = await RunHeadlessAsync(exe, ["login", "status"], null, BuildCodexEnvironment(), ct);
            var combined = CombineStreamText(result.StdOut, result.StdErr);
            var isAuthenticated = result.ExitCode == 0;
            var summary = ExtractCodexStatusLine(combined, isAuthenticated);
            return new LlmAuthStatus(
                CliFound: true,
                IsAuthenticated: isAuthenticated,
                Summary: summary,
                ExecutablePath: exe,
                SupportsLogout: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new LlmAuthStatus(
                CliFound: true,
                IsAuthenticated: false,
                Summary: $"Unable to query Codex status ({ex.Message}).",
                ExecutablePath: exe,
                SupportsLogout: true);
        }
    }

    private async Task<LlmAuthStatus> CheckOpenCodeStatusAsync(LlmProviderSettings settings, CancellationToken ct)
    {
        var exe = _executableResolver(LlmProviderKind.OpenCodeCli, settings.CliExecutablePath);
        if (exe is null)
        {
            return new LlmAuthStatus(
                CliFound: false,
                IsAuthenticated: false,
                Summary: "OpenCode CLI not found. Click Install OpenCode CLI below.",
                ExecutablePath: null,
                SupportsLogout: true);
        }

        try
        {
            var result = await RunHeadlessAsync(exe, ["auth", "list", "--standalone"], null, null, ct);
            if (result.ExitCode != 0)
            {
                var err = ExtractCliErrorDetail(result.StdErr, result.StdOut);
                return new LlmAuthStatus(
                    CliFound: true,
                    IsAuthenticated: false,
                    Summary: $"Unable to inspect OpenCode auth ({err}).",
                    ExecutablePath: exe,
                    SupportsLogout: true);
            }

            var credentialCount = CountOpenCodeStoredCredentials(result.StdOut);
            if (credentialCount > 0)
            {
                return new LlmAuthStatus(
                    CliFound: true,
                    IsAuthenticated: true,
                    Summary: $"Signed in ({credentialCount} credential(s) stored)",
                    ExecutablePath: exe,
                    SupportsLogout: true);
            }

            return new LlmAuthStatus(
                CliFound: true,
                IsAuthenticated: false,
                Summary: "Not signed in. Click Login to authenticate.",
                ExecutablePath: exe,
                SupportsLogout: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new LlmAuthStatus(
                CliFound: true,
                IsAuthenticated: false,
                Summary: $"Unable to query OpenCode status ({ex.Message}).",
                ExecutablePath: exe,
                SupportsLogout: true);
        }
    }

    private async Task<LlmAuthStatus> CheckAntigravityStatusAsync(LlmProviderSettings settings, CancellationToken ct)
    {
        var exe = _executableResolver(LlmProviderKind.AntigravityCli, settings.CliExecutablePath);
        if (exe is null)
        {
            return new LlmAuthStatus(
                CliFound: false,
                IsAuthenticated: false,
                Summary: "Antigravity CLI (agy) not found. Click Install Antigravity CLI below.",
                ExecutablePath: null,
                SupportsLogout: false);
        }

        try
        {
            var result = await _processRunner(exe, ["--version"], null, ct);
            var hasApiKey = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY"));
            var agyConfigDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".gemini",
                "antigravity-cli");
            var hasConfigDir = Directory.Exists(agyConfigDir);

            if (result.ExitCode == 0 && (hasApiKey || hasConfigDir))
            {
                var version = FirstMeaningfulLine(CombineStreamText(result.StdOut, result.StdErr));
                var suffix = hasApiKey ? "GEMINI_API_KEY configured" : "local session/keyring configured";
                var summary = string.IsNullOrWhiteSpace(version)
                    ? $"Ready ({suffix})"
                    : $"{version} ({suffix})";
                return new LlmAuthStatus(
                    CliFound: true,
                    IsAuthenticated: true,
                    Summary: summary,
                    ExecutablePath: exe,
                    SupportsLogout: false);
            }

            return new LlmAuthStatus(
                CliFound: true,
                IsAuthenticated: false,
                Summary: "Antigravity CLI found; click Login to complete first-run Google OAuth.",
                ExecutablePath: exe,
                SupportsLogout: false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new LlmAuthStatus(
                CliFound: true,
                IsAuthenticated: false,
                Summary: $"Unable to check Antigravity CLI ({ex.Message}).",
                ExecutablePath: exe,
                SupportsLogout: false);
        }
    }

    private static int CountOpenCodeStoredCredentials(string stdout)
    {
        var count = 0;
        foreach (var rawLine in (stdout ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            var lower = line.ToLowerInvariant();
            if (lower.Contains("no credentials")
                || lower.Contains("not logged")
                || lower.StartsWith("provider ")
                || lower.All(c => c is '-' or '=' or ' '))
            {
                continue;
            }

            // Only count an explicit positive credential signal. Treating every
            // unrecognized line as a stored credential falsely reported "Signed in".
            if (lower.Contains("stored")
                || lower.Contains("logged in")
                || lower.Contains("authenticated")
                || lower.Contains("account"))
                count++;
        }

        return count;
    }

    private static string CombinePrompts(string systemPrompt, string userPrompt)
    {
        var sys = (systemPrompt ?? string.Empty).Trim();
        var usr = (userPrompt ?? string.Empty).Trim();
        if (sys.Length == 0)
            return usr;
        if (usr.Length == 0)
            return sys;
        return $"System Instructions:\n{sys}\n\nUser Input:\n{usr}";
    }

    private static string CombineStreamText(string stdout, string stderr)
    {
        var outTrim = (stdout ?? string.Empty).Trim();
        var errTrim = (stderr ?? string.Empty).Trim();
        if (outTrim.Length == 0)
            return errTrim;
        if (errTrim.Length == 0)
            return outTrim;
        return $"{outTrim}\n{errTrim}";
    }

    private (string? Executable, IReadOnlyList<string> Arguments, string? MissingToolError) ResolveInstallCommand(
        LlmProviderKind provider)
    {
        switch (provider)
        {
            case LlmProviderKind.AntigravityCli:
                if (OperatingSystem.IsWindows())
                {
                    var ps = _toolResolver("powershell")
                        ?? _toolResolver("pwsh")
                        ?? DefaultWindowsPowerShellPath();
                    if (ps is null)
                        return (null, [], "Windows PowerShell was not found to run the Antigravity installer.");

                    var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    var script = "irm https://antigravity.google/cli/install.ps1 | iex";
                    if (!_directoryWritableChecker(localAppData) && TryPrepareAppLocalDirs(out var cliToolsRoot, out var tmpDir))
                    {
                        var escapedLocal = EscapePowerShellSingleQuoted(cliToolsRoot);
                        var escapedTmp = EscapePowerShellSingleQuoted(tmpDir);
                        script =
                            $"$env:LOCALAPPDATA='{escapedLocal}'; $env:TEMP='{escapedTmp}'; $env:TMP='{escapedTmp}'; irm https://antigravity.google/cli/install.ps1 | iex";
                    }

                    return (ps, ["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", script], null);
                }

                var bashAgy = _toolResolver("bash") ?? (File.Exists("/bin/bash") ? "/bin/bash" : null);
                return bashAgy is not null
                    ? (bashAgy, ["-lc", "curl -fsSL https://antigravity.google/cli/install.sh | bash"], null)
                    : (null, [], "bash was not found to run the Antigravity installer.");

            case LlmProviderKind.ClaudeCli:
            {
                var npm = _toolResolver("npm");
                return npm is not null
                    ? (npm, BuildNpmGlobalInstallArgs("@anthropic-ai/claude-code"), null)
                    : (null, [], "npm was not found. Install Node.js (npm) first, then try again.");
            }

            case LlmProviderKind.CodexCli:
            {
                var npm = _toolResolver("npm");
                if (npm is not null)
                    return (npm, BuildNpmGlobalInstallArgs("@openai/codex"), null);

                var bun = _toolResolver("bun");
                if (bun is not null)
                    return (bun, ["install", "-g", "@openai/codex"], null);

                return (null, [], "Neither npm nor bun was found. Install Node.js (npm) first, then try again.");
            }

            case LlmProviderKind.OpenCodeCli:
            {
                var bun = _toolResolver("bun");
                if (bun is not null)
                    return (bun, ["install", "-g", "--trust", "@opencode/cli"], null);

                var npm = _toolResolver("npm");
                if (npm is not null)
                    return (npm, BuildNpmGlobalInstallArgs("@opencode/cli"), null);

                if (!OperatingSystem.IsWindows())
                {
                    var bashOc = _toolResolver("bash") ?? (File.Exists("/bin/bash") ? "/bin/bash" : null);
                    if (bashOc is not null)
                        return (bashOc, ["-lc", "curl -fsSL https://opencode.ai/v2/install | bash"], null);
                }

                return (null, [], "Neither bun nor npm was found. Install Bun or Node.js first, then try again.");
            }

            default:
                return (null, [], null);
        }
    }

    private IReadOnlyList<string> BuildNpmGlobalInstallArgs(string packageName)
    {
        var defaultNpmPrefix = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "npm");
        if (OperatingSystem.IsWindows()
            && !_directoryWritableChecker(defaultNpmPrefix)
            && !string.IsNullOrWhiteSpace(_appDataDir))
        {
            var npmPrefix = Path.Combine(_appDataDir, "cli-tools", "npm");
            var npmCache = Path.Combine(_appDataDir, "cli-tools", "npm-cache");
            return ["install", "-g", "--prefix", npmPrefix, "--cache", npmCache, packageName];
        }

        return ["install", "-g", packageName];
    }

    private bool TryPrepareAppLocalDirs(out string cliToolsRoot, out string tmpDir)
    {
        cliToolsRoot = string.Empty;
        tmpDir = string.Empty;
        if (string.IsNullOrWhiteSpace(_appDataDir))
            return false;

        try
        {
            cliToolsRoot = Path.Combine(_appDataDir, "cli-tools");
            tmpDir = Path.Combine(cliToolsRoot, "tmp");
            Directory.CreateDirectory(cliToolsRoot);
            Directory.CreateDirectory(tmpDir);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceWarning($"Unable to prepare app-local CLI tools directory under '{_appDataDir}': {ex.Message}");
            return false;
        }
    }

    private static string EscapePowerShellSingleQuoted(string value) =>
        value.Replace("'", "''");

    private static string ExtractCodexStatusLine(string combined, bool isAuthenticated)
    {
        var fallback = isAuthenticated
            ? "Logged in to Codex CLI"
            : "Not signed in. Click Login to authenticate.";

        var lines = (combined ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();

        if (lines.Count == 0)
            return fallback;

        var exactStatus = lines.FirstOrDefault(l =>
            l.StartsWith("Logged in", StringComparison.OrdinalIgnoreCase)
            || l.StartsWith("Not logged in", StringComparison.OrdinalIgnoreCase));
        if (exactStatus is not null)
            return exactStatus;

        var filtered = lines
            .Where(l => !IsCodexNoiseLine(l))
            .ToList();

        return filtered.Count > 0 ? filtered[^1] : fallback;
    }

    private static bool IsCodexNoiseLine(string line) =>
        line.StartsWith("WARNING:", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("Warning:", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("PATH aliases:", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("at path ", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("Caused by:", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("note:", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("Starting local login server", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("If your browser did not open", StringComparison.OrdinalIgnoreCase);

    private static string FirstMeaningfulLine(string text)
    {
        var lines = (text ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();

        if (lines.Count == 0)
            return string.Empty;

        var nonWarning = lines.FirstOrDefault(l =>
            !l.StartsWith("WARNING:", StringComparison.OrdinalIgnoreCase)
            && !l.StartsWith("Warning:", StringComparison.OrdinalIgnoreCase));

        return nonWarning ?? lines[0];
    }

    private static string ExtractCliErrorDetail(string stderr, string stdout)
    {
        var combined = CombineStreamText(stderr, stdout);
        if (string.IsNullOrWhiteSpace(combined))
            return "no error details returned.";

        var lines = combined
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !IsErrorNoiseLine(l))
            .ToList();

        if (lines.Count == 0)
            return TrimToMaxLength(FirstMeaningfulLine(combined), 260);

        var prioritized = lines
            .Where(IsHighSignalErrorLine)
            .Distinct(StringComparer.Ordinal)
            .Take(2)
            .ToList();

        var selected = prioritized.Count > 0
            ? prioritized
            : lines.Distinct(StringComparer.Ordinal).Take(2).ToList();

        return TrimToMaxLength(string.Join(" — ", selected), 260);
    }

    private static bool IsErrorNoiseLine(string line) =>
        line.StartsWith("+ CategoryInfo", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("+ FullyQualifiedErrorId", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("+ ~", StringComparison.Ordinal)
        || line.StartsWith("At line:", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("At char:", StringComparison.OrdinalIgnoreCase)
        || line.Count(char.IsLetterOrDigit) < 3;

    private static bool IsHighSignalErrorLine(string line) =>
        line.Contains("Fatal:", StringComparison.OrdinalIgnoreCase)
        || line.Contains("ERROR:", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Error details:", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Write Error:", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
        || line.Contains("permission denied", StringComparison.OrdinalIgnoreCase)
        || line.Contains("UnauthorizedAccess", StringComparison.OrdinalIgnoreCase)
        || line.Contains("EACCES", StringComparison.OrdinalIgnoreCase);

    private static string TrimToMaxLength(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..(maxLength - 3)] + "...";

    private static IReadOnlyList<string> GetCandidateExecutableNames(LlmProviderKind provider)
    {
        if (OperatingSystem.IsWindows())
        {
            return provider switch
            {
                LlmProviderKind.CodexCli => ["codex.exe", "codex.cmd", "codex.bat"],
                LlmProviderKind.OpenCodeCli => ["opencode.exe", "opencode.cmd", "opencode.bat"],
                LlmProviderKind.AntigravityCli => ["agy.exe", "agy.cmd", "agy.bat"],
                LlmProviderKind.ClaudeCli => ["claude.exe", "claude.cmd", "claude.bat"],
                _ => [],
            };
        }

        return provider switch
        {
            LlmProviderKind.CodexCli => ["codex"],
            LlmProviderKind.OpenCodeCli => ["opencode"],
            LlmProviderKind.AntigravityCli => ["agy"],
            LlmProviderKind.ClaudeCli => ["claude"],
            _ => [],
        };
    }

    private static IEnumerable<string> GetSearchDirectories(string? appDataDir = null)
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(appDataDir))
        {
            var appLocalDirs = new[]
            {
                Path.Combine(appDataDir, "cli-tools", "agy", "bin"),
                Path.Combine(appDataDir, "cli-tools", "npm"),
                Path.Combine(appDataDir, "cli-tools", "bun", "bin"),
            };

            foreach (var dir in appLocalDirs)
            {
                if (seen.Add(dir) && Directory.Exists(dir))
                    yield return dir;
            }
        }

        var pathSources = OperatingSystem.IsWindows()
            ? new[]
            {
                Environment.GetEnvironmentVariable("PATH") ?? string.Empty,
                TryReadEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
                TryReadEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
            }
            : new[]
            {
                Environment.GetEnvironmentVariable("PATH") ?? string.Empty,
            };

        foreach (var pathVar in pathSources)
        {
            foreach (var raw in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = raw.Trim().Trim('"');
                if (trimmed.Length > 0 && seen.Add(trimmed) && Directory.Exists(trimmed))
                    yield return trimmed;
            }
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var extraDirs = new[]
        {
            Path.Combine(localAppData, "agy", "bin"),
            Path.Combine(appData, "npm"),
            Path.Combine(userProfile, ".bun", "bin"),
            Path.Combine(userProfile, ".local", "bin"),
            Path.Combine(userProfile, ".opencode", "bin"),
            Path.Combine(localAppData, "pnpm"),
            Path.Combine(userProfile, ".cargo", "bin"),
            Path.Combine(localAppData, "Programs", "antigravity", "bin"),
            Path.Combine(localAppData, "Programs", "Antigravity IDE", "bin"),
        };

        foreach (var dir in extraDirs)
        {
            if (!string.IsNullOrWhiteSpace(dir) && seen.Add(dir) && Directory.Exists(dir))
                yield return dir;
        }
    }

    private static string TryReadEnvironmentVariable(string name, EnvironmentVariableTarget target)
    {
        try
        {
            return Environment.GetEnvironmentVariable(name, target) ?? string.Empty;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            Trace.TraceInformation($"Unable to read {target} environment variable '{name}': {ex.Message}");
            return string.Empty;
        }
    }

    private static string? ResolveToolExecutable(string toolBaseName)
    {
        var names = OperatingSystem.IsWindows()
            ? new[] { toolBaseName + ".exe", toolBaseName + ".cmd", toolBaseName + ".bat" }
            : new[] { toolBaseName };

        foreach (var dir in GetSearchDirectories())
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    private static string? DefaultWindowsPowerShellPath()
    {
        var candidate = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    private static async Task<CliProcessResult> RunProcessAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string? standardInput,
        IReadOnlyDictionary<string, string>? environmentOverrides,
        CancellationToken ct)
    {
        var startInfo = CreateStartInfo(executablePath, arguments, headless: true, environmentOverrides);
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException($"Failed to start process '{executablePath}'.");

        try
        {
            // Start draining stdout/stderr BEFORE writing stdin: a large prompt can fill
            // the OS stdin pipe buffer while the child is still writing output it never
            // gets to read, deadlocking both directions.
            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);

            var stdinTask = Task.CompletedTask;
            if (!string.IsNullOrEmpty(standardInput))
            {
                stdinTask = Task.Run(
                    async () =>
                    {
                        try
                        {
                            await process.StandardInput.WriteAsync(standardInput.AsMemory(), ct);
                        }
                        finally
                        {
                            process.StandardInput.Close();
                        }
                    },
                    CancellationToken.None);
            }
            else
            {
                process.StandardInput.Close();
            }

            await stdinTask;
            await process.WaitForExitAsync(ct);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            return new CliProcessResult(process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            throw;
        }
    }

    private static async Task<int> RunInteractiveProcessAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environmentOverrides,
        CancellationToken ct)
    {
        var startInfo = OperatingSystem.IsWindows()
            ? new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                Arguments = $"/d /s /c \"{BuildWindowsCmdCommandLine(executablePath, arguments, environmentOverrides)}\"",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Normal,
            }
            : CreateStartInfo(executablePath, arguments, headless: false, environmentOverrides);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException($"Failed to start interactive process '{executablePath}'.");

        try
        {
            await process.WaitForExitAsync(ct);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            throw;
        }
    }

    private static ProcessStartInfo CreateStartInfo(
        string executablePath,
        IReadOnlyList<string> arguments,
        bool headless,
        IReadOnlyDictionary<string, string>? environmentOverrides = null)
    {
        var isWindowsBatch = OperatingSystem.IsWindows()
            && (executablePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                || executablePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));

        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = headless,
            RedirectStandardInput = headless,
            RedirectStandardOutput = headless,
            RedirectStandardError = headless,
        };

        if (headless)
        {
            startInfo.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            startInfo.StandardOutputEncoding = Encoding.UTF8;
            startInfo.StandardErrorEncoding = Encoding.UTF8;
        }

        if (environmentOverrides is { Count: > 0 })
        {
            foreach (var kv in environmentOverrides)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                    startInfo.Environment[kv.Key] = kv.Value;
            }
        }

        if (isWindowsBatch)
        {
            startInfo.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            var innerCommand = BuildCmdCommandLine(executablePath, arguments);
            startInfo.Arguments = $"/d /s /c \"{innerCommand}\"";
        }
        else
        {
            startInfo.FileName = executablePath;
            foreach (var arg in arguments)
                startInfo.ArgumentList.Add(arg);
        }

        return startInfo;
    }

    private static string BuildCmdCommandLine(string executablePath, IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder();
        sb.Append(QuoteCmdToken(executablePath));
        foreach (var arg in arguments)
        {
            sb.Append(' ');
            sb.Append(QuoteCmdToken(arg.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ')));
        }

        return sb.ToString();
    }

    private static string QuoteCmdToken(string token) =>
        "\"" + token.Replace("\"", "\\\"") + "\"";

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Unable to kill CLI process tree: {ex.Message}");
        }
    }
}
