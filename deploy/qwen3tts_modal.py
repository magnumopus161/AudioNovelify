"""Qwen3-TTS on Modal: preset voices, voice design from a description, and cloning from a clip.

Once:   python -m modal secret create audionovelify-tts TTS_API_KEY=<your key>
Deploy: python -m modal deploy deploy/qwen3tts_modal.py

In AudioNovelify Setup: provider OpenAI-compatible, Base URL <printed url>/v1,
API key <your key>, model qwen3-tts, voice Ryan.

Languages: Chinese, English, Japanese, Korean, German, French, Russian, Portuguese, Spanish,
Italian. No Vietnamese.
"""
import modal

MODEL = "qwen3-tts"
REPOS = {
    "preset": "Qwen/Qwen3-TTS-12Hz-1.7B-CustomVoice",
    "design": "Qwen/Qwen3-TTS-12Hz-1.7B-VoiceDesign",
    "clone": "Qwen/Qwen3-TTS-12Hz-1.7B-Base",
}
# The app's out-of-the-box voice name.
ALIASES = {"coral": "Ryan"}


def download_weights():
    from huggingface_hub import snapshot_download

    for repo in REPOS.values():
        snapshot_download(repo)


image = (
    modal.Image.debian_slim(python_version="3.12")
    .apt_install("sox", "libsox-dev", "ffmpeg", "libsndfile1")
    .pip_install("torch==2.8.0", "torchaudio==2.8.0")
    .pip_install("qwen-tts==0.1.1", "fastapi[standard]")
    .run_function(download_weights)
)

app = modal.App("audionovelify-qwen3tts", image=image)


@app.function(
    gpu="L4",
    memory=16384,
    timeout=600,
    scaledown_window=300,
    max_containers=1,
    secrets=[modal.Secret.from_name("audionovelify-tts")],
)
@modal.concurrent(max_inputs=8)
@modal.asgi_app()
def web():
    import base64
    import hashlib
    import io
    import os
    import secrets
    import threading

    import numpy as np
    import soundfile as sf
    import torch
    from fastapi import Depends, FastAPI, HTTPException, Request
    from fastapi.responses import Response
    from pydantic import BaseModel
    from qwen_tts import Qwen3TTSModel

    models = {}
    clone_prompts = {}
    # One generation at a time: the models share one GPU.
    lock = threading.Lock()

    def model(kind):
        if kind not in models:
            models[kind] = Qwen3TTSModel.from_pretrained(
                REPOS[kind], device_map="cuda:0", dtype=torch.bfloat16, attn_implementation="sdpa")
        return models[kind]

    def wav_response(wavs, sample_rate):
        buffer = io.BytesIO()
        sf.write(buffer, np.asarray(wavs[0]), sample_rate, format="WAV", subtype="PCM_16")
        return Response(buffer.getvalue(), media_type="audio/wav")

    def clone_prompt(ref_audio, ref_text):
        key = hashlib.sha256(f"{ref_audio}\0{ref_text}".encode()).hexdigest()
        if key not in clone_prompts:
            # Decoded here so a client string is never treated as a path or a URL.
            try:
                audio, rate = sf.read(io.BytesIO(base64.b64decode(ref_audio, validate=True)), dtype="float32")
            except Exception as error:  # noqa: BLE001
                raise HTTPException(400, f"ref_audio is not a base64 audio file: {error}")
            if audio.ndim > 1:
                audio = audio.mean(axis=1)
            if len(clone_prompts) >= 64:
                clone_prompts.clear()
            clone_prompts[key] = model("clone").create_voice_clone_prompt(
                ref_audio=(audio, rate),
                ref_text=ref_text or None,
                x_vector_only_mode=not ref_text,
            )
        return clone_prompts[key]

    def authorize(request: Request):
        sent = request.headers.get("authorization", "").encode()
        expected = f"Bearer {os.environ['TTS_API_KEY']}".encode()
        if not secrets.compare_digest(sent, expected):
            raise HTTPException(401, "invalid API key")

    api = FastAPI(dependencies=[Depends(authorize)])

    class Speech(BaseModel):
        input: str
        voice: str = "Ryan"
        model: str = MODEL
        instructions: str = ""
        language: str = "Auto"
        response_format: str = "wav"
        ref_audio: str = ""
        ref_text: str = ""

    class Design(BaseModel):
        input: str
        instructions: str
        language: str = "Auto"

    @api.get("/v1/models")
    def list_models():
        return {"object": "list", "data": [{"id": MODEL, "object": "model", "owned_by": "qwen"}]}

    @api.get("/v1/audio/voices")
    def voices():
        with lock:
            return {"voices": model("preset").get_supported_speakers()}

    @api.post("/v1/audio/speech")
    def speech(req: Speech):
        if req.response_format != "wav":
            raise HTTPException(400, "only response_format=wav is supported")
        if not req.input.strip():
            raise HTTPException(400, "input is empty")

        with lock:
            if req.ref_audio:
                return wav_response(*model("clone").generate_voice_clone(
                    text=req.input,
                    language=req.language,
                    voice_clone_prompt=clone_prompt(req.ref_audio, req.ref_text),
                ))

            preset = model("preset")
            voice = ALIASES.get(req.voice.lower(), req.voice)
            speakers = {name.lower(): name for name in preset.get_supported_speakers()}
            if voice.lower() not in speakers:
                raise HTTPException(400, f"unknown voice '{req.voice}'; use one of {', '.join(speakers.values())}")
            return wav_response(*preset.generate_custom_voice(
                text=req.input,
                language=req.language,
                speaker=speakers[voice.lower()],
                instruct=req.instructions,
            ))

    @api.post("/v1/audio/design")
    def design(req: Design):
        if not req.input.strip() or not req.instructions.strip():
            raise HTTPException(400, "input and instructions are both required")
        with lock:
            return wav_response(*model("design").generate_voice_design(
                text=req.input, language=req.language, instruct=req.instructions))

    return api
