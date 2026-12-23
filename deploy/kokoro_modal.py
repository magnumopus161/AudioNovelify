"""Kokoro-82M on Modal behind an OpenAI-compatible speech API (English test backend).

Once:   python -m modal secret create audionovelify-tts TTS_API_KEY=<your key>
Deploy: python -m modal deploy deploy/kokoro_modal.py

In AudioNovelify Setup: provider OpenAI-compatible, Base URL <printed url>/v1,
API key <your key>, model kokoro, voice af_heart.
"""
import modal

MODEL = "kokoro"
SAMPLE_RATE = 24000
# American (a*) and British (b*) English voices shipped with Kokoro-82M.
VOICES = [
    "af_heart", "af_alloy", "af_aoede", "af_bella", "af_jessica", "af_kore", "af_nicole",
    "af_nova", "af_river", "af_sarah", "af_sky", "am_adam", "am_echo", "am_eric", "am_fenrir",
    "am_liam", "am_michael", "am_onyx", "am_puck", "am_santa", "bf_alice", "bf_emma",
    "bf_isabella", "bf_lily", "bm_daniel", "bm_fable", "bm_george", "bm_lewis",
]
# The app's out-of-the-box voice name.
ALIASES = {"coral": "af_heart"}


def download_weights():
    from huggingface_hub import snapshot_download

    snapshot_download("hexgrad/Kokoro-82M")


image = (
    modal.Image.debian_slim(python_version="3.11")
    .apt_install("espeak-ng")
    .pip_install("torch==2.8.0", index_url="https://download.pytorch.org/whl/cpu")
    .pip_install(
        "kokoro==0.9.4",
        "soundfile",
        "fastapi[standard]",
        "https://github.com/explosion/spacy-models/releases/download/"
        "en_core_web_sm-3.8.0/en_core_web_sm-3.8.0-py3-none-any.whl",
    )
    .run_function(download_weights)
)

app = modal.App("audionovelify-kokoro", image=image)


@app.function(
    cpu=4,
    memory=4096,
    scaledown_window=300,
    max_containers=2,
    secrets=[modal.Secret.from_name("audionovelify-tts")],
)
@modal.concurrent(max_inputs=4)
@modal.asgi_app()
def web():
    import io
    import os
    import secrets
    import threading

    import numpy as np
    import soundfile as sf
    from fastapi import Depends, FastAPI, HTTPException, Request
    from fastapi.responses import Response
    from kokoro import KPipeline
    from pydantic import BaseModel

    pipelines = {}
    lock = threading.Lock()

    def pipeline(lang):
        if lang not in pipelines:
            pipelines[lang] = KPipeline(lang_code=lang, repo_id="hexgrad/Kokoro-82M")
        return pipelines[lang]

    def authorize(request: Request):
        sent = request.headers.get("authorization", "").encode()
        expected = f"Bearer {os.environ['TTS_API_KEY']}".encode()
        if not secrets.compare_digest(sent, expected):
            raise HTTPException(401, "invalid API key")

    api = FastAPI(dependencies=[Depends(authorize)])

    class Speech(BaseModel):
        input: str
        voice: str = "af_heart"
        model: str = MODEL
        response_format: str = "wav"
        speed: float = 1.0

    @api.get("/v1/models")
    def models():
        return {"object": "list", "data": [{"id": MODEL, "object": "model", "owned_by": "hexgrad"}]}

    @api.get("/v1/audio/voices")
    def voices():
        return {"voices": VOICES}

    @api.post("/v1/audio/speech")
    def speech(req: Speech):
        voice = ALIASES.get(req.voice, req.voice)
        if voice not in VOICES:
            raise HTTPException(400, f"unknown voice '{req.voice}'; use one of {', '.join(VOICES)}")
        if req.response_format != "wav":
            raise HTTPException(400, "only response_format=wav is supported")
        if not req.input.strip():
            raise HTTPException(400, "input is empty")

        # One synthesis at a time per container: the pipeline is shared.
        with lock:
            parts = [np.asarray(audio) for _, _, audio in
                     pipeline(voice[0])(req.input, voice=voice, speed=req.speed)]
        if not parts:
            raise HTTPException(400, "nothing to speak")

        buffer = io.BytesIO()
        sf.write(buffer, np.concatenate(parts), SAMPLE_RATE, format="WAV", subtype="PCM_16")
        return Response(buffer.getvalue(), media_type="audio/wav")

    return api
