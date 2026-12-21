# Brainstorm: Getting Finished Episodes Out of AudioNovelify

**Thread:** distribution / export profiles · **Date:** 2026-12-21 · **Status:** brainstorm, no code touched

---

## 1. Goal & Target User Story

Today AudioNovelify's pipeline ends at a merged 24 kHz mono WAV on disk. The user did all the work —
novel text, LLM annotation, multi-voice TTS — and then has to manually convert, normalize, mux,
title, and upload. That last mile is where solo creators quit.

**Target user story:**

> *As a light-novel creator, I render Episode 7 of my series "Cafe Between Worlds," then click one
> "Publish pack" button. I get back: an M4B audiobook episode with chapters and show notes ready for
> Audible/ACX review, a podcast-ready MP3 + feed entry for Apple/Spotify, and a vertical MP4 clip
> with captioned highlight moments I can post to Shorts/TikTok. All of it named, leveled, and
> cover-arted correctly, without me opening ffmpeg.*

The user is a **series creator, not an editor**: they think in episodes/chapters, not codecs. Every
feature below must be "pick a profile → get a bundle," never "configure an export."

---

## 2. What Already Exists (grounding)

| Piece | File | Reusable as-is? |
|---|---|---|
| M4B writer with ffmpeg chapter metadata | `src/AudioNovelify.Infrastructure/AudiobookExporter.cs` | **Yes**, but chapters are `TimeSpan`-only, no artist/title/album tags, no normalization |
| Audacity label package | same file (`WriteAudacityPackage`) | Adjacent; keep |
| Merged WAV pipeline (24 kHz/16-bit/mono) | `src/AudioNovelify.Infrastructure/AudioMerger.cs` | Yes — it's the audio source of truth for every profile |
| FFmpeg argv builder, injectable runner, slideshow MP4 | `src/AudioNovelify.VisualExport/FfmpegCommandBuilder.cs`, `FfmpegRunner.cs`, `VideoExportService.cs` | **Yes** — the vertical MP4 and MP3 profiles are new argv builders, same pattern |
| Job queue | `src/AudioNovelify.Gateway/RenderQueue.cs`, `BatchRenderer.cs` | Yes — exports should enqueue as jobs, not block UI |
| Persistence (SQLite, EF Core) | `src/AudioNovelify.Infrastructure/NovelDbContext.cs` | Schema is **project → characters → script lines**. No "Series" or "Episode" entity today (see Risks) |
| LLM gateway | `src/AudioNovelify.Gateway/LlmGateway.cs`, `LlmCompletionClient.cs` | Yes — reuse for show notes, clip selection |
| Timeline / chunk model | `src/AudioNovelify.Core/Timeline.cs`, `ScriptChunk.cs` | Yes — chapter boundaries derive from chunk starts + durations |

Sibling modules (ImageStudio, SoundStage, AnnotationStudio) are being built in parallel threads and
not present yet; this design must not depend on their internals, only on stable file outputs
(merged WAV, scene images on disk).

---

## 3. Feature Proposals (ranked by value/effort)

### #1 — Export Profile framework + one-click "Publish Pack" ⭐ WINNER
A new `src/AudioNovelify.Distribution` project: `IExportProfile` with `Id`, `DisplayName`,
`Build(ExportContext) -> ExportPlan`, where `ExportPlan` is a list of ffmpeg jobs + metadata files +
a manifest. Profiles: `m4b-audiobook`, `podcast-mp3`, `mp4-visual-novel`, `vertical-clip`.
The "Publish Pack" is just running the selected profiles into one output folder with a
`manifest.json` (episode title, series, duration, loudness report, file list).
**Value: very high** — it's the entire topic. **Effort: medium** — the argv-builder + injectable
runner pattern already exists and is tested; this is orchestration, not new tech.
*Reject the tempting alternative* of a generic settings-driven exporter: 4 fixed profiles with
hard-coded specs beat a config surface nobody understands.

### #2 — Podcast profile: MP3 + RSS feed per series ⭐ WINNER (v1 centerpiece)
Two parts:
- **MP3 episode:** merged WAV → normalized MP3 (see #3), 44.1 kHz stereo, 128–192 kbps CBR
  (podcast directories want constant bitrate), ID3v2 tags (title, show, episode number, cover art
  as APIC frame). Cover art: 3000×3000 JPEG — v1 uses a fixed series cover; "cover from scene
  images" is a later upgrade (ImageStudio dependency).
- **Feed:** a static `feed.xml` generator (RSS 2.0 + iTunes namespace + Google Play podcast
  namespace) written to a user-chosen folder, plus one `enclosure` entry per rendered episode.
  Static-file publishing is the pragmatic v1: any static host (GitHub Pages, S3, Cloudflare Pages)
  serves it; no server, no database.
**Value: high** — podcast is the single biggest distribution surface for serialized fiction, and
ingestion is trivially forgiving: Apple/Spotify just poll an RSS URL and download the enclosure.
No platform APIs, no OAuth, no review gates. **Effort: low-medium** — string templates + ffmpeg.

### #3 — Loudness & spec compliance pass (LUFS normalization + peak limiting) ⭐ WINNER (invisible but critical)
Every audio profile needs a mastering step before encode:
- Measure integrated loudness (EBU R128) via `ffmpeg -af loudnorm` in two-pass mode (measure, then
  apply) — `loudnorm=I=-16:TP=-1.5:LRA=11` for podcast/YouTube; `I=-20:TP=-3:LRA=8`-ish targets for
  audiobook delivery.
- **ACX-style spec note [UNVERIFIED, needs citation check before shipping]:** ACX/retailer specs
  center on RMS loudness (~-18 to -20 dB RMS measured per-channel), peaks under -3 dB, noise floor
  below -60 dB, 44.1 kHz/16-bit WAV deliverables. LUFS and RMS are different meters; the real
  retailer requirement pages (ACX help, Findaway Voices, KDP) should be cited and encoded as a
  named `MasteringProfile` record once verified. Do not hard-code numbers from memory into code.
- A **QC report** (`loudness-report.json`): integrated LUFS, true peak, per-chapter RMS — this is
  what saves a user from an ACX rejection three weeks from now.
**Value: high, zero user-visible cost** — it rides on #1/#2/#4. **Effort: low** — pure ffmpeg
filters + parsing stderr. This is the "amateur vs professional" switch.

### #4 — M4B audiobook upgrade (chapters, tags, delivery WAV)
Extend `AudiobookExporter.ToM4bAsync` rather than replace it:
- FFMETADATA gets `TITLE/ARTIST/ALBUM/DATE/GENRE/COMPATIBLE_BRANDS=itunesMP41` plus a chapter
  title per scene boundary (chunk grouping, see Risks — "episode" concept needed).
- A second output: **spec-conforming delivery WAV** (44.1 kHz/16-bit stereo, normalized) — retailers
  want WAV, not M4B, for submission; M4B is for the user's own library/iPhone.
- Validate against Apple's expectations: M4B = AAC ~64 kbps mono/stereo, one track, chapter atoms.
  Current output uses default AAC settings; pin them.
**Value: high for the audiobook crowd** — this is the paid path (Audible/ACX royalties).
**Effort: low-medium.** The existing chapter-metadata plumbing is already 80% there.

### #5 — MP4 visual-novel episode (chain VideoExport)
Compose: merged episode WAV + ordered scene images (ImageStudio output dir or a manual folder) →
`VideoExportService.ExportAsync` with `Width=1920, Height=1080`, bubbles on via
`BubbleFontPath`. One MP4 per episode. Add title-card in/out via the same concat machinery.
**Value: medium** — YouTube is real but slower to monetize for this audience than podcasts;
and this profile is mostly *already buildable* from the sibling module. **Effort: low** (chain,
don't rebuild). Sequence it after #2: the feed makes the series discoverable; the MP4 makes it
watchable.

### #6 — Social clips: 60s vertical highlights ⭐ WINNER but v1.5
Chain: pick a highlight window (v1: user drags chapter markers; v2: LLM picks dramatic beats from
the annotated script — the `LlmCompletionClient` can score chunk text for "hook-iness") →
ffmpeg `crop=1080:1920` or scene-image slideshow in portrait + ASS-drawn captions from the
annotated script text (the `TextBubbleRenderer` already does styled text overlays).
**Value: high growth lever** (Shorts/TikTok is how serialized fiction finds readers) but it's the
most "creative product" feature — subjective selection quality decides whether it's magic or
slop. **Effort: medium-high.** Ship after the boring profiles are solid.

### #7 — YouTube upload automation. **REJECTED for v1.**
YouTube Data API requires OAuth consent screens, quota management, and video uploads trigger
copyright/Content-ID reviews that can flag AI-generated narrations; an in-app uploader turns
AudioNovelify into a compliance surface. Uploading a file that's already correctly encoded and
titled is a 10-second manual step. Reconsider only as a "share link" deep-link.

### #8 — In-app podcast hosting / direct Spotify-Anch integration. **REJECTED.**
Hosting audio is a CDN + bandwidth + moderation business, not a desktop app feature. The RSS-file
approach (#2) gives every distribution benefit at zero ops cost. Direct API ingestion (Spotify for
Creators) adds account OAuth for no capability gain over feed submission.

### #9 — DRM / watermarking of exports. **REJECTED.**
Wrong product: output is the user's own creative work; DRM protects nobody here.

---

## 4. Architecture Sketch

```
┌─ Uno / UI ────────────────────────────────────────────────────────┐
│  "Publish Pack" pane: pick profiles, output folder, series cover   │
└──────────────┬────────────────────────────────────────────────────┘
               │ enqueues ExportJob (same pattern as RenderQueue)
┌─ Gateway ────▼────────────────────────────────────────────────────┐
│  ExportOrchestrator (new): fan-out profiles → ExportPlan jobs      │
│  EpisodeNotesService (new): LLM show notes / clip scoring via      │
│    existing LlmGateway — reuse, don't fork the client              │
└──────────────┬────────────────────────────────────────────────────┘
               │ pure plans, injectable runners (existing pattern)
┌─ Infrastructure / Distribution (new project) ─────────────────────┐
│  IExportProfile ── M4bProfile · PodcastProfile · Mp4Profile        │
│                   ── VerticalClipProfile (v1.5)                    │
│  MasteringService: loudnorm two-pass + QC report (ffmpeg only)     │
│  RssFeedWriter: feed.xml + enclosure entries (template, no deps)   │
│  ManifestWriter: publish-pack manifest.json + folder layout        │
│  Extends: AudiobookExporter (tags+delivery WAV), AudioMerger input │
└──────────────┬────────────────────────────────────────────────────┘
               │ reads
┌─ Core ───────▼────────────────────────────────────────────────────┐
│  Episode / Chapter records (new), Timeline math, ScriptChunk       │
└────────────────────────────────────────────────────────────────────┘
```

- **New project** `src/AudioNovelify.Distribution` keeps this brainstorm thread's output isolated
  from the sibling threads' edits; it references Core, Infrastructure, VisualExport, Gateway.
- **FFmpeg is the only media dependency** — no new NuGet beyond what's already used
  (FFMpegCore, NAudio). `FfmpegRunner`'s injectable pattern means every profile is unit-testable
  as an argv list without running ffmpeg (the existing test suite already does this).
- **Output folder contract** (per episode):
  ```
  <Series>/<EpNN - Title>/
    epNN.m4b · epNN.mp3 · delivery.wav · epNN.mp4
    feed.xml (series level) · cover.jpg · show-notes.md
    loudness-report.json · manifest.json
  ```
- **UI (Uno)** gets one new view; profiles are data-driven from the registered `IExportProfile`
  list, so v1.5's clip profile adds a checkbox, not a new screen.

### Metadata: series, chapters, show notes
- **Series** needs first-class identity (name, cover, feed GUID, author) — today it lives only in
  `ProjectRow.Name` + `Description`. Add a `SeriesRow` (1 project ↔ 1 series to start; many
  projects per series is a schema migration to defer).
- **Chapters**: derive boundaries from annotated scene/chapter markers in the script (the LLM
  annotator already segments the novel). Episode = chapter-group of N scenes; chunk `Start` times
  from `Timeline.ComputeStarts` give M4B chapter `START/END` directly — the existing
  `AudiobookExporter` contract fits this with no change to Core's math.
- **Show notes**: `EpisodeNotesService` prompts the existing LLM gateway with the episode's
  annotated script → markdown show notes (summary, character list, next-episode teaser) and,
  later, caption text for clips. Deterministic fallback: first/last 3 lines of the episode.

---

## 5. Dependencies & Risks

| Risk | Severity | Mitigation |
|---|---|---|
| **No Series/Episode entity in schema** — everything is a flat project of script lines. Feed GUIDs, episode numbering, and cross-episode enclosures need stable episode identity | High | Add `SeriesRow`/`EpisodeRow` to `NovelDbContext` *additively* (new tables, no column changes to existing ones) so sibling threads aren't disturbed; backfill "1 project = 1 series, episodes = chapter groups" |
| **Sibling module timing** — cover art "from scene images" depends on ImageStudio's output contract; SoundStage may change audio post-processing | Medium | Profiles consume *files on disk* (WAV, PNG/JPG dirs), never module APIs. Define a `SceneImageProvider` interface with a manual-folder implementation for v1 |
| **ffmpeg version drift** — `loudnorm`, ASS caption rendering, and chapter muxing behave differently across builds | Medium | Pin a minimum ffmpeg version in the QC report; run `ffmpeg -version` + a probe job at startup; the existing `IFfmpegLocator` is the hook |
| **Retailer specs change / are misremembered** — ACX-style targets above are marked unverified; LUFS≠RMS confusion causes silent rejections | High | Encode specs in one `MasteringProfile` record with a citation field; ship the QC report so users can check, not just trust |
| **AI-generated audio on YouTube/Spotify policy** — platforms increasingly label or restrict synthetic content; podcasts are permissive today, YouTube less so | Medium | Podcast-first ordering (permissive, no review); put AI-disclosure text in show-notes template so users comply by default |
| **Long encode times block UI** — a 2-hour episode's loudnorm two-pass is minutes | Low | Export jobs go through the existing queue pattern; progress via `IRenderProgress` analogue |
| **Scope creep into hosting** — someone will ask for "publish to Spotify button" | Low | This doc's rejection of #8 is the answer; re-litigate only with a business case |

---

## 6. v1 Scope vs Later

**v1 ("Publish Pack" — ~1 release):**
1. `AudioNovelify.Distribution` project + `IExportProfile` + orchestrator behind the queue.
2. **Podcast profile** (MP3 + ID3 + per-series static `feed.xml`) — the distribution unlock.
3. **Mastering pass** (loudnorm two-pass, podcast target; QC report) — spec-compliance credibility.
4. **M4B upgrade** (full FFMETADATA tags, pinned AAC settings, 44.1 kHz delivery WAV).
5. Additive `SeriesRow`/`EpisodeRow` schema + Uno "Publish Pack" pane with fixed series cover.

**v1.5:** MP4 visual-novel profile chained to VideoExport + scene-image provider; LLM show notes
wired into the pack; cover art from scene images.

**Later:** vertical social clips with LLM highlight selection (#6); multi-episode feed management
(volume/season grouping); YouTube deep-link share (not API upload).

**Not on the roadmap:** hosting, direct platform APIs, DRM.

---

*Sources: internal code only (files listed in §2). External spec figures marked [UNVERIFIED] were
not retrievable this session (search blocked); verify against ACX Help / Findaway Voices /
Apple Podcasts Content Guidelines before encoding in code.*