# AudioNovelify.ImageStudio — Integration Notes

Built: 2026-12-21. This project is intentionally self-contained: it does **not** reference
AudioNovelify.Core (to avoid coupling to files other threads are editing). Wiring requires
small, backward-compatible additions to existing Core types plus pipeline/UI hooks below.

Nothing here is committed. The solution file `AudioNovelify.sln` was updated via
`dotnet sln add` for `src\AudioNovelify.ImageStudio` and `tests\AudioNovelify.ImageStudio.Tests`.

---

## 1. What exists (new, safe files)

| File | Purpose |
|---|---|
| `src\AudioNovelify.ImageStudio\ImageProviderAbstractions.cs` | `IImageProvider`, `ImageRequest`, `ImageResult`, `ImageGenerationException`, `StylePreset` (anime-light-novel default + watercolor) |
| `src\AudioNovelify.ImageStudio\PromptBuilder.cs` | `SceneChunkInfo`, `CharacterVisual`, `PromptBuilder` (style preset + verbatim character blocks + emotion/intensity direction + excerpt) |
| `src\AudioNovelify.ImageStudio\GoogleImageProvider.cs` | Gemini `generateContent` REST image generation (default model `gemini-3.1-flash-image`, header `x-goog-api-key`, `imageConfig` aspect/size mapping, reference-image parts, rich error surface) |
| `src\AudioNovelify.ImageStudio\ComfyUiImageProvider.cs` | POST /prompt → poll /history → GET /view; default SD txt2img workflow template with `{{PROMPT}} {{NEGATIVE}} {{SEED}} {{WIDTH}} {{HEIGHT}} {{CHECKPOINT}}` tokens; timeout + validation-error surfaces |
| `src\AudioNovelify.ImageStudio\ImageCacheStore.cs` | SHA-256(prompt+negative+seed+size+style+provider) → file; hit skips generation; never overwrites; atomic temp-file write |
| `tests\AudioNovelify.ImageStudio.Tests\*` | 39 tests, all passing, fake `HttpMessageHandler` only — no network |

Research trail: `.perch\analysis-image.md`.

## 2. ScriptChunk — add ImagePrompt?

`src\AudioNovelify.Core\ScriptChunk.cs` currently:

```csharp
public sealed record ScriptChunk(
    int Id, string Speaker, string Text, string Emotion, double Intensity,
    string Instruct, string Status, int? PauseAfterMs = null);
```

Add **one optional trailing parameter** (backward compatible with every existing constructor
call and positional usage):

```csharp
public sealed record ScriptChunk(
    int Id, string Speaker, string Text, string Emotion, double Intensity,
    string Instruct, string Status, int? PauseAfterMs = null,
    string? ImagePrompt = null);
```

- Populated by the image-generation pass (below), consumed by the UI gallery.
- If the chunk is persisted (DB), add a nullable `ImagePrompt` TEXT column via EF migration in
  AudioNovelify.Infrastructure (owner of that project decides; this project does not touch it).
- Consider a sibling `string? ImagePath = null` if you want the rendered file path next to the
  prompt (recommended for the UI gallery to avoid recomputing the hash).

## 3. CharacterVoiceProfile — add VisualDescription

`src\AudioNovelify.Core\CharacterVoiceResolver.cs` currently:

```csharp
public sealed record CharacterVoiceProfile(
    string Name, string Voice, string AliasOf = "", string ReferenceWavPath = "");
```

Add one optional trailing parameter:

```csharp
public sealed record CharacterVoiceProfile(
    string Name, string Voice, string AliasOf = "", string ReferenceWavPath = "",
    string VisualDescription = "", string? ReferenceImagePath = null);
```

Callers that construct profiles positionally (Gateway `BatchRenderer.cs` ~line 221, Uno
`EditorComponent.cs` ~lines 154/197, `VoicesComponent.cs` ~line 249) keep compiling because the
new parameters are optional with defaults. `CharacterVoiceResolverInstance` trims fields in its
constructor — mirror that for `VisualDescription` if you want normalization.

`VisualDescription` = the frozen canonical character look (hair/eyes/outfit/accessories), edited
once by the user, embedded **verbatim** in every scene prompt by `PromptBuilder`.
`ReferenceImagePath` = optional character-sheet portrait passed to `GoogleImageProvider` as an
`inlineData` reference part for identity consistency.

Map to the builder's input type at the boundary:

```csharp
// ImageStudio is Core-free; do the mapping at the call site:
var visuals = profiles.Select(p => new CharacterVisual(p.Name, p.VisualDescription));
var scene = new SceneChunkInfo(chunk.Speaker, chunk.Text, chunk.Emotion, chunk.Intensity);
```

## 4. Where image generation hooks into the pipeline

Natural insertion point: **after chunking/annotation, before or parallel to TTS**, as a new
service (suggested home: AudioNovelify.Infrastructure or a thin service in Gateway, since it
owns config/IO):

```csharp
// Pseudocode for the wiring service (new file, e.g. Infrastructure\SceneIllustrationService.cs)
var provider = new GoogleImageProvider(apiKey, model);            // or ComfyUiImageProvider(baseUrl, checkpoint)
var cache = new ImageCacheStore(Path.Combine(dataDir, "images"));
var builder = new PromptBuilder();

foreach (var chunk in chunks)
{
    var scene = new SceneChunkInfo(chunk.Speaker, chunk.Text, chunk.Emotion, chunk.Intensity);
    var prompt = builder.Build(scene, visualsForChunk);           // visualsForChunk = matched characters
    var request = new ImageRequest
    {
        Prompt = prompt,
        NegativePrompt = builder.BuildNegativePrompt(),
        Width = 1024, Height = 1024,                              // or 16:9 per UI preference
        Seed = provider is ComfyUiImageProvider ? DeriveSeed(chunk.Id) : null, // deterministic seed for local reruns
        ReferenceImagePath = leadCharacter?.ReferenceImagePath,
    };
    var outcome = await cache.GetOrGenerateAsync(provider, request, ct);
    // store outcome.Path (and/or outcome.ImageBytes) as chunk.ImagePath / persist under images dir
}
```

Notes:
- `DeriveSeed(chunk.Id)` — e.g. `chunk.Id * 2654435761 % int.MaxValue` — gives reproducible
  local regeneration with zero state. Gemini ignores seeds; consistency there comes from the
  reference image + verbatim description blocks.
- Generation is I/O-bound and cache-first; safe to fan out with `Parallel.ForEachAsync`
  (providers are thread-safe; cache writes are race-safe and never overwrite).
- Failure policy: one failed chunk should not kill the batch — catch `ImageGenerationException`,
  log, leave `ImagePrompt`/`ImagePath` null, let the UI offer "regenerate".

## 5. UI — gallery/preview component

Needs a new component in **AudioNovelify.Uno** (e.g. `Components\IllustrationsComponent.cs`):
- Grid/list of chunks: thumbnail (load from cache path), speaker, emotion, prompt text,
  status (pending/generated/failed), Regenerate button.
- A per-character editor section (or extend `VoicesComponent.cs`) to edit
  `VisualDescription` and pick a `ReferenceImagePath` character sheet.
- Uno is a different project thread; wire it after this project stabilizes. Desktop UI
  (WPF/`AudioNovelify.UI`) gets the same gallery if/when needed.

## 6. Config keys the wiring service will need

| Key | Used by | Example |
|---|---|---|
| `Images:Provider` | selection | `google` \| `comfyui` |
| `Images:Google:ApiKey` | GoogleImageProvider | AI Studio key (billing enabled) |
| `Images:Google:Model` | GoogleImageProvider | `gemini-3.1-flash-image` |
| `Images:ComfyUi:BaseUrl` | ComfyUiImageProvider | `http://127.0.0.1:8188` |
| `Images:ComfyUi:Checkpoint` | ComfyUiImageProvider | `anythingV5Pruned.safetensors` |
| `Images:Directory` | ImageCacheStore | `%APPDATA%\AudioNovelify\images` |

## 7. Known limitations (deliberate)

- Gemini lane has no seed and no negative-prompt parameter; negative prompt is appended as an
  "Avoid:" clause in prompt text. Seed consistency is ComfyUI-only.
- ComfyUI workflow template covers plain txt2img only; IPAdapter/LoRA character consistency on
  the local lane needs a richer template (pass via the `workflowJson` constructor parameter —
  only the token nodes get substituted, everything else passes through untouched).
- Gemini model IDs and pricing in `.perch\analysis-image.md` come from third-party guides
  (Google's own docs pages were not fetchable this session); the endpoint/auth/response shape is
  corroborated by the official SDK source and multiple 2026 guides. Re-verify model IDs against
  Google's models page before shipping defaults.