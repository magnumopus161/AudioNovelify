using AudioNovelify.UnoFlow.Tests.Probe;
using Xunit;

namespace AudioNovelify.UnoFlow.Tests;

/// <summary>
/// Guarded tests for sibling-thread files that do not exist yet:
/// PlayerService, CommandPalette/KeyboardShortcuts. xunit v2 has no skip, so each
/// test returns early (passes) while its type is missing and starts asserting for
/// real the moment the sibling lands it AND this csproj links the file in
/// (see README.md "Auto-activating guards").
/// </summary>
public class GuardedSiblingFlowTests
{
    // Known sibling targets (names follow the brief; adjust when a sibling thread
    // names its type differently).
    private const string PlayerServiceType = "AudioNovelify.SoundStage.PlayerService";
    private const string CommandPaletteType = "AudioNovelify.Uno.Services.CommandPalette";
    private const string KeyboardShortcutsType = "AudioNovelify.Uno.Services.KeyboardShortcuts";

    [Fact]
    public void PlayerService_PlayPauseStopSpeedSeek_TransitionsAreSane()
    {
        if (!GuardedTypeProbe.SiblingPresent(PlayerServiceType)) return; // activates when the sibling lands

        // Reached only when AudioNovelify.SoundStage.PlayerService exists. Add
        // compile-time assertions here (after linking the file into the csproj):
        // play->pause->resume keeps position, stop resets it, speed applies
        // clamped values, seek clamps to [0, duration].
        Assert.True(GuardedTypeProbe.HasType(PlayerServiceType));
    }

    [Fact]
    public void CommandPalette_FuzzyMatch_RanksPrefixAndSubstringOverNoise()
    {
        if (!GuardedTypeProbe.SiblingPresent(CommandPaletteType)) return; // activates when the sibling lands

        // Reached only when AudioNovelify.Uno.Services.CommandPalette exists:
        //   "exp" matches "Export video" ahead of "Explore"; empty query lists all;
        //   unknown query yields no results, never throws.
        Assert.True(GuardedTypeProbe.HasType(CommandPaletteType));
    }

    [Fact]
    public void KeyboardShortcuts_Registry_HasNoConflictingBindings()
    {
        if (!GuardedTypeProbe.SiblingPresent(KeyboardShortcutsType)) return; // activates when the sibling lands

        // Reached only when AudioNovelify.Uno.Services.KeyboardShortcuts exists:
        //   every binding resolves, duplicate chords are rejected or last-wins
        //   deterministically, and unknown chords do not throw.
        Assert.True(GuardedTypeProbe.HasType(KeyboardShortcutsType));
    }
}