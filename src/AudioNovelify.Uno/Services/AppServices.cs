using System.Runtime.ExceptionServices;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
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
        string datasetsDir)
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
    }

    public ConfigurationStore Config { get; }
    public IDbContextFactory<NovelDbContext> DbFactory { get; }
    public ProjectStore Projects { get; }
    public JobStore Jobs { get; }
    public HttpClient Http { get; }
    public RenderQueue Queue { get; }
    public UiProgress Progress { get; }
    public TtsGateway Tts { get; }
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

        Directory.CreateDirectory(projectsDir);
        Directory.CreateDirectory(wavDir);
        Directory.CreateDirectory(designedVoicesDir);
        Directory.CreateDirectory(datasetsDir);

        var projects = new ProjectStore(storage.DbFactory);
        var jobs = new JobStore(storage.DbFactory);
        var http = new HttpClient();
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
        var tts = new TtsGateway(http, getTtsSettings);
        var llm = new LlmGateway(http, getLlmSettings, storage.DataDir);
        // Sidecar URL is configurable; fall back to the local default when unset.
        var sidecarUrl = string.IsNullOrWhiteSpace(storage.Config.SidecarUrl)
            ? "http://127.0.0.1:4200"
            : storage.Config.SidecarUrl.Trim();
        var lora = new LoraGateway(http, sidecarUrl);
        var renderer = new BatchRenderer(tts, storage.DbFactory, wavDir);
        var host = new AppHost(tts, getTtsSettings, queue, renderer, jobs, progress, storage.DataDir, storage.StorageWarning);

        return new AppServices(
            storage.Config, storage.DbFactory, projects, jobs, http, queue, progress,
            tts, llm, lora, renderer, host,
            storage.DataDir, storage.DbPath, storage.StorageWarning,
            projectsDir, wavDir, designedVoicesDir, datasetsDir);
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

    private static InitializedStorage InitializeStorageOrFallback()
    {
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
        await Host.DisposeAsync();
        Http.Dispose();
        SqliteConnection.ClearAllPools();
    }
}
