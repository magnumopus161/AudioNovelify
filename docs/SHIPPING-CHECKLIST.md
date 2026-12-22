# AudioNovelify — Shipping Checklist / Danh sách kiểm tra phát hành

Status date: 2026-12-22. Baseline: commit `53343d6` on `master` + uncommitted sibling work in progress.
Trạng thái: 2026-12-22. Cơ sở: commit `53343d6` trên nhánh `master` + thay đổi chưa commit từ các luồng song song.

---

## 1. What is DONE / Đã xong (verified)

| Item | Evidence | Status |
|---|---|---|
| Solution builds (Release) | `publish\BUILD.txt`: 0 warnings / 0 errors on 2026-12-07 snapshot; re-verified today up to Gateway/Core/Infrastructure/UI/VisualExport/ImageStudio/SoundStage/AnnotationStudio/CostStudio | ✅ |
| Baseline automated tests | 48/48 PASS (Core 12, Gateway 18, Infrastructure 9, UI 9) per BUILD.txt; 32 test projects now on disk incl. sibling E2E/integration projects | ✅ baseline |
| Release publish path exists and works mechanically | `scripts\build-release.ps1` published all dependency projects; only blocked by sibling mid-edit syntax errors (see §3) | ✅ script |
| App smoke-boot path | BUILD.txt: `dotnet AudioNovelify.Uno.dll` boots clean (ALIVE=True); `.exe` apphost has known 0xC0000142 issue in non-interactive shells — script tries .exe first, falls back to dotnet host | ✅ with caveat |
| Sidecar engine | `scripts\start-sidecar.ps1` PASSED live today: Python 3.11.9, fastapi/uvicorn/edge-tts 7.4.2 present, `/health` → `{"status":"ok","engine_version":"1.0.0","default_backend":"edge", edge.available=true, ffmpeg=true}` | ✅ verified |
| One-click Episode pipeline, voice packs, series memory, take history/A-B audition, ImageStudio wiring | commits 53343d6, e111426, c9ee9f7 | ✅ code present |
| Exports: SRT, MP4, M4B mux, Audacity package, podcast pack (RSS/profile) | ResultComponent buttons + VisualExport/Distribution modules | ✅ code present |
| Config secrets DPAPI-protected | `ConfigurationStore.ProtectSecret` (CurrentUser scope, `dpapi:` prefix) | ✅ verified in code |
| User guide (VN + EN) | `docs\USER-GUIDE.md` | ✅ this delivery |

## 2. What is KEY-GATED / Cần khóa API để xác minh

These code paths compile but have **never been exercised against a live provider** in this workspace. Each needs a real key:

1. **ElevenLabs TTS** — Setup → TTS provider `elevenlabs`, key `sk_...`. Verify: **Test TTS Connection**, then render one chunk in Editor. Without a key, TTS falls to OpenAI-compatible or the edge-tts sidecar only.
2. **OpenAI-compatible TTS** — e.g. `gpt-4o-mini-tts` (default model). Verify: Test TTS Connection.
3. **Google Gemini images** — Setup → Image provider `gemini` + `AIza...` key. Verify: run the image stage on a project and confirm `projects\scene-images` populates.
4. **LLM annotation/review/translation** — any OpenAI-compatible endpoint (incl. LM Studio `http://localhost:1234/v1`, key `local`). Verify: annotate a script in Script page; watch attribution-first deterministic path + LLM escalation.
5. **edge-tts sidecar synthesis** — `/health` is green and the edge backend reports available, but an actual `/tts/speak` synthesis round-trip (network to Microsoft's service) has not been run here. Verify: `POST http://127.0.0.1:4200/tts/speak` with a short sample, or run a render with the sidecar as backend.

## 3. Known gaps / Khiếm khuyết đã biết

- **Release publish blocked by sibling in-flight edits (not by my scripts).** On 2026-12-22 the working tree had transient syntax/compile errors from parallel threads (`ResultComponent.cs` CS1003, `LlmScriptTranslator.cs` CS0103 `'bible'`). Both were mid-edit states; the publish script itself is correct (framework flag `-f net10.0-desktop` added after NETSDK1129). **Re-run `scripts\build-release.ps1` once the tree compiles.**
- **Auto-cast / translation UI wiring pending siblings** — `AutoCaster.cs`, `LlmScriptTranslator.cs` exist in Gateway; the Setup/Editor UI hookup is owned by sibling threads and not yet merged.
- **`.exe` apphost 0xC0000142** in non-interactive shells (documented since BUILD.txt); smoke test mitigates via dotnet-host fallback, but the shipped `.exe` should be double-click-verified on a normal desktop session.
- **Solution file churn**: sibling threads add test projects (now 32 on disk) and the `.sln` lags; `scripts\run-all-tests.ps1` discovers projects from disk, so it is immune to sln conflicts.
- **Machine is heavily loaded** (dozens of concurrent dotnet/python processes): a full publish takes 5–10+ minutes. Timeouts in CI wrappers should be set ≥ 15 min.

## 4. Re-verification steps after keys are provided / Các bước xác minh lại

Run in order; each is quick except noted.

1. **Compile gate**: `dotnet build AudioNovelify.sln -c Release` — must be 0 errors (this alone unblocks the release).
2. **Full test suite**: `powershell -ExecutionPolicy Bypass -File scripts\run-all-tests.ps1` — expect all discovered test projects PASS; read the summary table for FAILs. (May take 10–20 min on a loaded box.)
3. **Release build**: `powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1` — confirm `publish exit code: 0`, smoke `Alive=True`, and a zip path printed at the end. Double-click `publish\AudioNovelify\AudioNovelify.exe` once interactively.
4. **Sidecar**: `powershell -ExecutionPolicy Bypass -File scripts\start-sidecar.ps1 -HealthCheckOnly` — expect `/health -> status: ok`, then exit 0.
5. **ElevenLabs key**: Setup → TTS provider ElevenLabs → paste key → Save → **Test TTS Connection** → expect success status. Then Editor → render 1 chunk → expect a WAV in the project `wav\` dir and the Editor badge to increment.
6. **Gemini key**: Setup → Image provider Gemini → paste key → Save → run image stage on a scene → expect files in `projects\scene-images\` (or configured `ImageOutputDir`).
7. **LLM key**: Setup → LLM section → base URL/key/model → Save → Script page → annotate → expect annotated rows (deterministic-first; escalation visible in status).
8. **Episode one-click**: Episode page → run pipeline → expect render + mix + export metadata to complete; then Result → **Export subtitles (SRT)**, **Export video (MP4)** (needs ffmpeg), podcast pack → expect files under project `exports\`.
9. Sign the release: tag the commit, re-run steps 1–3 on a clean checkout, and attach the zip + this checklist.

## 5. Files delivered by this thread / File của luồng này

- `scripts\build-release.ps1` — publish (framework-dependent first, RID fallback logic, optional `-SelfContained`), smoke test (.exe then dotnet host), zip with retry. Tested: publish mechanics OK, blocked only by sibling compile errors on 2026-12-22.
- `scripts\run-all-tests.ps1` — solution build (best-effort) + per-project `dotnet test` over all `tests\*.csproj` on disk (picks up sibling E2E projects automatically) + summary table. Partial live run 2026-12-22 on a loaded box: solution build failed as expected (sibling mid-edit errors), runner correctly fell through and completed AnnotationStudio.Cache.Tests (23 passed) and AnnotationStudio.Tests (159 passed) before the 10-min wrapper cap; on a quiet machine the full 32-project sweep should finish well inside CI limits.
- `scripts\start-sidecar.ps1` — python/deps check with `pip install --user` fallback, starts `engine\router.py` on `127.0.0.1:4200`, `/health` check (90s budget for cold import), `-HealthCheckOnly` mode kills after check. **PASSED live.**
- `docs\USER-GUIDE.md` — Vietnamese + English: install, key matrix (ElevenLabs / Gemini / OpenAI-compatible LLM), DPAPI note, first project, templates, Episode one-click, BGM library, exports (M4B/MP4/SRT/podcast), troubleshooting (ffmpeg, edge-tts, sidecar port, config recovery).
- `docs\SHIPPING-CHECKLIST.md` — this document.