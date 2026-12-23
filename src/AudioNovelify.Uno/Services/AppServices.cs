using System.Runtime.ExceptionServices;
using System.Text.Json;
using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.SoundStage;
using AudioNovelify.Undo;
using AudioNovelify.UI;
using AudioNovelify.VisualExport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Uno.Services;

public sealed class AppServices : IAsyncDisposable
{
    public static AppServices Current { get; set; } = null!;

    private AppServices(
        ConfigurationStore config,
        IDbContextFactory<NovelDbContext> dbFactory,
        ProjectStore projects,
        JobStore jobs,
        HttpClient http,
        RenderQueue queue,
        UiProgress progress,
        TtsGateway tts,
        LlmGateway llm,
        LoraGateway lora,
        BatchRenderer renderer,
        AppHost host,
        string dataDir,
        string dbPath,
        string? storageWarning,
        string projectsDir,
        string wavDir,
        string designedVoicesDir,
        string datasetsDir,
        string bgmLibraryDir,
        string sceneImagesDir,
        AudioMixer mixer,
        FfmpegRunner ffmpeg,
        Func<string?> ffmpegPathResolver,
        EditorTakeService takes)
    {
        Config = config;
        DbFactory = dbFactory;
        Projects = projects;
        Jobs = jobs;
        Http = http;
        Queue = queue;
        Progress = progress;
        Tts = tts;
        Llm = llm;
        Lora = lora;
        Renderer = renderer;
        Host = host;
        DataDir = dataDir;
        DbPath = dbPath;
        StorageWarning = storageWarning;
        ProjectsDir = projectsDir;
        WavDir = wavDir;
        DesignedVoicesDir = designedVoicesDir;
        DatasetsDir = datasetsDir;
        BgmLibraryDir = bgmLibraryDir;
        SceneImagesDir = sceneImagesDir;
        Mixer = mixer;
        Ffmpeg = ffmpeg;
        ResolveFfmpegPath = ffmpegPathResolver;
        Takes = takes;
    }

    public ConfigurationStore Config { get; }
    public IDbContextFactory<NovelDbContext> DbFactory { get; }
    public ProjectStore Projects { get; }
    public JobStore Jobs { get; }
    public HttpClient Http { get; }
    public RenderQueue Queue { get; }
    public UiProgress Progress { get; }
    public TtsGateway Tts { get; }

    /// <summary>Editor undo/redo; app-lifetime because the redo stack lives in memory.</summary>
    public UndoRedoService Undo => _undo ??= new UndoRedoService(DbFactory);
    private UndoRedoService? _undo;

    // TTS gets its own client with no client-wide timeout: the resilient sender
    // times out each attempt, and the shared 30 s limit would cut it short.
    private HttpClient? TtsHttp { get; init; }
    public LlmGateway Llm { get; }
    public LoraGateway Lora { get; }
    public BatchRenderer Renderer { get; }
    public AppHost Host { get; }
    public string DataDir { get; }
    public string DbPath { get; }
    public string? StorageWarning { get; }
    public string ProjectsDir { get; }
    public string WavDir { get; }
    public string DesignedVoicesDir { get; }
    public string DatasetsDir { get; }

    /// <summary>Configurable BGM/mood asset library directory (SoundStage MoodLibrary).</summary>
    public string BgmLibraryDir { get; }

    /// <summary>Configurable scene-image folder for video export (manual-folder provider v1).</summary>
    public string SceneImagesDir { get; }

    /// <summary>Shared AudioMixer instance; degrades to voice-only when the library is empty.</summary>
    public AudioMixer Mixer { get; }

    /// <summary>Shared ffmpeg process runner with timeout support.</summary>
    public FfmpegRunner Ffmpeg { get; }

    /// <summary>
    /// Request timeout applied to the shared HttpClient (TTS/LLM/sidecar probes).
    /// Explicit so it never falls back to the 100-second HttpClient default.
    /// </summary>
    public static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Builds the app's shared HttpClient with an explicit request timeout.
    /// Internal + public so tests can verify the timeout via reflection without
    /// constructing the whole app. The client is shared by TtsGateway,
    /// LlmGateway and LoraGateway and disposed by AppServices.DisposeAsync.
    /// </summary>
    internal static HttpClient CreateSharedHttpClient()
    {
        return new HttpClient
        {
            Timeout = HttpTimeout,
        };
    }

    /// <summary>
    /// Take-history bridge (M1): records finished renders as content-hash-keyed
    /// takes and serves the editor's per-row A/B audition. Subscribed for the app
    /// lifetime; disposed with the app.
    /// </summary>
    public EditorTakeService Takes { get; }

    /// <summary>Resolves the configured ffmpeg executable path, or null to auto-detect on PATH.</summary>
    private Func<string?> ResolveFfmpegPath { get; }

    /// <summary>
    /// Locator honoring the user's configured ffmpeg path (Setup screen), falling
    /// back to PATH auto-detection. Used by the video-export command builder.
    /// </summary>
    public IFfmpegLocator FfmpegLocator => new ConfiguredFfmpegLocator(ResolveFfmpegPath);

    private sealed class ConfiguredFfmpegLocator(Func<string?> pathResolver) : IFfmpegLocator
    {
        public string? FindFfmpeg()
        {
            var configured = pathResolver();
            if (!string.IsNullOrWhiteSpace(configured))
                return configured.Trim();
            return new PathFfmpegLocator().FindFfmpeg();
        }
    }

    /// <summary>
    /// Loads (or creates) the mood/BGM library. A missing manifest yields an
    /// empty library (voice-only mixing), never a crash. An unreadable or
    /// licensing-invalid library degrades to voice-only with a logged warning.
    /// </summary>
    public MoodLibrary LoadMoodLibrary()
    {
        try
        {
            return MoodLibrary.Load(BgmLibraryDir);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            LogError($"BGM library load degraded to voice-only ('{BgmLibraryDir}'): {ex.Message}");
            System.Diagnostics.Trace.TraceWarning($"BGM library load failed: {ex.Message}");
            // Empty library in a scratch dir: resolves nothing, so mixing is voice-only.
            return MoodLibrary.Load(Path.Combine(Path.GetTempPath(), "AudioNovelify-bgm-empty"));
        }
    }

    public PronunciationDictionaryStore Pronunciations => new(Path.Combine(DataDir, "pronunciation"));

    public string ProjectWavDir(int projectId) => StoragePaths.ProjectWavDir(ProjectsDir, projectId);

    public string ProjectVoicesDir(int projectId) => StoragePaths.ProjectVoicesDir(ProjectsDir, projectId);

    public string ProjectExportsDir(int projectId) => StoragePaths.ProjectExportsDir(ProjectsDir, projectId);

    public void EnsureProjectDirs(int projectId)
    {
        Directory.CreateDirectory(ProjectWavDir(projectId));
        Directory.CreateDirectory(ProjectVoicesDir(projectId));
        Directory.CreateDirectory(ProjectExportsDir(projectId));
    }

    public void DeleteProjectDirs(int projectId)
    {
        var dir = StoragePaths.ProjectRootDir(ProjectsDir, projectId);
        if (!Directory.Exists(dir))
            return;

        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Failed to delete project directory '{dir}': {ex.Message}");
        }
    }

    public void ClearProjectWavs(int projectId)
    {
        var dir = ProjectWavDir(projectId);
        if (!Directory.Exists(dir))
            return;

        foreach (var file in Directory.EnumerateFiles(dir, "chunk_*.wav"))
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Failed to delete WAV file '{file}': {ex.Message}");
            }
        }
    }

    public static AppServices Create()
    {
        var storage = InitializeStorageOrFallback();

        var projectsDir = Path.Combine(storage.DataDir, "projects");
        var wavDir = Path.Combine(storage.DataDir, "wav");
        var designedVoicesDir = Path.Combine(storage.DataDir, "designed_voices");
        var datasetsDir = Path.Combine(storage.DataDir, "datasets");
        var bgmLibraryDir = string.IsNullOrWhiteSpace(storage.Config.BgmLibraryDir)
            ? Path.Combine(storage.DataDir, "bgm-library")
            : storage.Config.BgmLibraryDir.Trim();
        var sceneImagesDir = string.IsNullOrWhiteSpace(storage.Config.SceneImagesDir)
            ? Path.Combine(projectsDir, "scene-images")
            : storage.Config.SceneImagesDir.Trim();

        Directory.CreateDirectory(projectsDir);
        Directory.CreateDirectory(wavDir);
        Directory.CreateDirectory(designedVoicesDir);
        Directory.CreateDirectory(datasetsDir);
        try
        {
            Directory.CreateDirectory(bgmLibraryDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            storage.Config.BgmLibraryDir = string.Empty;
            System.Diagnostics.Trace.TraceWarning($"BGM library dir '{bgmLibraryDir}' not creatable: {ex.Message}");
        }

        var projects = new ProjectStore(storage.DbFactory);
        var jobs = new JobStore(storage.DbFactory);
        // Explicit timeout: without this, .NET's HttpClient default (100s) applies
        // to every TTS/LLM/sidecar probe sharing this client.
        var http = CreateSharedHttpClient();
        Func<TtsProviderSettings> getTtsSettings = () => new TtsProviderSettings(
            TtsProviderSettings.ParseProvider(storage.Config.TtsProvider),
            storage.Config.TtsBaseUrl,
            storage.Config.TtsApiKey,
            storage.Config.TtsModel,
            storage.Config.Voice);

        Func<LlmProviderSettings> getLlmSettings = () => new LlmProviderSettings(
            LlmProviderSettings.ParseProvider(storage.Config.LlmProvider),
            storage.Config.LlmBaseUrl,
            storage.Config.LlmApiKey,
            storage.Config.LlmModel,
            storage.Config.LlmCliPath);

        var queue = new RenderQueue();
        var progress = new UiProgress();
        var ttsHttp = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var tts = new TtsGateway(ttsHttp, getTtsSettings);
        var llm = new LlmGateway(http, getLlmSettings, storage.DataDir);
        // Sidecar URL is configurable; fall back to the local default when unset.
        var sidecarUrl = string.IsNullOrWhiteSpace(storage.Config.SidecarUrl)
            ? "http://127.0.0.1:4200"
            : storage.Config.SidecarUrl.Trim();
        var lora = new LoraGateway(http, sidecarUrl);
        var renderer = new BatchRenderer(tts, storage.DbFactory, wavDir)
        {
            Pronunciations = new(Path.Combine(storage.DataDir, "pronunciation")),
        };
        var host = new AppHost(tts, getTtsSettings, queue, renderer, jobs, progress, storage.DataDir, storage.StorageWarning,
            new AudioNovelify.RenderWatchdog.RenderWatchdog(storage.DbFactory));

        // SoundStage: mixer with a per-mix lazily loaded mood library so manifest
        // edits are picked up without an app restart.
        var mixer = new AudioMixer();
        // VisualExport: shared runner (default 30-min timeout inside) + configured ffmpeg path.
        var ffmpegRunner = new FfmpegRunner();
        Func<string?> getFfmpegPath = () => storage.Config.FfmpegPath;

        // Take history (M1): subscribes to the shared progress bus and records each
        // completed render as a content-hash-keyed take. Render options mirror the
        // editor's RenderJob options so completion-saved takes and A/B audition
        // compute the same key.
        Func<TtsOptions> takeOptions = () => new TtsOptions(
            storage.Config.TtsProvider, "cloud", "English",
            string.IsNullOrWhiteSpace(storage.Config.Voice) ? "coral" : storage.Config.Voice,
            null);
        var takes = new EditorTakeService(
            storage.DbFactory, progress,
            [projectsDir, wavDir],
            takeOptions,
            // QA (M1 qa-accessibility): every completed render is inspected and the
            // verdict persisted to <dataDir>\qa\qa-report.json. Pure local NAudio
            // analysis; failures inside the service are traced, never fatal.
            qaResolver: () => new AudioNovelify.Infrastructure.Qa.ChunkQaService(),
            qaReportResolver: () => new AudioNovelify.Infrastructure.Qa.QaReportStore(storage.DataDir));
        takes.StartAsync().GetAwaiter().GetResult();

        return new AppServices(
            storage.Config, storage.DbFactory, projects, jobs, http, queue, progress,
            tts, llm, lora, renderer, host,
            storage.DataDir, storage.DbPath, storage.StorageWarning,
            projectsDir, wavDir, designedVoicesDir, datasetsDir,
            bgmLibraryDir, sceneImagesDir, mixer, ffmpegRunner, getFfmpegPath, takes)
        {
            TtsHttp = ttsHttp,
        };
    }

    public void LogError(string message)
    {
        var line = $"{DateTimeOffset.UtcNow:O} {message}{Environment.NewLine}";
        try
        {
            Directory.CreateDirectory(DataDir);
            File.AppendAllText(Path.Combine(DataDir, "error.log"), line);
            return;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Failed writing error.log in '{DataDir}': {ex.Message}");
        }

        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "AudioNovelify-error.log"), line);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Failed writing fallback error.log in Temp: {ex.Message}");
        }
    }

    /// <summary>Environment variable that replaces the data directory (used by UI tests).</summary>
    public const string DataDirEnvironmentVariable = "AUDIONOVELIFY_DATA_DIR";

    private static InitializedStorage InitializeStorageOrFallback()
    {
        // An explicit override is all-or-nothing: falling back to a shared
        // directory would silently break the caller's isolation.
        var overrideDir = Environment.GetEnvironmentVariable(DataDirEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            var dir = Path.GetFullPath(overrideDir.Trim());
            return TryInitializeStorage(dir, sourceCopyDir: null, warning: null, out var overrideFailure)
                ?? throw new InvalidOperationException(
                    $"Unable to initialize storage at {DataDirEnvironmentVariable}='{dir}'.", overrideFailure);
        }

        var primaryDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AudioNovelify");

        var primary = TryInitializeStorage(primaryDataDir, sourceCopyDir: null, warning: null, out var primaryFailure);
        if (primary is not null)
            return primary;

        var primaryError = primaryFailure?.Message ?? "unknown storage error";
        var fallbackDirs = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "AudioNovelifyData"),
            Path.Combine(Path.GetTempPath(), "AudioNovelify"),
        };

        foreach (var candidateDir in fallbackDirs)
        {
            var warning =
                $"Primary storage '{primaryDataDir}' was not writable ({primaryError}). Using fallback storage '{candidateDir}'.";
            var fallback = TryInitializeStorage(candidateDir, sourceCopyDir: primaryDataDir, warning: warning, out _);
            if (fallback is not null)
            {
                System.Diagnostics.Trace.TraceWarning(warning);
                return fallback;
            }
        }

        if (primaryFailure is not null)
            ExceptionDispatchInfo.Capture(primaryFailure).Throw();

        throw new InvalidOperationException($"Unable to initialize writable storage at '{primaryDataDir}'.");
    }

    private static InitializedStorage? TryInitializeStorage(
        string candidateDir,
        string? sourceCopyDir,
        string? warning,
        out Exception? failure)
    {
        var dbPath = Path.Combine(candidateDir, "novel.db");
        failure = null;

        try
        {
            Directory.CreateDirectory(candidateDir);
            if (!SqliteStorageHelper.IsDirectoryWritable(candidateDir, out var dirError))
                throw new IOException($"Directory '{candidateDir}' is not writable: {dirError}");

            var configPath = Path.Combine(candidateDir, "config.json");
            if (!string.IsNullOrWhiteSpace(sourceCopyDir))
                SeedFallbackFiles(sourceCopyDir, dbPath, configPath);

            SqliteStorageHelper.EnsureFileWritable(dbPath);
            var config = new ConfigurationStore(configPath);
            var dbOptions = SqliteStorageHelper.CreateDbOptions(dbPath, pooling: false);
            var dbFactory = new SimpleDbContextFactory(dbOptions);

            NovelDbInitializer.EnsureSchemaAsync(
                    dbFactory,
                    config.Voice,
                    config.Aliases,
                    config.VoiceAssignments)
                .GetAwaiter()
                .GetResult();

            return new InitializedStorage(candidateDir, dbPath, config, dbFactory, warning);
        }
        catch (Exception ex)
        {
            failure = ex;
            System.Diagnostics.Trace.TraceWarning($"Storage initialization failed in '{candidateDir}': {ex.Message}");
            SqliteConnection.ClearAllPools();
            return null;
        }
    }

    private sealed record InitializedStorage(
        string DataDir,
        string DbPath,
        ConfigurationStore Config,
        IDbContextFactory<NovelDbContext> DbFactory,
        string? StorageWarning);

    private static void SeedFallbackFiles(string sourceDir, string targetDbPath, string targetConfigPath)
    {
        var sourceDbPath = Path.Combine(sourceDir, "novel.db");
        if (File.Exists(sourceDbPath) && !File.Exists(targetDbPath))
        {
            File.Copy(sourceDbPath, targetDbPath, overwrite: false);
            SqliteStorageHelper.EnsureFileWritable(targetDbPath);
        }

        var sourceConfigPath = Path.Combine(sourceDir, "config.json");
        if (File.Exists(sourceConfigPath) && !File.Exists(targetConfigPath))
        {
            File.Copy(sourceConfigPath, targetConfigPath, overwrite: false);
            var attrs = File.GetAttributes(targetConfigPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(targetConfigPath, attrs & ~FileAttributes.ReadOnly);
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Each step is individually guarded so one teardown failure can never
        // strand the remaining resources (host loop, take bus, Http, DB pools).
        try
        {
            await Host.DisposeAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or OperationCanceledException)
        {
            System.Diagnostics.Trace.TraceWarning($"AppHost dispose degraded: {ex.Message}");
        }

        try
        {
            await Takes.DisposeAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or OperationCanceledException)
        {
            System.Diagnostics.Trace.TraceWarning($"EditorTakeService dispose degraded: {ex.Message}");
        }

        try
        {
            Http.Dispose();
            TtsHttp?.Dispose();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceWarning($"HttpClient dispose degraded: {ex.Message}");
        }

        SqliteConnection.ClearAllPools();
    }

    /// <summary>
    /// Writes a snapshot of the current configuration back to disk, preserving
    /// any unknown/extra JSON fields written by other components or future
    /// versions. ConfigurationStore.SaveAsync serializes only its known
    /// snapshot type, so a naive Save would silently drop unknown fields.
    /// Call this (not Config.SaveAsync) when persisting from the app so
    /// sibling-owned fields survive.
    /// </summary>
    public async Task SaveConfigAsync()
    {
        await Config.SaveAsync();

        var path = Config.ConfigPath;
        if (!File.Exists(path))
            return;

        try
        {
            using var original = JsonDocument.Parse(File.ReadAllText(path));
            if (original.RootElement.ValueKind != JsonValueKind.Object)
                return;

            // Rewrite the file we just wrote, merging in any top-level property
            // the store does not know about.
            var rewritten = await File.ReadAllTextAsync(path);
            using var fresh = JsonDocument.Parse(rewritten);
            if (fresh.RootElement.ValueKind != JsonValueKind.Object)
                return;

            var merged = new Dictionary<string, JsonElement>();
            foreach (var prop in fresh.RootElement.EnumerateObject())
                merged[prop.Name] = prop.Value.Clone();
            foreach (var prop in original.RootElement.EnumerateObject())
                merged.TryAdd(prop.Name, prop.Value.Clone());

            var builder = new Dictionary<string, JsonElement>();
            // Property order is not significant in JSON objects; insertion order kept for readability.
            foreach (var (name, value) in merged)
                builder[name] = value;

            var mergedJson = JsonSerializer.Serialize(
                builder.ToDictionary(kv => kv.Key, kv => kv.Value),
                new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(path, mergedJson);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"Unknown-field preservation merge failed for '{path}': {ex.Message}");
        }
    }
}
