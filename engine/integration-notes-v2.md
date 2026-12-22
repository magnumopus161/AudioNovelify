# Engine hardening — integration notes (production-usable sidecar, v2)

Date: 2026-12-22 · Scope: `engine\` only. No C# edited, nothing committed.
Supersedes nothing: `router.py` and the existing `integration-notes.md` stay
as-is; v2 is a drop-in replacement entry point.

## What was added

| File | Role |
|---|---|
| `engine\app.py` | Hardened sidecar server (v2). Same HTTP contract as `router.py` plus crash safety, watchdog, bounded concurrency, health extensions, startup voice validation, rotating request log. New entry point. |
| `engine\tests\test_app_hardening.py` | 27 tests for the v2 behaviors (in-process FastAPI TestClient only — no real server, no real TTS, no network). |

Unchanged: `router.py`, `backends.py`, `shim.py`, `tests\conftest.py`,
`tests\test_backends.py`, `tests\test_router.py` (all 21 v1 tests still green).

Full suite: `python -m pytest engine\tests` → **48 passed** (21 v1 + 27 v2).

## What v2 does

1. **Crash safety.** Every backend call is wrapped: `BackendError`→502,
   `BackendUnavailable`→503, any other exception→500 JSON
   `{"error": "...", "backend": "..."}` — with the exception type and message.
   A global `Exception` handler catches anything that escapes the endpoints,
   so no request path can kill the process or return a bare HTML 500.
   `status()` failures degrade to 503, never crash.
2. **Watchdog.** Each synthesis runs on a bounded thread pool
   (`call_with_watchdog`). Over budget (default **60 s**, env
   `AN_SIDECAR_TIMEOUT`) the caller gets **504**; the hung worker is
   abandoned and `EdgeBackend`'s own subprocess timeout reaps the child.
   The C# side never waits past the watchdog for a stuck edge-tts.
3. **Concurrency.** `AN_SIDECAR_WORKERS` parallel synthesis requests
   (default **2**) plus a waiting queue of `AN_SIDECAR_QUEUE_DEPTH`
   (default **32**). Saturation → **429** with `Retry-After: 2` and a
   `queue_depth` field, so the C# retry/backoff handles it.
4. **Health.** `GET /health` keeps `{"status":"ok"}` (SidecarProcess
   `WaitForReadyAsync` unaffected) and adds: `workers`, `queue_depth`,
   `queue_capacity`, `last_error {backend, detail, at}`, `voice_validation`
   (startup warnings), alongside the existing `engine_version`,
   `default_backend`, `backends{edge,qwen}`.
5. **Voice validation.** At startup the configured `VOICE_TABLE` is checked
   against the edge-tts offline catalogue (`list_voices()`, the same data
   `edge-tts --list-voices` reads; no network, hard-bounded, degrades to
   "bundled table only" warning when edge-tts is absent). At request time an
   unknown `voice` returns **400** with `nearest_voices` (difflib-ranked from
   the table). Empty voice and table role names (`male`, `female`, …) stay
   legal, so existing Gateway payloads are untouched.
6. **Request log.** Every request logs
   `backend=… voice=… text_len=… duration_ms=… status=…` to
   `engine\sidecar.log` via `RotatingFileHandler(maxBytes=1_000_000,
   backupCount=5)`. Path override: `AN_SIDECAR_LOG`. Unwritable location →
   NullHandler, never a crash.

### Config surface (all optional env vars)

`AN_NOVELIFY_TTS_BACKEND` (edge), `AN_QWEN_BASE_URL`, `AN_SIDECAR_WORKERS`
(2), `AN_SIDECAR_QUEUE_DEPTH` (32), `AN_SIDECAR_TIMEOUT` (60), `AN_SIDECAR_LOG`.

## Wiring steps (exact — none done from this thread)

1. **Repoint the launch command.** Wherever the sidecar is started
   (currently `SidecarScriptPath` in UI settings pointing at
   `engine\shim.py`; e.g. `tests\AudioNovelify.UI.Tests\UiServiceTests.cs:36`
   and the app-startup wiring that feeds `SidecarProcess.Start(exe, args)`),
   change the script argument from `engine\router.py` (or `shim.py`) to
   `engine\app.py`. Same interpreter, same `127.0.0.1:4200`, same health URL —
   `SidecarProcess.cs` needs no change.
2. **429 handling in the C# caller.** `TtsGateway.SpeakLocalSidecarAsync`
   (or `EnsureSuccessAsync`) should treat HTTP 429 as retryable: read the
   `Retry-After` header (seconds) and back off; the body also carries
   `queue_depth` for telemetry. Any other non-2xx already flows through the
   existing JSON-error path unchanged.
3. **Optional: surface the new health fields.** A future Setup/diagnostics
   screen can read `workers`, `queue_depth`, `last_error` and
   `voice_validation` from `GET /health` — nothing breaks if ignored.
4. **Packaging.** `publish\BUILD.txt` currently bundles `engine/shim.py`;
   the bundle must ship `engine\app.py` + `engine\backends.py` (and
   `router.py` if kept for reference) and pin `fastapi`, `uvicorn`,
   `edge-tts` in the bundled env. `engine\sidecar.log` should NOT be
   pre-baked (it is created at runtime; the directory must be writable).
5. **Cleanup later.** Once (1) lands and smoke passes, `shim.py` can be
   deleted (pre-existing follow-up) and `router.py` retired or kept as the
   thin legacy entry.

## Gotchas found while building (worth knowing before editing app.py)

- Request-body Pydantic models MUST live at module scope in `app.py`, not
  inside `create_app()`: FastAPI resolves annotations against module
  globals, and class-local models made every POST fail with a 422
  (`req` bound as a query param). The comment in the file says so.
- `call_with_watchdog(fn, ..., req=...)` passes `req` as a **keyword**; any
  shim lambda around a backend method must name its parameter `req`.
- edge-tts `list_voices()` is a coroutine; `offline_voice_ids()` bounds it
  with `asyncio.wait_for` and returns `None` on any failure, so a broken
  edge-tts install can never stall startup.

## Tests

`python -m pytest engine\tests` — 48 passed on this machine (Python 3.11,
fastapi/uvicorn/edge-tts installed). The v2 file covers: backend exception →
JSON 500 + server survives, voice-design exception → 500, `status()` crash →
503, slow backend → 504 (watchdog beats the backend), health-after-timeout,
watchdog unit tests, queue overflow → 429 + `Retry-After` under real thread
load, queue capacity unit tests, health fields incl. `last_error` after a
crash, unknown voice → 400 with nearest options, known/role/empty voice pass,
startup validation + catalogue-missing degradation, `nearest_voices`
ranking, request log content (backend/voice/duration/status), rotation
handler bounded backups, and v1 contract continuity (validation, 400s, LoRA
stub, headers, mp3-passthrough note).

Live smoke not repeated in this thread (baseline notes in
`integration-notes.md` cover the real vi-VN synthesis path); no real TTS is
exercised by the tests.