namespace AudioNovelify.Uno.PowerUser;

public enum PaletteState
{
    Closed,
    Open,
}

/// <summary>
/// Pure state machine for the command palette overlay:
/// open/close, query edits, and selection movement over a ranked result list.
/// UI-free and fully unit-testable; the Reactor component renders this state.
/// </summary>
public sealed class PaletteStateMachine
{
    private readonly CommandRegistry _registry;
    private string _query = string.Empty;
    private IReadOnlyList<PaletteCommand> _results = Array.Empty<PaletteCommand>();
    private int _selectedIndex;

    public PaletteStateMachine(CommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
    }

    public PaletteState State { get; private set; } = PaletteState.Closed;

    public string Query => _query;

    /// <summary>Ranked, currently visible results (empty while closed or when nothing matches).</summary>
    public IReadOnlyList<PaletteCommand> Results => _results;

    /// <summary>Selected result index, always within [0, Results.Count-1] when Open and results exist.</summary>
    public int SelectedIndex => _selectedIndex;

    public PaletteCommand? SelectedCommand =>
        _selectedIndex >= 0 && _selectedIndex < _results.Count ? _results[_selectedIndex] : null;

    /// <summary>Opens the palette and resets query/selection.</summary>
    public void Open()
    {
        State = PaletteState.Open;
        _query = string.Empty;
        _selectedIndex = 0;
        RebuildResults();
    }

    /// <summary>Closes the palette and resets query/selection.</summary>
    public void Close()
    {
        State = PaletteState.Closed;
        _query = string.Empty;
        _selectedIndex = -1;
        _results = Array.Empty<PaletteCommand>();
    }

    /// <summary>Toggles open/closed — bound to the Ctrl+K accelerator.</summary>
    public void Toggle()
    {
        if (State == PaletteState.Open)
            Close();
        else
            Open();
    }

    /// <summary>Replaces the query and re-ranks. No-op while closed.</summary>
    public void SetQuery(string query)
    {
        if (State != PaletteState.Open)
            return;
        _query = query ?? string.Empty;
        RebuildResults();
    }

    public void MoveSelection(int delta)
    {
        if (State != PaletteState.Open || _results.Count == 0)
            return;

        var count = _results.Count;
        var next = ((_selectedIndex + delta) % count + count) % count;
        _selectedIndex = next;
    }

    public void MoveSelectionUp() => MoveSelection(-1);

    public void MoveSelectionDown() => MoveSelection(+1);

    /// <summary>
    /// Executes the selected command and closes. Returns false when nothing
    /// is selected (empty results) so callers can surface a "no match" state.
    /// </summary>
    public async Task<bool> ExecuteSelectedAsync(CancellationToken ct = default)
    {
        var command = SelectedCommand;
        if (command is null)
            return false;

        Close();
        await _registry.ExecuteAsync(command.Id, ct);
        return true;
    }

    private void RebuildResults()
    {
        _results = FuzzyMatcher.Rank(_registry.Commands, _query, c => c.SearchText);
        _selectedIndex = _results.Count == 0 ? -1 : 0;
    }
}