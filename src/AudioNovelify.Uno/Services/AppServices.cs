using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Uno.Services;

public sealed class AppServices : IAsyncDisposable
{
    public static AppServices Current { get; set; } = null!;

    private AppServices(
        ConfigurationStore config,
        NovelDbContext db,
        JobStore jobs,
        HttpClient http,
        SidecarProcess sidecar,
        RenderQueue queue,
        UiProgress progress,
        TtsGateway tts,
        LoraGateway lora,
        BatchRenderer renderer,
        AppHost host,
        string dataDir,
        string wavDir,
        string designedVoicesDir,
        string datasetsDir)
    {
        Config = config;
        Db = db;
        Jobs = jobs;
        Http = http;
        Sidecar = sidecar;
        Queue = queue;
        Progress = progress;
        Tts = tts;
        Lora = lora;
        Renderer = renderer;
        Host = host;
        DataDir = dataDir;
        WavDir = wavDir;
        DesignedVoicesDir = designedVoicesDir;
        DatasetsDir = datasetsDir;
    }

    public ConfigurationStore Config { get; }
    public NovelDbContext Db { get; }
    public JobStore Jobs { get; }
    public HttpClient Http { get; }
    public SidecarProcess Sidecar { get; }
    public RenderQueue Queue { get; }
    public UiProgress Progress { get; }
    public TtsGateway Tts { get; }
    public LoraGateway Lora { get; }
    public BatchRenderer Renderer { get; }
    public AppHost Host { get; }
    public string DataDir { get; }
    public string WavDir { get; }
    public string DesignedVoicesDir { get; }
    public string DatasetsDir { get; }

    public static AppServices Create()
    {
        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AudioNovelify");
        var wavDir = StoragePaths.DefaultDataDir("wav");
        var designedVoicesDir = StoragePaths.DefaultDataDir("designed_voices");
        var datasetsDir = StoragePaths.DefaultDataDir("datasets");

        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(wavDir);
        Directory.CreateDirectory(designedVoicesDir);
        Directory.CreateDirectory(datasetsDir);

        var config = new ConfigurationStore();
        var dbPath = Path.Combine(dataDir, "novel.db");
        var dbOptions = new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;
        var db = new NovelDbContext(dbOptions);
        db.Database.EnsureCreated();

        var jobs = new JobStore(db);
        var http = new HttpClient();
        var shimPath = ResolveShimPath(config);
        var sidecar = new SidecarProcess("python", $"\"{shimPath}\"", "http://127.0.0.1:4200/health");
        var queue = new RenderQueue();
        var progress = new UiProgress();
        var tts = new TtsGateway(http, "http://127.0.0.1:4200");
        var lora = new LoraGateway(http, "http://127.0.0.1:4200");
        var renderer = new BatchRenderer(tts, db, wavDir);
        var host = new AppHost(sidecar, queue, renderer, db, jobs, progress, dataDir);

        return new AppServices(
            config, db, jobs, http, sidecar, queue, progress,
            tts, lora, renderer, host,
            dataDir, wavDir, designedVoicesDir, datasetsDir);
    }

    public static string ResolveShimPath(ConfigurationStore config)
    {
        if (!string.IsNullOrWhiteSpace(config.SidecarScriptPath) && File.Exists(config.SidecarScriptPath))
            return config.SidecarScriptPath;

        var bundled = Path.Combine(AppContext.BaseDirectory, "engine", "shim.py");
        if (File.Exists(bundled))
            return bundled;

        foreach (var startDir in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var dir = new DirectoryInfo(startDir);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "engine", "shim.py");
                if (File.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }
        }

        return bundled;
    }

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync();
        await Db.DisposeAsync();
        Http.Dispose();
    }
}
