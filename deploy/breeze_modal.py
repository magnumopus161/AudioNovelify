"""Breeze TTS 2 on Modal: cloning with emotion direction, voice design, and a few built-in voices.

Once:   python -m modal secret create audionovelify-tts TTS_API_KEY=<your key>
Deploy: python -m modal deploy deploy/breeze_modal.py

The model weights and everything generated with this server are for research and
non-commercial use only (BreezeBlue Research and Non-Commercial License).

Languages: English and Chinese.
"""
import modal

MODEL = "breeze-tts-2"
REPO = "BreezeBlue/breeze-tts-2"
SOURCE = "https://github.com/breezeblue-ai/breeze-tts.git"
COMMIT = "a43d19e718b322e1cb3b2aa66f6d37d7945f4b21"

# The model has no preset speakers. Each of these is designed once from its description
# with a fixed seed, then cloned, so one name keeps one voice.
VOICES = {
    "ryan": "A young man with a clear, warm voice.",
    "aiden": "A middle-aged man with a deep, steady voice.",
    "vivian": "A young woman with a bright, clear voice.",
    "serena": "A mature woman with a calm, gentle voice.",
}
# The app's out-of-the-box voice name.
ALIASES = {"coral": "ryan"}
VOICE_SAMPLE = "The morning was quiet, and the streets were still empty when the first train arrived."


def download_weights():
    from huggingface_hub import snapshot_download

    snapshot_download(REPO)


image = (
    modal.Image.debian_slim(python_version="3.12")
    .apt_install("git", "sox", "libsox-dev", "ffmpeg", "libsndfile1")
    .pip_install("torch==2.9.1", "torchaudio==2.9.1")
    .pip_install("qwen-tts==0.1.1", "transformers==4.57.3", "numpy>=2.0", "soundfile>=0.13",
                 "fastapi[standard]")
    .run_commands(f"git clone {SOURCE} /opt/breeze && git -C /opt/breeze checkout {COMMIT}")
    .run_function(download_weights)
)

app = modal.App("audionovelify-breeze", image=image)


@app.function(
    gpu="L4",
    memory=16384,
    timeout=900,
    scaledown_window=300,
    max_containers=1,
    secrets=[modal.Secret.from_name("audionovelify-tts")],
)
@modal.concurrent(max_inputs=8)
@modal.asgi_app()
def web():
    import base64
    import io
    import os
    import secrets
    import sys
    import tempfile
    import threading
    from pathlib import Path

    import numpy as np
    import soundfile as sf
    from fastapi import Depends, FastAPI, HTTPException, Request
    from fastapi.responses import Response
    from huggingface_hub import snapshot_download
    from pydantic import BaseModel

    sys.path.insert(0, "/opt/breeze")
    from breeze_infer.runtime import load_runtime, set_all_seeds, update_generation_config_for_breeze
    from breeze_infer.templates import get_template, prepare_inputs, select_template_name
    from models.fast_streaming import FastBreezeStreamingRuntime, FastStreamingConfig

    tokenizer, model, audio_tokenizer = load_runtime(
        Path(snapshot_download(REPO, local_files_only=True)), device="cuda:0", attn_implementation="eager")
    update_generation_config_for_breeze(model)
    runtime = FastBreezeStreamingRuntime(model, audio_tokenizer, FastStreamingConfig(
        max_new_tokens=1500, max_seq_len=2048, fast_all=None, fast_text_encoder=False,
        fast_backbone_prefill=False, fast_backbone_decode=False, fast_depth_decoder=False,
        fast_codec=False, repetition_penalty=1.1), tokenizer=tokenizer)

    voices = {}
    # One generation at a time: the runtime is single-request.
    lock = threading.Lock()

    def generate(text, instruction="", ref_path="", ref_text="", seed=42):
        request = {"id": "request", "text": text, "speaker": "S0"}
        if instruction.strip():
            request["instruction"] = instruction.strip()
        if ref_path:
            request["ref_audio_path"] = ref_path
            request["ref_text"] = ref_text.strip()
        set_all_seeds(seed)
        inputs = prepare_inputs(
            tokenizer, audio_tokenizer, model, [request], get_template(select_template_name(request)),
            # 4 is the scale the authors recommend when an instruction should be followed.
            guidance_scale=4.0 if "instruction" in request else 1.0,
            guidance_scale_ref=None, guidance_scale_ins=None)
        chunks = [np.asarray(chunk.audio) for chunk in
                  runtime.iter_audio_chunks(inputs, request_id="request", seed=seed)]
        buffer = io.BytesIO()
        sf.write(buffer, np.concatenate(chunks), runtime.sample_rate, format="WAV", subtype="PCM_16")
        return buffer.getvalue()

    def authorize(request: Request):
        sent = request.headers.get("authorization", "").encode()
        expected = f"Bearer {os.environ['TTS_API_KEY']}".encode()
        if not secrets.compare_digest(sent, expected):
            raise HTTPException(401, "invalid API key")

    api = FastAPI(dependencies=[Depends(authorize)])

    class Speech(BaseModel):
        input: str
        voice: str = "ryan"
        model: str = MODEL
        instructions: str = ""
        response_format: str = "wav"
        ref_audio: str = ""
        ref_text: str = ""
        seed: int = 42

    class Design(BaseModel):
        input: str
        instructions: str

    @api.get("/v1/models")
    def list_models():
        return {"object": "list", "data": [{"id": MODEL, "object": "model", "owned_by": "breezeblue"}]}

    @api.get("/v1/audio/voices")
    def list_voices():
        return {"voices": list(VOICES)}

    @api.post("/v1/audio/speech")
    def speech(req: Speech):
        if req.response_format != "wav":
            raise HTTPException(400, "only response_format=wav is supported")
        if not req.input.strip():
            raise HTTPException(400, "input is empty")

        if req.ref_audio:
            if not req.ref_text.strip():
                raise HTTPException(400, "ref_text (the exact transcript of ref_audio) is required")
            # Decoded here so a client string is never treated as a path or a URL.
            try:
                audio, rate = sf.read(io.BytesIO(base64.b64decode(req.ref_audio, validate=True)), dtype="float32")
            except Exception as error:  # noqa: BLE001
                raise HTTPException(400, f"ref_audio is not a base64 audio file: {error}")
            with lock, tempfile.TemporaryDirectory() as directory:
                path = f"{directory}/reference.wav"
                sf.write(path, audio, rate)
                return Response(generate(req.input, req.instructions, path, req.ref_text, req.seed),
                                media_type="audio/wav")

        name = ALIASES.get(req.voice.lower(), req.voice.lower())
        if name not in VOICES:
            raise HTTPException(400, f"unknown voice '{req.voice}'; use one of {', '.join(VOICES)}")
        with lock:
            if name not in voices:
                voices[name] = generate(VOICE_SAMPLE, VOICES[name])
            with tempfile.TemporaryDirectory() as directory:
                path = f"{directory}/reference.wav"
                Path(path).write_bytes(voices[name])
                return Response(generate(req.input, req.instructions, path, VOICE_SAMPLE, req.seed),
                                media_type="audio/wav")

    @api.post("/v1/audio/design")
    def design(req: Design):
        if not req.input.strip() or not req.instructions.strip():
            raise HTTPException(400, "input and instructions are both required")
        with lock:
            return Response(generate(req.input, req.instructions), media_type="audio/wav")

    return api
