"""AudioNovelify sidecar engine — production-usable server (v2).

Superset of `router.py` (the v1 contract the C# Gateway consumes). Same
endpoints, same payloads, same failure policy, plus the hardening layer:

  1. Crash safety   — every backend call runs behind a watchdog + global
                      exception wrappers; no backend failure (crash, hang,
                      OSError) can kill the server. A hung edge-tts
                      subprocess is answered with 504 (and the backend's
                      own subprocess timeout reaps the child process).
  2. Voice validation — the configured voice table is validated at startup
                      against the bundled table and, when installed, the
                      offline `edge-tts --list-voices` catalogue; an unknown
                      voice yields a 400 listing the nearest valid options.
  3. Concurrency    — N parallel TTS workers (default 2) over a bounded
                      queue (default depth 32); overflow returns 429 with
                      `Retry-After` so the C# side's retry/backoff kicks in.
  4. Health         — /health reports backend versions, queue depth and the
                      last error. `{"status":"ok"}` stays, so
                      SidecarProcess.WaitForReadyAsync is unaffected.
  5. Request log    — every request (timestamp, backend, voice, duration,
                      status) goes to engine\sidecar.log via a 1 MB-rotating
                      handler (5 backup files kept).

Run:
    python engine\app.py                 # serves 127.0.0.1:4200
Config (env vars, all optional):
    AN_NOVELIFY_TTS_BACKEND   default backend          (default 'edge')
    AN_QWEN_BASE_URL          qwen server URL
    AN_SIDECAR_WORKERS       parallel TTS requests    (default 2)
    AN_SIDECAR_QUEUE_DEPTH   bounded queue depth      (default 32)
    AN_SIDECAR_TIMEOUT       watchdog seconds/request (default 60)
    AN_SIDECAR_LOG           log file path            (default engine\sidecar.log)
"""
from __future__ import annotations

import difflib
import logging
import logging.handlers
import os
import threading
import time
import traceback
from contextlib import asynccontextmanager
from concurrent.futures import Future, ThreadPoolExecutor
from datetime import datetime, timezone
from pathlib import Path
from typing import Optional

from fastapi import FastAPI, Request
from fastapi.responses import JSONResponse, Response
from pydantic import BaseModel

try:  # package-relative first, standalone-script fallback
    from .backends import (
        BackendError,
        BackendUnavailable,
        DEFAULT_LANGUAGE,
        EdgeBackend,
        ENGINE_VERSION,
        QwenBackend,
        SpeakRequest as _BackendSpeakRequest,
        VOICE_TABLE,
        VoiceDesignRequest as _BackendVoiceDesignRequest,
    )
except ImportError:  # pragma: no cover
    from backends import (
        BackendError,
        BackendUnavailable,
        DEFAULT_LANGUAGE,
        EdgeBackend,
        ENGINE_VERSION,
        QwenBackend,
        SpeakRequest as _BackendSpeakRequest,
        VOICE_TABLE,
        VoiceDesignRequest as _BackendVoiceDesignRequest,
    )

# ---------------------------------------------------------------------------
# Configuration
# ---------------------------------------------------------------------------
DEFAULT_BACKEND = os.environ.get("AN_NOVELIFY_TTS_BACKEND", "edge").strip().lower()
QWEN_BASE_URL = os.environ.get("AN_QWEN_BASE_URL", "")

WORKERS = max(1, int(os.environ.get("AN_SIDECAR_WORKERS", "2")))
QUEUE_DEPTH = max(1, int(os.environ.get("AN_SIDECAR_QUEUE_DEPTH", "32")))
REQUEST_TIMEOUT = float(os.environ.get("AN_SIDECAR_TIMEOUT", "60"))
LOG_PATH = Path(os.environ.get(
    "AN_SIDECAR_LOG", str(Path(__file__).resolve().parent / "sidecar.log")))

EDGE_INSTALL_HINT = "pip install edge-tts"

# ---------------------------------------------------------------------------
# Request log: engine\sidecar.log, rotated at ~1 MB (5 backups kept).
# Module-level so any worker thread can log; NullHandler fallback so an
# unwritable location can never take the sidecar down.
# ---------------------------------------------------------------------------
_request_log = logging.getLogger("sidecar.requests")
_app_log = logging.getLogger("sidecar.engine")
for _lg in (_request_log, _app_log):
    _lg.setLevel(logging.INFO)
    _lg.propagate = False
    if not _lg.handlers:
        try:
            _handler: logging.Handler = logging.handlers.RotatingFileHandler(
                str(LOG_PATH), maxBytes=1_000_000, backupCount=5, encoding="utf-8")
        except OSError:  # permissions / odd path: keep serving, drop logs
            _handler = logging.NullHandler()
        _handler.setFormatter(logging.Formatter("%(asctime)s %(levelname)s %(message)s"))
        _lg.addHandler(_handler)


# ---------------------------------------------------------------------------
# Voice validation
# ---------------------------------------------------------------------------
def table_voices() -> set:
    """Every voice id reachable through the configured VOICE_TABLE."""
    ids: set = set()
    for table in VOICE_TABLE.values():
        ids.update(table.values())
    return ids


def offline_voice_ids(timeout: float = 10.0) -> Optional[set]:
    """Voice ids from the edge-tts offline catalogue (`edge-tts
    --list-voices` does exactly this; no synthesis, no audio, no network).
    Returns None when edge-tts is missing or the call fails, so startup can
    still proceed with the bundled table only."""
    try:
        import edge_tts

        try:
            coro = edge_tts.list_voices()
        except TypeError:  # pragma: no cover - older signature takes no args
            coro = edge_tts.list_voices
        try:
            import asyncio

            # The catalogue ships inside the wheel; give the event loop a
            # hard bound so a broken install can never stall startup.
            voices = asyncio.run(asyncio.wait_for(coro, timeout=timeout))
        except RuntimeError:
            # Already inside a running loop (shouldn't happen at startup):
            # fall back to a fresh loop in a thread.
            import concurrent.futures

            def _run():
                import asyncio as _aio

                return _aio.run(asyncio.wait_for(coro, timeout=timeout))

            with concurrent.futures.ThreadPoolExecutor(max_workers=1) as pool:
                voices = pool.submit(_run).result(timeout=timeout + 5)
        return {v["ShortName"] for v in voices if v.get("ShortName")}
    except Exception:
        return None


def validate_voice_table(offline_ids: Optional[set] = None) -> list:
    """Startup check of the configured voice table. Returns human-readable
    warnings (empty when everything checks out). Never raises."""
    warnings: list = []
    try:
        for lang, table in VOICE_TABLE.items():
            if "default" not in table:
                warnings.append(f"voice table entry '{lang}' has no 'default' role")
    except Exception as ex:  # pathological table shapes
        return [f"voice table structure invalid: {ex}"]
    if offline_ids is None:
        offline_ids = offline_voice_ids()
    if offline_ids is None:
        warnings.append(
            "edge-tts voice catalogue unavailable; validated against bundled table only")
        return warnings
    for voice in sorted(table_voices() - offline_ids):
        near = ", ".join(nearest_voices(voice)) or "none"
        warnings.append(
            f"voice table lists '{voice}' missing from the edge-tts catalogue "
            f"(nearest: {near})")
    return warnings


def nearest_voices(voice: str, limit: int = 5) -> list:
    """Nearest known voice ids to an unknown one (difflib ratio ranking)."""
    scored = sorted(table_voices(),
                    key=lambda v: difflib.SequenceMatcher(
                        None, voice.lower(), v.lower()).ratio(),
                    reverse=True)
    return scored[:limit]


# ---------------------------------------------------------------------------
# Watchdog: run a blocking backend call with a hard timeout
# ---------------------------------------------------------------------------
class RequestTimeout(Exception):
    """Backend call exceeded the watchdog budget."""


_WATCHDOG: ThreadPoolExecutor = ThreadPoolExecutor(
    max_workers=4, thread_name_prefix="sidecar-watchdog")


def call_with_watchdog(fn, timeout: float = REQUEST_TIMEOUT, **kwargs):
    """Run fn(**kwargs) on a watchdog thread; on timeout the caller gets
    RequestTimeout. The hung thread is abandoned (a stuck subprocess.run on a
    daemon thread cannot kill the server; EdgeBackend's own subprocess timeout
    is the second line of defense that actually reaps the child process)."""
    future: Future = _WATCHDOG.submit(fn, **kwargs)
    try:
        return future.result(timeout=timeout)
    except TimeoutError:
        future.cancel()
        raise RequestTimeout(f"backend did not respond within {timeout:.0f}s")


# ---------------------------------------------------------------------------
# Bounded concurrency: N parallel workers + bounded waiting queue
# ---------------------------------------------------------------------------
class SidecarQueue:
    """Semaphore-style bounded pool: N running workers plus up to `depth`
    waiting slots. `acquire()` returns False when fully saturated so the
    endpoint can answer 429 + Retry-After."""

    def __init__(self, workers: int = WORKERS, depth: int = QUEUE_DEPTH):
        self._sem = threading.Semaphore(workers)
        self._depth = depth
        self._waiting = 0
        self._lock = threading.Lock()

    def acquire(self, wait: float = 1.0) -> bool:
        """Try to take a worker slot; brief bounded wait absorbs jitter.
        Saturated (> workers running + depth waiting) rejects immediately."""
        deadline = time.monotonic() + wait
        while True:
            with self._lock:
                if self._sem.acquire(blocking=False):
                    return True
            if self._waiting >= self._depth:
                return False  # overflow -> caller answers 429
            with self._lock:
                self._waiting += 1
            got = False
            try:
                got = self._sem.acquire(timeout=0.2)
            finally:
                with self._lock:
                    self._waiting -= 1
            if got:
                return True
            if time.monotonic() >= deadline:
                return False

    def release(self) -> None:
        self._sem.release()

    @property
    def queue_depth(self) -> int:
        with self._lock:
            return self._waiting


# ---------------------------------------------------------------------------
# Shared runtime state (exposed through /health)
# ---------------------------------------------------------------------------
class RuntimeState:
    def __init__(self):
        self._lock = threading.Lock()
        self._last_error: Optional[dict] = None
        self.started_at: float = time.time()
        self.voice_validation: list = []
        self.request_count = 0

    def record_error(self, backend: str, detail: str) -> None:
        with self._lock:
            self._last_error = {
                "backend": backend,
                "detail": detail[:400],
                "at": datetime.now(timezone.utc).isoformat(timespec="seconds"),
            }

    @property
    def last_error(self) -> Optional[dict]:
        with self._lock:
            return dict(self._last_error) if self._last_error else None


# ---------------------------------------------------------------------------
# Request models — module scope on purpose. FastAPI resolves annotations
# against the defining function's module globals, so request-body models
# defined inside create_app() would fail lookup and bind `req` as a query
# parameter (422 on every POST). Keep them here.
# ---------------------------------------------------------------------------
class SpeakRequest(BaseModel):
    text: str
    instruct: str = ""
    voice: str = ""
    seed: Optional[int] = None
    reference_wav: Optional[str] = None
    backend: Optional[str] = None
    prosody: Optional[dict] = None
    take_seed: Optional[int] = None
    language: str = ""


class VoiceDesignRequest(BaseModel):
    description: str
    text: str = "Hello world."
    backend: Optional[str] = None
    language: str = ""


class LoraTrainRequest(BaseModel):
    adapter: str
    dataset: str
    epochs: int = 25
    lr: str = "5e-6"
    lora_r: int = 32
    lora_alpha: int = 64


# ---------------------------------------------------------------------------
# Factory
# ---------------------------------------------------------------------------
def build_backends() -> dict:
    """Backend registry. Edge is always present (status() reports install
    state); qwen is optional and never crashes."""
    return {
        "edge": EdgeBackend(),
        "qwen": QwenBackend(base_url=QWEN_BASE_URL),
    }


def create_app(backends: Optional[dict] = None,
               workers: int = WORKERS,
               queue_depth: int = QUEUE_DEPTH,
               timeout: float = REQUEST_TIMEOUT) -> FastAPI:
    """Build the hardened sidecar app. Tests inject fakes via `backends`
    and shrink workers/depth/timeout for deterministic behavior."""
    state = RuntimeState()

    @asynccontextmanager
    async def _lifespan(_srv):
        # Startup: validate the configured voice table once, before serving.
        state.voice_validation = validate_voice_table()
        for w in state.voice_validation:
            _app_log.warning("voice table: %s", w)
        _app_log.info(
            "sidecar engine v%s started: workers=%d queue_depth=%d timeout=%.0fs",
            ENGINE_VERSION, workers, queue_depth, timeout)
        yield

    app = FastAPI(title="AudioNovelify sidecar engine", lifespan=_lifespan)
    registry = backends if backends is not None else build_backends()
    sidecar_queue = SidecarQueue(workers=workers, depth=queue_depth)

    # --- crash safety: global exception wrapper ----------------------------
    @app.exception_handler(Exception)
    async def _unhandled(request: Request, exc: Exception) -> JSONResponse:
        # Last-resort net: any bug outside the endpoint bodies still produces
        # a JSON 500, never a dead socket or a killed process.
        state.record_error("router", f"{type(exc).__name__}: {exc}")
        _request_log.error("unhandled: %s %s -> %s",
                           request.method, request.url.path, exc)
        _app_log.error("unhandled exception on %s %s:\n%s",
                       request.method, request.url.path,
                       traceback.format_exc())
        return JSONResponse(status_code=500, content={
            "error": f"internal engine error: {type(exc).__name__}: {exc}",
            "backend": "router",
        })

    # --- helpers -----------------------------------------------------------
    def _pick_backend(name: Optional[str]):
        chosen = (name or DEFAULT_BACKEND or "edge").strip().lower()
        return chosen, registry.get(chosen)

    def _unavailable(detail: str, backend: str, hint: str = "",
                     status_code: int = 503) -> JSONResponse:
        body = {"error": detail, "backend": backend}
        if hint:
            body["install_hint"] = hint
        return JSONResponse(status_code=status_code, content=body)

    def _too_many_requests() -> JSONResponse:
        return JSONResponse(
            status_code=429,
            content={"error": "sidecar busy: all synthesis workers and the "
                              f"queue are occupied (depth {sidecar_queue._depth})",
                     "backend": DEFAULT_BACKEND,
                     "queue_depth": sidecar_queue.queue_depth},
            headers={"Retry-After": "2"})

    def _validate_voice(voice: str) -> Optional[JSONResponse]:
        """400 with nearest valid options when the voice is unknown.
        Empty voice and character-name roles in the table stay legal."""
        if not voice:
            return None
        known: set = set()
        for table in VOICE_TABLE.values():
            known.update(table.keys())
            known.update(table.values())
        if voice in known:
            return None
        return JSONResponse(status_code=400, content={
            "error": f"unknown voice '{voice}'",
            "backend": DEFAULT_BACKEND,
            "nearest_voices": nearest_voices(voice),
            "install_hint": "see GET /tts/voices for the full mapping table",
        })

    def _to_backend_request(req: "SpeakRequest") -> _BackendSpeakRequest:
        return _BackendSpeakRequest(
            text=req.text,
            instruct=req.instruct,
            voice=req.voice,
            seed=req.seed,
            reference_wav=req.reference_wav,
            prosody=req.prosody,
            take_seed=req.take_seed,
            language=req.language,
        )

    def _log_request(chosen: str, voice: str, text_len: int,
                     started: float, status_code: int) -> None:
        _request_log.info(
            "backend=%s voice=%s text_len=%d duration_ms=%d status=%d",
            chosen, voice or "-", text_len,
            int((time.time() - started) * 1000), status_code)

    def _guarded_speak(chosen: str, backend, backend_req,
                       started: float) -> Response:
        """Crash-safe + watchdogged + logged synthesis of one speak call."""
        try:
            audio, ctype = call_with_watchdog(
                backend.speak, timeout=timeout, req=backend_req)
        except RequestTimeout:
            state.record_error(chosen, f"timed out after {timeout:.0f}s")
            _log_request(chosen, backend_req.voice, len(backend_req.text or ""),
                         started, 504)
            return JSONResponse(status_code=504, content={
                "error": f"backend '{chosen}' timed out after {timeout:.0f}s; "
                         "the synthesis was abandoned",
                "backend": chosen})
        except BackendUnavailable as ex:
            state.record_error(chosen, str(ex))
            _log_request(chosen, backend_req.voice, len(backend_req.text or ""),
                         started, 503)
            return _unavailable(str(ex), chosen, hint=getattr(ex, "hint", ""))
        except BackendError as ex:
            state.record_error(chosen, f"synthesis failed: {ex}")
            _log_request(chosen, backend_req.voice, len(backend_req.text or ""),
                         started, 502)
            return JSONResponse(status_code=502, content={
                "error": f"backend '{chosen}' synthesis failed: {ex}",
                "backend": chosen})
        except Exception as ex:  # never a bare 500 without context, never a crash
            state.record_error(chosen, f"crashed: {type(ex).__name__}: {ex}")
            _app_log.error("backend '%s' crashed:\n%s", chosen, traceback.format_exc())
            _log_request(chosen, backend_req.voice, len(backend_req.text or ""),
                         started, 500)
            return JSONResponse(status_code=500, content={
                "error": f"backend '{chosen}' crashed: {type(ex).__name__}: {ex}",
                "backend": chosen})
        headers = {"X-Engine-Backend": chosen, "X-Engine-Version": ENGINE_VERSION}
        if ctype == "audio/mpeg":
            headers["X-Engine-Note"] = ("raw mp3 passthrough: ffmpeg not "
                                        "available for mp3->wav conversion")
        _log_request(chosen, backend_req.voice, len(backend_req.text or ""),
                     started, 200)
        return Response(content=audio, media_type=ctype, headers=headers)

    _lora_jobs: dict = {}

    # --- health -------------------------------------------------------------
    @app.get("/health")
    def health() -> dict:
        backends_info = {}
        for name, backend in registry.items():
            try:
                backends_info[name] = backend.status()
            except Exception as ex:  # status() must never crash health
                backends_info[name] = {"available": False,
                                       "detail": f"status check failed: {ex}"}
        return {
            "status": "ok",
            "engine_version": ENGINE_VERSION,
            "default_backend": DEFAULT_BACKEND,
            "backends": backends_info,
            "workers": workers,
            "queue_depth": sidecar_queue.queue_depth,
            "queue_capacity": queue_depth,
            "last_error": state.last_error,
            "voice_validation": state.voice_validation,
        }

    # --- TTS ----------------------------------------------------------------
    @app.post("/tts/speak")
    def speak(req: SpeakRequest) -> Response:
        started = time.time()
        chosen, backend = _pick_backend(req.backend)
        voice, text_len = req.voice, len(req.text or "")

        def reject(resp: JSONResponse) -> Response:
            _log_request(chosen, voice, text_len, started, resp.status_code)
            return resp

        if not req.text or not req.text.strip():
            return reject(_unavailable("text is required", "router", status_code=400))
        if backend is None:
            return reject(_unavailable(
                f"unknown backend '{chosen}' (available: {sorted(registry)})",
                chosen, hint=f"choose one of: {', '.join(sorted(registry))}",
                status_code=400))
        voice_error = _validate_voice(req.voice)
        if voice_error is not None:
            return reject(voice_error)
        try:
            status = backend.status()
        except Exception as ex:
            status = {"available": False, "detail": f"status check failed: {ex}"}
        if not status.get("available"):
            return reject(_unavailable(
                status.get("detail", f"backend '{chosen}' unavailable"),
                chosen, hint=status.get("hint", "")))
        if not sidecar_queue.acquire():
            return reject(_too_many_requests())
        try:
            return _guarded_speak(chosen, backend, _to_backend_request(req), started)
        finally:
            sidecar_queue.release()

    @app.post("/tts/voice-design")
    def voice_design(req: VoiceDesignRequest) -> Response:
        started = time.time()
        chosen, backend = _pick_backend(req.backend)

        def reject(resp: JSONResponse) -> Response:
            _log_request(chosen, "-", 0, started, resp.status_code)
            return resp

        if not req.description or not req.description.strip():
            return reject(_unavailable("description is required", "router",
                                       status_code=400))
        if backend is None:
            return reject(_unavailable(
                f"unknown backend '{chosen}' (available: {sorted(registry)})",
                chosen, status_code=400))
        try:
            status = backend.status()
        except Exception as ex:
            status = {"available": False, "detail": f"status check failed: {ex}"}
        if not status.get("available"):
            return reject(_unavailable(
                status.get("detail", f"backend '{chosen}' unavailable"),
                chosen, hint=status.get("hint", "")))
        if not sidecar_queue.acquire():
            return reject(_too_many_requests())
        try:
            design_req = _BackendVoiceDesignRequest(
                description=req.description, text=req.text, language=req.language)
            try:
                # keyword-compatible shim: call_with_watchdog passes req=
                audio, ctype = call_with_watchdog(
                    lambda req: backend.voice_design(req), timeout=timeout,
                    req=design_req)
            except RequestTimeout:
                state.record_error(chosen, f"timed out after {timeout:.0f}s")
                resp = JSONResponse(status_code=504, content={
                    "error": f"backend '{chosen}' timed out after {timeout:.0f}s",
                    "backend": chosen})
            except BackendUnavailable as ex:
                state.record_error(chosen, str(ex))
                resp = _unavailable(str(ex), chosen, hint=getattr(ex, "hint", ""))
            except BackendError as ex:
                state.record_error(chosen, f"voice-design failed: {ex}")
                resp = JSONResponse(status_code=502, content={
                    "error": f"backend '{chosen}' voice-design failed: {ex}",
                    "backend": chosen})
            except Exception as ex:
                state.record_error(chosen, f"crashed: {type(ex).__name__}: {ex}")
                _app_log.error("voice-design backend '%s' crashed:\n%s",
                               chosen, traceback.format_exc())
                resp = JSONResponse(status_code=500, content={
                    "error": f"backend '{chosen}' crashed: {type(ex).__name__}: {ex}",
                    "backend": chosen})
            if resp.status_code != 200:
                _log_request(chosen, "-", 0, started, resp.status_code)
                return resp
            headers = {"X-Engine-Backend": chosen}
            if ctype == "audio/mpeg":
                headers["X-Engine-Note"] = ("raw mp3 passthrough: ffmpeg not "
                                            "available for mp3->wav conversion")
            _log_request(chosen, "-", 0, started, 200)
            return Response(content=audio, media_type=ctype, headers=headers)
        finally:
            sidecar_queue.release()

    @app.get("/tts/voices")
    def voices() -> dict:
        """Additive helper for a future Setup UI: voice mapping table."""
        return {"default_language": DEFAULT_LANGUAGE, "table": VOICE_TABLE}

    # --- LoRA (dormant contract kept for LoraGateway) -----------------------
    @app.post("/lora/train")
    def lora_train(req: LoraTrainRequest) -> dict:
        job_id = f"job-{int(time.time())}"
        _lora_jobs[job_id] = {
            "status": "done", "progress": 1.0,
            "adapterId": f"{req.adapter}_{int(time.time())}",
        }
        return {"jobId": job_id}

    @app.get("/lora/status/{job_id}")
    def lora_status(job_id: str) -> dict:
        return _lora_jobs.get(job_id,
                              {"status": "error", "progress": 0.0, "adapterId": None})

    @app.get("/lora/models")
    def lora_models() -> list:
        return [
            {"adapterId": v["adapterId"], "name": v["adapterId"].rsplit("_", 1)[0]}
            for v in _lora_jobs.values() if v["adapterId"]
        ]

    # expose internals for tests/diagnostics
    app.state.sidecar_queue = sidecar_queue
    app.state.runtime = state
    app.state.backends = registry
    return app


app = create_app()


def main(host: str = "127.0.0.1", port: int = 4200) -> None:
    import uvicorn

    uvicorn.run(app, host=host, port=port)


if __name__ == "__main__":
    main()