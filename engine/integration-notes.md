# Engine integration notes (M1 Sidecar Phase 2)

Date: 2026-12-21 · Scope: `engine\` only. No C# edited (sibling threads own
`src\AudioNovelify.Gateway`, `src\AudioNovelify.Infrastructure`, Uno
components). Nothing committed.

## What changed

`engine\shim.py` (sine-wave stub) is replaced by a real engine:

| File | Role |
|---|---|
| `engine\router.py` | FastAPI router; owns HTTP validation, 503/502 policy, headers. Entry point. |
| `engine\backends.py` | Backend registry: `EdgeBackend`, `QwenBackend`, voice mapping table, mp3->wav via ffmpeg. |
| `engine\tests\` | pytest suite (21 tests) — router contract + backend units, no real TTS needed. |
| `engine\shim.py` | **Kept on disk** for reference; no longer the entry point. Delete after the C# sidecar launch arg is repointed (see follow-ups). |

Run: `python engine\router.py` — serves `127.0.0.1:4200` (unchanged default).
Deps: `pip install fastapi uvicorn edge-tts` (httpx needed only for tests).
On this machine all three are now installed (edge-tts 7.4.2, ffmpeg present).

## HTTP contract (unchanged for C# callers)

- `GET /health` — 200 always. Now ADDITIVE fields: `engine_version`,
  `default_backend`, `backends{edge,qwen}` with per-backend availability,
  version, ffmpeg flag, install hints. `{"status":"ok"}` still present, so
  `SidecarProcess.WaitForReadyAsync` is unaffected.
- `POST /tts/speak` — accepts the exact legacy payload
  (`text, instruct, voice, seed, reference_wav`) plus additive
  `backend`, `prosody {rate,pitch,volume}`, `take_seed`, `language`.
  Returns WAV (24 kHz mono, ffmpeg-converted) or raw MP3 with header
  `X-Engine-Note: raw mp3 passthrough...` when ffmpeg is missing.
  Headers `X-Engine-Backend`, `X-Engine-Version` are additive/diagnostic.
- `POST /tts/voice-design` — same shape; edge backend has no design model,
  it picks a language-appropriate table voice (documented limitation).
- `GET /tts/voices` — NEW additive helper: the voice mapping table for a
  future Setup UI.
- `POST /lora/train`, `GET /lora/status/{id}`, `GET /lora/models` — unchanged
  in-memory stub (endpoints deliberately dormant per ROADMAP kill list:
  3s zero-shot cloning made per-character LoRA stop paying rent).

### Failure policy (no silent quality change)

- edge-tts not installed → **503** `{"error":"edge-tts not installed",
  "backend":"edge","install_hint":"pip install edge-tts"}`. Never a sine wave.
- unknown backend → 400 listing valid options.
- empty text/description → 400.
- qwen server down → 503 with `requires_local_server` detail; the adapter
  never crashes the router (status checks are wrapped).
- backend crash → 502 with the exception type/message, never a bare 500.
- `TtsGateway.EnsureSuccessAsync` surfaces the JSON body, so C# error
  messages get the install hint for free.

## Config surface

- Base URL stays `127.0.0.1:4200` default; `TtsGateway`/`SidecarProcess`
  unchanged.
- Backend choice, in priority order:
  1. per-request `backend` field ("edge" | "qwen"),
  2. env `AN_NOVELIFY_TTS_BACKEND` (default "edge"),
  3. env `AN_QWEN_BASE_URL` for the qwen server location
     (default `http://127.0.0.1:8765`).
- Future Setup UI: a "Local TTS engine" dropdown fed by `GET /health`
  (shows installed backends + versions) and `GET /tts/voices` (voice table
  per language, incl. vi-VN defaults). Persist the choice as a settings
  key the Gateway reads to set `AN_NOVELIFY_TTS_BACKEND` when launching the
  sidecar via `SidecarProcess`.

## Qwen backend contract (placeholder adapter)

`QwenBackend` POSTs to `{base_url}/tts/speak` and `{base_url}/tts/voice-design`
with keys `text, instruct, voice, reference_wav, seed (take_seed), language`;
expects raw audio bytes back. `reference_wav` is the 3s zero-shot clone clip
(existing `ReferenceWavPath` plumbing). A real local Qwen3-TTS server must
implement this; until then health reports `available:false,
requires_local_server:true`.

## Wiring follow-ups (NOT done — outside scope)

1. **C# launch path**: whatever starts the sidecar today (`SidecarScriptPath`
   in UI settings points at `engine\shim.py`; e.g.
   `tests\AudioNovelify.UI.Tests\UiServiceTests.cs:36`) must be repointed to
   `engine\router.py`, or add a new persisted setting
   `SidecarScriptPath` → router. Owner: whoever owns app startup wiring.
2. **Voice strings**: the Gateway currently sends friendly names ("Ryan",
   character names). The engine maps names → edge voices via the table and
   falls back to the language default; a Setup UI voice picker could send
   exact edge ids instead (both work today).
3. **`prosody`/`take_seed`/`language` producers**: the M1
   `EmotionProsodyMapper` (Core) can start emitting these fields; the engine
   already consumes them. `TtsGateway.SpeakLocalSidecarAsync` would need an
   additive payload extension to forward them (Gateway thread).
4. **Publish packaging** (`publish\BUILD.txt` bundles `engine/shim.py`):
   packaging must ship `engine\router.py` + `engine\backends.py` and pin
   `fastapi/uvicorn/edge-tts` in the bundled env.
5. `shim.py` deletion after (1) lands.

## Tests

`python -m pytest engine\tests` — 21 tests, green on this machine.
Covers: health backends listing, qwen-unavailable 503, text/description
validation, unknown backend 400, edge-503-with-hint, stubbed success path +
headers, mp3-passthrough note, crash→502 mapping, additive fields flow
(prosody/take_seed/language) + legacy payload compatibility, LoRA contract,
voice table, qwen request-contract shape (take_seed→seed mapping), mp3→wav
garbage handling. Tests skip gracefully when fastapi/httpx are absent.

Live smoke (this machine): health 200 with edge 7.4.2 + ffmpeg true; a real
vi-VN request returned 89,934-byte RIFF WAV in ~57 s (edge-tts cold start
dominates; per-chunk renders after the first will be faster).
