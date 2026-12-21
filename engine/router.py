"""AudioNovelify sidecar engine router.

Replaces the sine-wave shim. Exposes the same HTTP contract the C# Gateway
expects (SidecarProcess health checks, TtsGateway /tts/speak +
/tts/voice-design, LoraGateway /lora/*) at 127.0.0.1:4200 by default.

Backend selection:
  * per-request `backend` field (additive; absent -> default),
  * env var  AN_NOVELIFY_TTS_BACKEND  (default 'edge'),
  * env var  AN_QWEN_BASE_URL         (qwen server location, optional).

Failure policy: never fall back to a sine wave. If the chosen backend cannot
synthesize, the router returns 503 with a machine-readable JSON body:
  {"error": "...", "backend": "...", "install_hint": "pip install edge-tts"}

Run:
  python engine\router.py            # serves 127.0.0.1:4200
Requires: fastapi + uvicorn (plus `pip install edge-tts` for the edge backend).
"""
from __future__ import annotations

import os
import time
from typing import Optional

try:
    from fastapi import FastAPI, Response
    from fastapi.responses import JSONResponse
    from pydantic import BaseModel

    DEPS_AVAILABLE = True
except ImportError:  # pragma: no cover
    DEPS_AVAILABLE = False

try:
    from .backends import (
        BackendError,
        BackendUnavailable,
        EdgeBackend,
        QwenBackend,
        SpeakRequest as _BackendSpeakRequest,
        VoiceDesignRequest as _BackendVoiceDesignRequest,
        ENGINE_VERSION,
        VOICE_TABLE,
        DEFAULT_LANGUAGE,
    )
except ImportError:  # pragma: no cover
    from backends import (
        BackendError,
        BackendUnavailable,
        EdgeBackend,
        QwenBackend,
        SpeakRequest as _BackendSpeakRequest,
        VoiceDesignRequest as _BackendVoiceDesignRequest,
        ENGINE_VERSION,
        VOICE_TABLE,
        DEFAULT_LANGUAGE,
    )

DEFAULT_BACKEND = os.environ.get("AN_NOVELIFY_TTS_BACKEND", "edge").strip().lower()
QWEN_BASE_URL = os.environ.get("AN_QWEN_BASE_URL", "")

EDGE_INSTALL_HINT = "pip install edge-tts"


def build_backends() -> dict:
    """Construct the backend registry. Edge is always present (its status()
    reports installation state); qwen is optional and never crashes."""
    return {
        "edge": EdgeBackend(),
        "qwen": QwenBackend(base_url=QWEN_BASE_URL),
    }


_backends = build_backends()

if DEPS_AVAILABLE:

    # ------------------------------------------------------------------
    # Request models (additive fields keep every existing payload valid)
    # ------------------------------------------------------------------
    class SpeakRequest(BaseModel):
        text: str
        instruct: str = ""
        voice: str = ""
        seed: Optional[int] = None
        reference_wav: Optional[str] = None
        # Additive M1 contract fields:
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

    app = FastAPI(title="AudioNovelify sidecar engine")

    # In-memory LoRA job stub (endpoints kept dormant per ROADMAP kill list:
    # 3s zero-shot cloning made per-character LoRA stop paying rent).
    _lora_jobs: dict = {}

    def _pick_backend(name: Optional[str]):
        chosen = (name or DEFAULT_BACKEND or "edge").strip().lower()
        return chosen, _backends.get(chosen)

    def _unavailable_response(detail: str, backend: str, hint: str = "",
                              status_code: int = 503) -> JSONResponse:
        body = {"error": detail, "backend": backend}
        if hint:
            body["install_hint"] = hint
        return JSONResponse(status_code=status_code, content=body)

    def _to_backend_request(req: SpeakRequest) -> _BackendSpeakRequest:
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

    # ------------------------------------------------------------------
    # Health
    # ------------------------------------------------------------------
    @app.get("/health")
    def health() -> dict:
        backends = {}
        for name, backend in _backends.items():
            try:
                backends[name] = backend.status()
            except Exception as ex:  # status() must never crash health
                backends[name] = {"available": False, "detail": f"status check failed: {ex}"}
        return {
            "status": "ok",
            "engine_version": ENGINE_VERSION,
            "default_backend": DEFAULT_BACKEND,
            "backends": backends,
        }

    # ------------------------------------------------------------------
    # TTS
    # ------------------------------------------------------------------
    @app.post("/tts/speak")
    def speak(req: SpeakRequest) -> Response:
        if not req.text or not req.text.strip():
            return _unavailable_response("text is required", "router", status_code=400)

        chosen, backend = _pick_backend(req.backend)
        if backend is None:
            return _unavailable_response(
                f"unknown backend '{chosen}' (available: {sorted(_backends)})",
                chosen, hint=f"choose one of: {', '.join(sorted(_backends))}",
                status_code=400)

        status = backend.status()
        if not status.get("available"):
            return _unavailable_response(
                status.get("detail", f"backend '{chosen}' unavailable"),
                chosen, hint=status.get("hint", ""))

        try:
            audio, ctype = backend.speak(_to_backend_request(req))
        except BackendUnavailable as ex:
            return _unavailable_response(str(ex), chosen, hint=getattr(ex, "hint", ""))
        except BackendError as ex:
            return JSONResponse(status_code=502, content={
                "error": f"backend '{chosen}' synthesis failed: {ex}",
                "backend": chosen})
        except Exception as ex:  # never surface a bare 500 without context
            return JSONResponse(status_code=502, content={
                "error": f"backend '{chosen}' crashed: {type(ex).__name__}: {ex}",
                "backend": chosen})

        headers = {"X-Engine-Backend": chosen, "X-Engine-Version": ENGINE_VERSION}
        if ctype == "audio/mpeg":
            headers["X-Engine-Note"] = ("raw mp3 passthrough: ffmpeg not available "
                                        "for mp3->wav conversion")
        return Response(content=audio, media_type=ctype, headers=headers)

    @app.post("/tts/voice-design")
    def voice_design(req: VoiceDesignRequest) -> Response:
        if not req.description or not req.description.strip():
            return _unavailable_response("description is required", "router",
                                          status_code=400)
        chosen, backend = _pick_backend(req.backend)
        if backend is None:
            return _unavailable_response(
                f"unknown backend '{chosen}' (available: {sorted(_backends)})",
                chosen, status_code=400)
        status = backend.status()
        if not status.get("available"):
            return _unavailable_response(
                status.get("detail", f"backend '{chosen}' unavailable"),
                chosen, hint=status.get("hint", ""))
        try:
            audio, ctype = backend.voice_design(
                _BackendVoiceDesignRequest(
                    description=req.description, text=req.text, language=req.language))
        except BackendUnavailable as ex:
            return _unavailable_response(str(ex), chosen, hint=getattr(ex, "hint", ""))
        except BackendError as ex:
            return JSONResponse(status_code=502, content={
                "error": f"backend '{chosen}' voice-design failed: {ex}",
                "backend": chosen})
        except Exception as ex:
            return JSONResponse(status_code=502, content={
                "error": f"backend '{chosen}' crashed: {type(ex).__name__}: {ex}",
                "backend": chosen})
        return Response(content=audio, media_type=ctype,
                        headers={"X-Engine-Backend": chosen})

    @app.get("/tts/voices")
    def voices() -> dict:
        """Additive helper for a future Setup UI: voice mapping table."""
        return {"default_language": DEFAULT_LANGUAGE, "table": VOICE_TABLE}

    # ------------------------------------------------------------------
    # LoRA (contract kept for LoraGateway; dormant per ROADMAP kill list)
    # ------------------------------------------------------------------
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


def main(host: str = "127.0.0.1", port: int = 4200) -> None:
    if not DEPS_AVAILABLE:
        raise SystemExit(
            "fastapi/uvicorn are required to run the engine router. "
            "Install with: pip install fastapi uvicorn edge-tts")
    import uvicorn

    uvicorn.run(app, host=host, port=port)


if __name__ == "__main__":
    main()
