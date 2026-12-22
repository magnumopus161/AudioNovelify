# Power-User Command Palette + Keyboard Shortcuts — Integration Notes

Thread: T3 "power-user speed" (new files only, branch `master`, baseline 53343d6).

## What was created (no existing files edited)

### `src\AudioNovelify.Uno.PowerUser\` (net10.0, UI-free — unit-testable)
- `FuzzyMatcher.cs` — deterministic subsequence + literal-substring fuzzy scorer with
  prefix / word-boundary / run bonuses and gap penalties. `Rank<T>()` drops non-matches,
  keeps stable ties.
- `CommandRegistry.cs` — `PaletteCommand` records + thread-safe registry (Register /
  Unregister / ExecuteAsync / Changed event). Duplicate ids throw. Other feature threads
  add entries via `Registry.Register(...)` at any time.
- `PaletteState.cs` — `PaletteStateMachine`: Open/Close/Toggle, SetQuery re-rank,
  MoveSelection with wraparound, ExecuteSelected (run + close).
- `KeyboardShortcuts.cs` — `KeyboardShortcutService`: pure key router
  (`Feed(key, ctrl, context)`), surface handlers for R / Space / arrows / Ctrl+S,
  binding table for the help panel.
- `PowerUserController.cs` — host-agnostic facade: registry + state machine + router,
  `HandleKey` / `HandleVirtualKey` (WinUI VirtualKey int mapping included), `StateChanged`
  event for re-render.
- `DefaultCommands.cs` — the brief's command catalog (navigate x4, run render pending,
  export SRT, export video, mix BGM, generate images, open player, create project from
  template, save/flush). Handlers are injected delegates; unwired ones are safe no-ops.

### `src\AudioNovelify.Uno.PowerUser.UI\` (Uno.Sdk, net10.0-desktop — Reactor UI)
- `CommandPaletteComponent.cs` — overlay (backdrop + centered card), fuzzy search box,
  ranked result rows with group labels, click-to-execute. `AttachWindowKeyHandler(Window)`
  hooks the window root's `PreviewKeyDown` for Ctrl+K / Ctrl+S and resolves Editor
  context from the focused element's `AutomationProperties.Name == "editor"`.
  Also `ShortcutHelpPanel.Build(...)` — the visible "Keyboard shortcuts" help panel.
- `PaletteUI.cs` — self-contained theme/visual helpers. Reuses the app's existing
  `Studio*` theme resource keys, so colors follow the host theme with zero wiring.

### `tests\AudioNovelify.Uno.PowerUser.Tests\` (xunit, 46 tests — all green)
Links the PowerUser sources (same pattern as AudioNovelify.UI.Tests). Covers: fuzzy
ranking (prefix > mid, boundary > non-boundary, run > spaced, literal > subsequence,
stable ties, empty query), registry add/duplicate/unregister/execute/case-insensitivity,
default-command catalog + no-op safety, palette open/close/toggle/query/move/execute,
keyboard routing (Ctrl+K, Ctrl+S, editor R/Space/arrows gated by context, palette-owned
Esc/Enter, VirtualKey mapping), StateChanged semantics, help-panel binding table.

## Reactor key-event limitation (documented per brief)

Microsoft.UI.Reactor 0.1.1 has **no app-level global key hook**. Its own back-button
support (`RenderContext.UseSystemBackButton`) attaches per-window handlers; there is no
`UseGlobalKeys`-style API and no typed `OnKeyDown` on plain elements. What Reactor does
support:
- Window-level `PreviewKeyDown` on `Window.Content` (what `AttachWindowKeyHandler` uses —
  the same technique Reactor uses internally).
- The raw routed-handler escape hatch (`V1Protocol.MountContext.AddRawRoutedHandler`)
  for per-element events, documented in Reactor.xml for exactly this case.

So: **Ctrl+K and Ctrl+S work app-wide once `AttachWindowKeyHandler` is called**;
Editor keys (R / Space / arrows) work while focus is inside an element tagged
`AutomationProperties.Name="editor"`. The visible help panel ships as the discovery
fallback regardless.

## Exact wiring steps (follow-up — NOT done here, to stay clear of sibling threads)

All wiring touches `src\AudioNovelify.Uno\` (owned/being-edited by sibling threads),
so it is left as explicit follow-up. Add a project reference
`AudioNovelify.Uno -> AudioNovelify.Uno.PowerUser.UI` first.

1. **`Program.cs`** (configure callback, after `StudioTheme.InstallTheme()`):
   ```csharp
   var powerUser = new PowerUserController();
   DefaultCommands.RegisterAll(powerUser.Registry, new DefaultCommands.Handlers { /* ... */ });
   ```
   Store it where AudioNovelifyApp can read it (e.g. a static on AppServices or a
   new field on the app component's constructor).

2. **`AudioNovelifyApp.cs`** — host the overlay (the only App.cs edits strictly needed):
   - `var (paletteTick, setPaletteTick) = UseState(0);` and subscribe to
     `powerUser.StateChanged += () => setPaletteTick(t => t + 1);` inside a `UseEffect`
     with unsubscribe cleanup.
   - Wrap the current page render in
     `StudioUI.WithModal(page, palette.IsOpen ? new CommandPaletteComponent(powerUser).Build() : null)`.
   - Nav wiring: map `nav.*` command handlers to the existing `setSelectedTag(...)`
     closure (`"projects" | "dataset" | "training" | "setup"`).

3. **Window key capture** — in `Program.cs` configure, after first render the window
   exists; call `new CommandPaletteComponent(powerUser).AttachWindowKeyHandler(window)`
   there (or from AudioNovelifyApp's first `UseEffect` via
   `Microsoft.UI.Xaml.Window.Current`).

4. **Editor context** — tag the script-grid root in `EditorComponent.cs` with
   `.AutomationName("editor")` (the existing fluent modifier). Then R / Space / arrows
   route to the editor surface.

5. **Space = play active take** — `PlayerService` now exists
   (`src\AudioNovelify.Uno\Services\PlayerService.cs`, sibling thread). Wire
   `powerUser.Shortcuts.SetSurfaceHandlers(playActiveTake: ...)` to call it; when no
   player exists, fall back to opening the file (brief's fallback rule).

6. **Help panel** — register a command:
   ```csharp
   powerUser.Registry.Register(new PaletteCommand(
       "help.shortcuts", "Keyboard shortcuts", ["help", "keys", "shortcuts"], "Help",
       _ => { showHelp = true; return Task.CompletedTask; }));
   ```
   and render `ShortcutHelpPanel.Build(powerUser.Shortcuts)` inside a
   `StudioUI.ModalOverlay` when `showHelp`.

## Build & test receipts

- `dotnet build src\AudioNovelify.Uno.PowerUser` — 0 warnings, 0 errors.
- `dotnet build src\AudioNovelify.Uno.PowerUser.UI` — 0 errors.
- `dotnet test tests\AudioNovelify.Uno.PowerUser.Tests` — **46/46 passed**.
- Nothing committed (per brief). No existing file modified by this thread.