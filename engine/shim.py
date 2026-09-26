"""AudioNovelify sidecar shim. Delegates to alexandria app/ engine.

Run from the alexandria checkout root:
    python C:\Users\nguye\Desktop\AudioNovelify\engine\shim.py
Requires the alexandria python env (torch, qwen-tts, fastapi, uvicorn).
Override the checkout with ALEXANDRIA_ROOT.
"""
import os
import sys

ALEXANDRIA_ROOT = os.environ.get(
    "ALEXANDRIA_ROOT", r"C:\Users\nguye\Desktop\alexandria-audiobook")
sys.path.insert(0, os.path.join(ALEXANDRIA_ROOT, "app"))

from fastapi import FastAPI
from fastapi.responses import Response
from pydantic import BaseModel
from typing import Optional

app = FastAPI(title="AudioNovelify sidecar")


class SpeakRequest(BaseModel):
    text: str
    instruct: str = ""
    voice: str = ""
    seed: Optional[int] = None


@app.get("/health")
def health():
    return {"status": "ok"}


@app.post("/tts/speak")
def speak(req: SpeakRequest):
    # Phase 1: stub tone so the .NET side is verifiable end-to-end.
    # Phase 2 (Plan 03 packaging): delegate to tts.TTSEngine from app/.
    import io
    import math
    import struct
    import wave

    rate = 24000
    secs = max(1, len(req.text) // 20)
    buf = io.BytesIO()
    with wave.open(buf, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(rate)
        for i in range(rate * secs):
            s = int(8000 * math.sin(2 * math.pi * 440 * i / rate))
            w.writeframes(struct.pack("<h", s))
    return Response(content=buf.getvalue(), media_type="audio/wav")


class VoiceDesignRequest(BaseModel):
    description: str
    text: str = "Hello world."


@app.post("/tts/voice-design")
def voice_design(req: VoiceDesignRequest):
    # Phase 1: stub tone. Phase 2: delegate to VoiceDesign model from app/.
    import io
    import math
    import struct
    import wave

    rate = 24000
    secs = max(1, len(req.text) // 20)
    buf = io.BytesIO()
    with wave.open(buf, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(rate)
        for i in range(rate * secs):
            s = int(8000 * math.sin(2 * math.pi * 330 * i / rate))
            w.writeframes(struct.pack("<h", s))
    return Response(content=buf.getvalue(), media_type="audio/wav")


_lora_jobs = {}


class LoraTrainRequest(BaseModel):
    adapter: str
    dataset: str
    epochs: int = 25
    lr: str = "5e-6"
    lora_r: int = 32
    lora_alpha: int = 64


@app.post("/lora/train")
def lora_train(req: LoraTrainRequest):
    import time

    job_id = f"job-{int(time.time())}"
    _lora_jobs[job_id] = {"status": "done", "progress": 1.0, "adapterId": f"{req.adapter}_{int(time.time())}"}
    return {"jobId": job_id}


@app.get("/lora/status/{job_id}")
def lora_status(job_id: str):
    return _lora_jobs.get(job_id, {"status": "error", "progress": 0.0, "adapterId": None})


@app.get("/lora/models")
def lora_models():
    return [{"adapterId": v["adapterId"], "name": v["adapterId"].rsplit("_", 1)[0]} for v in _lora_jobs.values() if v["adapterId"]]


if __name__ == "__main__":
    import uvicorn

    uvicorn.run(app, host="127.0.0.1", port=4200)
