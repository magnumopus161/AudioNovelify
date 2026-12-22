# AudioNovelify.E2E.Tests

End-to-end scenario tests over real product code. One test class per feature;
each scenario runs the actual pipeline classes (stores, gateways, QA, mixers,
distributors) against temp dirs and file-backed SQLite databases, with
synthetic wavs standing in for TTS output. No external service is needed for
the six core scenarios.

## Layout

| File | Scenario |
|---|---|
| `PipelineE2E.cs` | Project create → rows → deterministic parsing → persist with ChapterIndex → simulated TTS (stub transport through real `TtsGateway`) → QA (flagged + clean) → loudnorm args → take save/switch → voice-only mix → timeline → SRT |
| `SeriesE2E.cs` | Series create → vol1 rows + memory save → bind vol2 → seed → inherited cast + summary |
| `VoicePackE2E.cs` | Pack JSON → apply (incl. alias match) → cast lint duplicate-voice detection → report export |
| `AnnotationCacheE2E.cs` | Cache hit skips the annotation delegate; dedupe merges exact duplicates, flags near-duplicates |
| `DistributionE2E.cs` | `RssFeedGenerator` + metadata + `PodcastProfile` publish pack (fake ffmpeg runner) → mp3/cover/loudness report/show notes/feed/manifest |
| `ChapterE2E.cs` | Chapter extraction from annotated rows → FFMETADATA content → cue sheet |

Helpers: `TempDb.cs` (isolated SQLite per test), `SyntheticAudio.cs` (NAudio
wav fixtures), `TestSecrets.cs` + `KeyGate.cs` (key-gated test plumbing; skips
use `Xunit.SkippableFact`, which turns a missing-key `Xunit.SkipException`
into a real xunit "skipped" outcome).

## Key-gated tests (real APIs)

`LiveTtsE2E`, `LiveLlmE2E`, `LiveImageE2E` call real external APIs and only
run when the matching key is configured. Without keys they report as
**skipped** (not failed) with a clear message naming the missing secret.

Key material is never printed to test output or logs.

### Secrets file format

Create `.perch\test-secrets.json` at the repo root. **Do not commit it** (it is
not in .gitignore today — keep it out of git or add it yourself):

```json
{
  "ElevenLabsApiKey": "",
  "GoogleGeminiApiKey": "",
  "LlmProvider": "",
  "LlmApiKey": "",
  "LlmBaseUrl": "",
  "LlmModel": ""
}
```

All fields optional; empty string = no key. The loader walks up from the test
assembly to the directory containing `AudioNovelify.sln`.

| Key | Gates |
|---|---|
| `ElevenLabsApiKey` | `LiveTtsE2E` (one VI + one EN line via ElevenLabs TTS) |
| `LlmApiKey` + `LlmBaseUrl` | `LiveLlmE2E` (one tiny annotation section via `LlmGateway`, OpenAI-compatible endpoint; `LlmModel` optional, defaults to `gpt-4o-mini`) |
| `GoogleGeminiApiKey` | `LiveImageE2E` (one 512×512 Gemini image) |

### Running only the key-gated tests

```powershell
# Everything (gated tests skip without keys):
dotnet test tests\AudioNovelify.E2E.Tests

# Only the live/API tests:
dotnet test tests\AudioNovelify.E2E.Tests --filter "FullyQualifiedName~Live"

# One live test:
dotnet test tests\AudioNovelify.E2E.Tests --filter "FullyQualifiedName~LiveTtsE2E"
```

## Running the suite

```powershell
dotnet test tests\AudioNovelify.E2E.Tests
```

The six core scenarios need nothing but the .NET 10 SDK — ffmpeg is not
required (loudnorm is asserted at the argument level, and the distribution
pack runs through an injected fake ffmpeg runner).