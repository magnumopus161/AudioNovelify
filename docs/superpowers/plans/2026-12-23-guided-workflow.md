# Guided Workflow Implementation Plan

**Goal:** One visible path: import, generate, review characters, render, export.

**Architecture:** A pure `Workflow` class computes step states from project data. A
`WorkflowBar` component shows them inside `ProjectWorkspacePage`.

**Spec:** `docs/superpowers/specs/2026-12-23-guided-workflow-design.md`

## Review Focus
- A character that is only an alias of a voiced character counts as voiced.
- A reference WAV without a voice name counts as a voice.
- A project with no script rows must not report "Review characters" or "Render" as done.

## Task 1: Workflow rules
**Files:** create `src/AudioNovelify.Uno/Services/Workflow.cs`; test `tests/AudioNovelify.UI.Tests/WorkflowTests.cs`.
**Produces:**
- `Workflow.UnvoicedSpeakers(IEnumerable<string> speakers, IEnumerable<CharacterVoiceProfile> characters) : IReadOnlyList<string>`
- `Workflow.Steps(bool hasSource, IReadOnlyList<(string Speaker, string Status)> rows, IEnumerable<CharacterVoiceProfile> characters) : IReadOnlyList<WorkflowStep>`
- `record WorkflowStep(string Title, string Page, string State, bool IsNext, bool Done)`

## Task 2: Known characters reach the LLM
**Files:** `SceneSummaryAccumulator.AddCharacters(IEnumerable<string>)`; `ScriptComponent` and
`EpisodeRunner` pass the project's character names except NARRATOR.

## Task 3: Screens
- `Components/WorkflowBar.cs`, added by `StudioUI.ProjectWorkspacePage` for Script,
  Characters & Voices, Editor and Result; reloads when the project summaries change.
- Script: after generating, say how many characters are new and point to step 3.
  "Review Script" becomes "Review Emotions (optional)".
- Editor: "Render Pending" with unvoiced speakers shows their names with "Assign voices" and
  "Render with default voice".
