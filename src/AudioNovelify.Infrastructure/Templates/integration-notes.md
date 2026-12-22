# Project Templates — integration notes

New files under `src\AudioNovelify.Infrastructure\Templates\` + `tests\AudioNovelify.Infrastructure.Templates.Tests\`.
No existing files were edited except one additive change to
`src\AudioNovelify.Infrastructure\AudioNovelify.Infrastructure.csproj` (an
`<EmbeddedResource Include="Templates\BuiltIn\*.json" />` item group — no other
project touched).

## What was built

### `Templates\TemplateStore.cs`
- `ProjectTemplate` record: id, name, description, sampleText, defaultEmotion,
  cast (`TemplateCastMember`: name -> voiceHint -> emotionHint), scene cues
  (`TemplateSceneCue`: sectionIndex, mood, ambience, location, characters,
  imagePromptHint — same shape as the UI `SceneCueRecord` sidecar).
- `TemplateStore.Validate()` on every load: non-empty id/name/sampleText, no
  duplicate cast names, no duplicate/negative scene-cue section indices.
- `TemplateStore.BuiltInTemplates` — the three embedded JSON templates, loaded
  from assembly resources (no network).
- Instance `TemplateStore(string? directory = null)` reads user templates from
  `%LocalAppData%\AudioNovelify\templates` (StoragePaths subfolder pattern) by
  default, or an explicit directory. `ListAll()` merges built-ins + user files;
  a user template with a matching id replaces the built-in. Invalid user files
  are skipped with a trace warning, never fatal. `Find(id)` looks up one.

### `Templates\BuiltIn\*.json` (embedded resources)
1. `vi_short_story.json` — "Truyện ngắn tiếng Việt": ~600-word Vietnamese story,
   2 characters (LAN, MINH) with dialogue, 2 chapter sections, mood/ambience
   cues per section.
2. `en_flash_fiction.json` — "English flash fiction": ~500-word story (Mara,
   the pier bench), 2 chapters, cues per section.
3. `demo_anime_scene.json` — "Demo - anime scene": one action scene (KAE vs
   storm-creature), 3 sections with per-beat `[mood:...]` tags in the text and
   mood/ambience cues per section for the BGM demo.

### `Templates\TemplateApplier.cs`
- `ApplyNewAsync(template, projectsRoot?)` — creates a project via
  `ProjectStore.CreateProjectAsync`, saves sample text
  (`SaveSourceTextAsync`), writes script rows via `ReplaceScriptAsync` (one
  NARRATOR row per non-header sample line; chapter-style header lines are
  lifted out so scene-cue section indices align with text sections), upserts
  the suggested cast via `UpsertCharacterAsync` (voice hint -> `Voice`,
  persona -> `PersonaDescription`, emotion/notes -> `Notes`), and writes the
  scene-cue sidecar at `{projectsRoot}\project_{id}\scene_cues.json`
  (atomic temp+move, identical JSON shape to the UI `SceneCueStore`).
- `ApplyToProjectAsync(projectId, template, projectsRoot?)` — idempotent
  re-apply onto an existing project (content-matched rows, name-upserted
  characters, overwritten sidecar).
- `ResolveSceneCuePath(projectId, projectsRoot?)` — mirrors
  `StoragePaths.ProjectRootDir` naming.

### Tests — `tests\AudioNovelify.Infrastructure.Templates.Tests\`
New test project (own csproj, references Infrastructure only). 17 tests, all
green:
- Template loading + validation (built-ins parse and validate; user override by
  id; invalid/corrupt user files skipped; duplicate cast/cue rejection;
  missing-field rejection; file load + FileNotFound; default emotion).
- Applier: creates project + rows + characters + cue sidecar in temp SQLite;
  idempotent re-apply (no duplicate rows/characters, sidecar overwritten);
  built-in templates apply end-to-end; sidecar deserializes into the exact UI
  `SceneCueRecord` shape; invalid template rejected; path pattern check.

Test run: `dotnet test tests\AudioNovelify.Infrastructure.Templates.Tests` —
**17/17 passed** (net10.0).

## Wiring follow-ups (NOT done here — sibling-thread files)

1. **"New from template" button** — `src\AudioNovelify.Uno\Components\ProjectsComponent.razor`
   (or wherever the new-project dialog lives):
   - Inject `TemplateStore` (default ctor = LocalAppData templates dir).
   - On dialog open: `store.ListAll()` to populate a template picker.
   - On confirm: build/resolve `ProjectStore` + `new TemplateApplier(projectStore)`
     and call `await applier.ApplyNewAsync(template, projectsRoot)` where
     `projectsRoot` is the same root the UI passes to `StoragePaths` today
     (`%LocalAppData%\AudioNovelify\projects`). The returned
     `TemplateApplyResult.Project` is the new `ProjectRow` — refresh the
     project list with it.
   - Registration: add `TemplateStore` + `TemplateApplier` to the DI container
     where `ProjectStore` is registered (likely
     `src\AudioNovelify.Uno\Services\AppServices.cs`).

2. **Scene-cue sidecar root** — `TemplateApplier.ApplyNewAsync` takes an
   optional `projectsRoot`; the UI must pass its real projects root so the
   sidecar lands next to the project data directory the UI already reads via
   `SceneCueStore.LoadAsync`. Default (null) falls back to
   `%LocalAppData%\AudioNovelify\projects`.

3. **csproj change made here** — `AudioNovelify.Infrastructure.csproj` gained
   one item group embedding `Templates\BuiltIn\*.json`. If another thread also
   edits that csproj, merge the item groups; they are independent.

## Not done (out of scope)
- No commits (per instructions).
- No edits to any file the sibling threads own (Gateway, Uno Components,
  infrastructure audit fixes).