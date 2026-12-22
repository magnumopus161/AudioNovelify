namespace AudioNovelify.Uno.PowerUser;

/// <summary>
/// A palette-executable command.
/// </summary>
/// <param name="Id">Stable unique id. Registering a duplicate id throws.</param>
/// <param name="Title">Human-readable label shown in the palette.</param>
/// <param name="Keywords">Extra fuzzy-search words (e.g. aliases, category).</param>
/// <param name="Group">Optional group label (e.g. "Navigate", "Export").</param>
/// <param name="Run">Executes the command. May be async (fire-and-forget by caller policy).</param>
public sealed record PaletteCommand(
    string Id,
    string Title,
    IReadOnlyList<string> Keywords,
    string? Group,
    Func<CancellationToken, Task> Run)
{
    public PaletteCommand(string id, string title, Func<CancellationToken, Task> run)
        : this(id, title, Array.Empty<string>(), null, run)
    {
    }

    /// <summary>Fuzzy-search haystack: title plus keywords, lowercased once at construction.</summary>
    public string SearchText { get; } =
        string.Join(' ', new[] { Title }.Concat(Keywords))
            .ToLowerInvariant();

    /// <summary>Default search text when keywords are empty is just the title.</summary>
    public string TitleLower => Title.ToLowerInvariant();
}

/// <summary>
/// Small extension point so other feature threads (Voices, Result, Player...)
/// can add palette entries later without touching this library.
/// Thread-safe: registration is lock-guarded; enumeration snapshots.
/// </summary>
public sealed class CommandRegistry
{
    private readonly object _gate = new();
    private readonly List<PaletteCommand> _commands = [];

    public event Action? Changed;

    /// <summary>
    /// Registers a command. Duplicate ids throw so accidental double-wiring
    /// is loud rather than silently shadowing.
    /// </summary>
    public PaletteCommand Register(PaletteCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (string.IsNullOrWhiteSpace(command.Id))
            throw new ArgumentException("Command id must be non-empty.", nameof(command));

        lock (_gate)
        {
            if (_commands.Any(c => string.Equals(c.Id, command.Id, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Command id '{command.Id}' is already registered.");
            _commands.Add(command);
        }

        Changed?.Invoke();
        return command;
    }

    /// <summary>Registers a command with a convenience delegate form.</summary>
    public PaletteCommand Register(string id, string title, Action run, string? group = null, params string[] keywords)
    {
        ArgumentNullException.ThrowIfNull(run);
        return Register(new PaletteCommand(
            id, title, keywords, group,
            _ => { run(); return Task.CompletedTask; }));
    }

    /// <summary>Removes a command by id. No-op when unknown.</summary>
    public bool Unregister(string id)
    {
        lock (_gate)
        {
            var removed = _commands.RemoveAll(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
                Changed?.Invoke();
            return removed;
        }
    }

    /// <summary>Snapshot of all registered commands in registration order.</summary>
    public IReadOnlyList<PaletteCommand> Commands
    {
        get { lock (_gate) return _commands.ToList(); }
    }

    public int Count
    {
        get { lock (_gate) return _commands.Count; }
    }

    /// <summary>
    /// Resolves and executes a command by id. Returns false when the id is unknown.
    /// </summary>
    public async Task<bool> ExecuteAsync(string id, CancellationToken ct = default)
    {
        PaletteCommand? command;
        lock (_gate)
            command = _commands.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));

        if (command is null)
            return false;

        await command.Run(ct);
        return true;
    }

    /// <summary>Fire-and-forget execute for key-handler call sites. Never throws for unknown id.</summary>
    public void Execute(string id) => _ = ExecuteAsync(id);
}