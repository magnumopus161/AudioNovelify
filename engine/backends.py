"""TTS backend registry for the AudioNovelify sidecar engine.

Each backend implements:

    name            str                     unique backend id ('edge', 'qwen')
    status()        dict                    {'available': bool, 'detail': str, ...}
    speak(request)  (bytes, str) -> audio bytes + content-type
    voice_design(request) (bytes, str)

The router (router.py) owns HTTP concerns (validation, 503s, headers);
backends own synthesis concerns only.

No silent fallback: a backend that cannot synthesize raises BackendUnavailable
so the router can return an explicit 503 with an install hint.
"""
from __future__ import annotations

import asyncio
import shutil
import subprocess
import tempfile
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Optional

ENGINE_VERSION = "1.0.0"


class BackendUnavailable(RuntimeError):
    """Backend cannot serve this request right now.

    `hint` is a short install/fix instruction surfaced in the HTTP 503 body.
    """

    def __init__(self, message: str, hint: str = ""):
        super().__init__(message)
        self.hint = hint


class BackendError(RuntimeError):
    """Backend attempted synthesis and failed."""


# ---------------------------------------------------------------------------
# Voice mapping table (edge backend)
# ---------------------------------------------------------------------------
# Language -> {role: edge-tts voice id}. Roles: 'default' plus character-name
# overrides. Unknown characters fall back to the language default.
# Keep in sync with ROADMAP i18n §2 / voice-prosody (vi lane on edge-tts).
VOICE_TABLE: dict[str, dict[str, str]] = {
    "en-US": {"default": "en-US-GuyNeural", "male": "en-US-GuyNeural", "female": "en-US-JennyNeural"},
    "en-GB": {"default": "en-GB-RyanNeural", "male": "en-GB-RyanNeural", "female": "en-GB-SoniaNeural"},
    "vi-VN": {"default": "vi-VN-HoaiMyNeural", "male": "vi-VN-NamMinhNeural", "female": "vi-VN-HoaiMyNeural"},
    "zh-CN": {"default": "zh-CN-YunxiNeural", "male": "zh-CN-YunxiNeural", "female": "zh-CN-XiaoxiaoNeural"},
    "ja-JP": {"default": "ja-JP-NanamiNeural", "male": "ja-JP-KeitaNeural", "female": "ja-JP-NanamiNeural"},
    "ko-KR": {"default": "ko-KR-SunHiNeural", "male": "ko-KR-InJoonNeural", "female": "ko-KR-SunHiNeural"},
}

DEFAULT_LANGUAGE = "vi-VN"  # vi lane default per ROADMAP cross-cutting decision 7


@dataclass
class SpeakRequest:
    """Normalized /tts/speak request passed to backends.

    Additive JSON fields (`prosody`, `take_seed`, `language`) are optional and
    default safely so old C# payloads (text/instruct/voice/seed/reference_wav)
    keep working unchanged.
    """

    text: str
    instruct: str = ""
    voice: str = ""
    seed: Optional[int] = None
    reference_wav: Optional[str] = None
    # Additive fields (M1 sidecar contract):
    prosody: Optional[dict[str, Any]] = None  # {'rate': '+0%', 'pitch': '+0Hz', 'volume': '+0%'}
    take_seed: Optional[int] = None
    language: str = ""  # BCP-47; empty -> infer from voice, else vi-VN default

    def resolved_language(self) -> str:
        if self.language:
            return self.language
        # voice strings are edge-style locale names ('vi-VN-HoaiMyNeural', 'vi-VN')
        for lang in sorted(VOICE_TABLE.keys(), key=len, reverse=True):
            if self.voice and self.voice.lower().startswith(lang.lower()):
                return lang
        return DEFAULT_LANGUAGE

    def resolved_voice(self) -> str:
        lang = self.resolved_language()
        table = VOICE_TABLE.get(lang)
        if not table:
            for key, tbl in VOICE_TABLE.items():
                if lang.lower().startswith(key.split("-")[0].lower()):
                    table = tbl
                    lang = key
                    break
        if table is None:
            return self.voice
        # Exact voice id wins; otherwise look up the character-name mapping.
        if self.voice and self.voice in table.values():
            return self.voice
        mapped = table.get(self.voice)
        if mapped:
            return mapped
        return table["default"]


@dataclass
class VoiceDesignRequest:
    description: str
    text: str = "Hello world."
    language: str = DEFAULT_LANGUAGE


def ffmpeg_path() -> Optional[str]:
    return shutil.which("ffmpeg")


def mp3_bytes_to_wav(mp3: bytes, timeout: float = 120.0) -> Optional[bytes]:
    """Convert MP3 -> 24 kHz mono 16-bit WAV via ffmpeg.

    Returns None when ffmpeg is unavailable or conversion fails; callers then
    fall back to MP3 passthrough (noted in the response).
    """
    exe = ffmpeg_path()
    if exe is None or not mp3:
        return None
    with tempfile.TemporaryDirectory(prefix="an-conv-") as tmp:
        src = Path(tmp) / "in.mp3"
        dst = Path(tmp) / "out.wav"
        src.write_bytes(mp3)
        try:
            proc = subprocess.run(
                [exe, "-y", "-loglevel", "error", "-i", str(src),
                 "-ar", "24000", "-ac", "1", "-c:a", "pcm_s16le", str(dst)],
                capture_output=True, timeout=timeout)
        except (subprocess.TimeoutExpired, OSError):
            return None
        if proc.returncode != 0 or not dst.exists():
            return None
        return dst.read_bytes()


# ---------------------------------------------------------------------------
# edge backend
# ---------------------------------------------------------------------------
class EdgeBackend:
    """edge-tts (Microsoft Edge neural voices). Free, offline-installable.

    Synthesis runs as `python -m edge_tts` in a subprocess so a hang or crash
    in edge-tts can never take down the sidecar.
    """

    name = "edge"

    def __init__(self, timeout: float = 120.0):
        self._timeout = timeout

    def status(self) -> dict:
        try:
            import importlib.metadata

            version = importlib.metadata.version("edge-tts")
        except Exception:
            try:
                import edge_tts

                version = getattr(edge_tts, "__version__", "installed")
            except ImportError:
                return {
                    "available": False,
                    "detail": "edge-tts not installed",
                    "hint": "pip install edge-tts",
                }
        return {
            "available": True,
            "version": version,
            "ffmpeg": bool(ffmpeg_path()),
            "detail": "installed" + ("" if ffmpeg_path() else " (no ffmpeg: raw MP3 passthrough)"),
        }

    def speak(self, req: SpeakRequest) -> tuple[bytes, str]:
        voice = req.resolved_voice()
        with tempfile.TemporaryDirectory(prefix="an-edge-") as tmp:
            out = Path(tmp) / "out.mp3"
            cmd = [
                sys_executable(), "-m", "edge_tts",
                "--voice", voice,
                "--text", req.text,
                "--write-media", str(out),
            ]
            if req.prosody:
                rate = str(req.prosody.get("rate", ""))
                if rate:
                    cmd += ["--rate", rate]
                pitch = str(req.prosody.get("pitch", ""))
                if pitch:
                    # edge-tts takes pitch as percentage ('+5Hz' unsupported -> map Hz to %)
                    cmd += ["--pitch", pitch.replace("Hz", "%")]
                volume = str(req.prosody.get("volume", ""))
                if volume:
                    cmd += ["--volume", volume]
            try:
                proc = subprocess.run(cmd, capture_output=True, timeout=self._timeout)
            except subprocess.TimeoutExpired:
                raise BackendError(f"edge-tts timed out after {self._timeout:.0f}s")
            except OSError as ex:
                raise BackendError(f"failed to launch edge-tts: {ex}")
            if proc.returncode != 0 or not out.exists():
                err = (proc.stderr or b"").decode("utf-8", "replace")[:400]
                raise BackendError(f"edge-tts failed (exit {proc.returncode}): {err}")
            mp3 = out.read_bytes()

        wav = mp3_bytes_to_wav(mp3)
        if wav is not None:
            return wav, "audio/wav"
        # No ffmpeg: pass the MP3 through unchanged and say so in the header.
        return mp3, "audio/mpeg"

    def voice_design(self, req: VoiceDesignRequest) -> tuple[bytes, str]:
        # edge-tts has no voice-design model; pick a voice from the table
        # matching the language and synthesize the design text with it.
        table = VOICE_TABLE.get(req.language) or VOICE_TABLE[DEFAULT_LANGUAGE]
        pseudo = SpeakRequest(text=req.text, voice=table["female"], language=req.language)
        audio, ctype = self.speak(pseudo)
        return audio, ctype


# ---------------------------------------------------------------------------
# qwen backend (optional; requires a local Qwen3-TTS server)
# ---------------------------------------------------------------------------
class QwenBackend:
    """Placeholder adapter for a local Qwen3-TTS server.

    Request contract (documented for the server implementer; see
    engine/integration-notes.md):

        POST {base_url}/tts/speak
        {
          "text": "<novel line>",
          "instruct": "<natural-language style instruction, optional>",
          "voice": "<speaker name>",
          "reference_wav": "<path or URL to a 3s reference clip>",  # zero-shot clone
          "seed": <int|null>,        # take_seed maps here for reproducibility
          "language": "<bcp47>"
        }
        -> 200: raw audio bytes (WAV expected) with Content-Type audio/*
        -> 503/4xx: error string body

    VoiceDesign contract:

        POST {base_url}/tts/voice-design
        {"description": "...", "text": "...", "language": "..."}
        -> 200: raw audio bytes

    The backend NEVER crashes the router: status() always answers, and every
    HTTP-level failure becomes BackendUnavailable/BackendError for the router
    to translate.
    """

    name = "qwen"
    DEFAULT_BASE_URL = "http://127.0.0.1:8765"

    def __init__(self, base_url: str = "", timeout: float = 300.0):
        self._base_url = (base_url or self.DEFAULT_BASE_URL).rstrip("/")
        self._timeout = timeout

    def base_url(self) -> str:
        return self._base_url

    def status(self) -> dict:
        try:
            import urllib.request

            with urllib.request.urlopen(self._base_url + "/health", timeout=2) as res:
                if res.status == 200:
                    return {"available": True, "detail": f"local server reachable at {self._base_url}"}
                return {"available": False, "detail": f"server returned HTTP {res.status}"}
        except Exception as ex:
            return {
                "available": False,
                "requires_local_server": True,
                "detail": f"requires local Qwen3-TTS server (not reachable at {self._base_url}: {ex})",
            }

    def _post(self, path: str, payload: dict) -> tuple[bytes, str]:
        import json
        import urllib.error
        import urllib.request

        body = json.dumps(payload).encode("utf-8")
        req = urllib.request.Request(
            self._base_url + path, data=body,
            headers={"Content-Type": "application/json"}, method="POST")
        try:
            with urllib.request.urlopen(req, timeout=self._timeout) as res:
                ctype = res.headers.get("Content-Type", "audio/wav")
                return res.read(), ctype
        except urllib.error.HTTPError as ex:
            raise BackendError(f"qwen server returned HTTP {ex.code}: {ex.read()[:400].decode('utf-8', 'replace')}")
        except Exception as ex:
            raise BackendUnavailable(
                f"qwen backend unavailable: {ex}",
                hint="start a local Qwen3-TTS server implementing the engine/integration-notes.md contract")

    def speak(self, req: SpeakRequest) -> tuple[bytes, str]:
        payload: dict[str, Any] = {
            "text": req.text,
            "instruct": req.instruct,
            "voice": req.voice,
            "reference_wav": req.reference_wav,
            "seed": req.take_seed if req.take_seed is not None else req.seed,
            "language": req.resolved_language(),
        }
        return self._post("/tts/speak", payload)

    def voice_design(self, req: VoiceDesignRequest) -> tuple[bytes, str]:
        payload = {"description": req.description, "text": req.text, "language": req.language}
        return self._post("/tts/voice-design", payload)


# ---------------------------------------------------------------------------
# helpers
# ---------------------------------------------------------------------------
def sys_executable() -> str:
    import sys

    return sys.executable


def run_in_thread(fn, *args, **kwargs):
    """Run a blocking call on a thread (sync FastAPI endpoint helper)."""
    return fn(*args, **kwargs)