"""Router contract tests: validation + 503 paths, no real TTS required.

Run: python -m pytest engine\tests
Every test here avoids real synthesis by stubbing backend.speak/voice_design
or by targeting a backend whose status() reports unavailable.
"""
import pytest


def test_health_lists_backends_and_versions(client):
    res = client.get("/health")
    assert res.status_code == 200
    body = res.json()
    assert body["status"] == "ok"
    assert body["engine_version"]
    assert body["default_backend"] in ("edge", "qwen")
    assert "edge" in body["backends"]
    assert "qwen" in body["backends"]
    # each backend entry reports availability, not a crash
    for info in body["backends"].values():
        assert isinstance(info.get("available"), bool)
        assert "detail" in info


def test_qwen_reports_unavailable_without_local_server(client, monkeypatch):
    import router as r
    from backends import QwenBackend

    # Point qwen at a dead port so status() must report unavailable.
    r._backends["qwen"] = QwenBackend(base_url="http://127.0.0.1:1")
    try:
        res = client.get("/health")
        qwen = res.json()["backends"]["qwen"]
        assert qwen["available"] is False
        assert "requires_local_server" in qwen or "not reachable" in qwen["detail"]

        res = client.post("/tts/speak", json={"text": "hello", "backend": "qwen"})
        assert res.status_code == 503
        body = res.json()
        assert body["backend"] == "qwen"
        assert "error" in body
    finally:
        r._backends["qwen"] = QwenBackend(base_url=r.QWEN_BASE_URL)


def test_speak_requires_text(client):
    res = client.post("/tts/speak", json={"text": "   "})
    assert res.status_code == 400
    assert "text" in res.json()["error"].lower()


def test_speak_unknown_backend_400(client):
    res = client.post("/tts/speak", json={"text": "hi", "backend": "carrier-pigeon"})
    assert res.status_code == 400
    body = res.json()
    assert body["backend"] == "carrier-pigeon"
    assert "unknown backend" in body["error"]
    assert "install_hint" in body  # lists valid options


def test_voice_design_requires_description(client):
    res = client.post("/tts/voice-design", json={"description": ""})
    assert res.status_code == 400


def test_speak_edge_uninstalled_or_stubbed(client, monkeypatch):
    """Without real TTS: edge-tts missing -> 503 with install hint;
    edge-tts installed -> stub speak() and check wiring."""
    import router as r
    from backends import EdgeBackend

    backend = r._backends["edge"]
    monkeypatch.setattr(backend, "status", lambda: {"available": False,
                                                    "detail": "edge-tts not installed",
                                                    "hint": "pip install edge-tts"})
    res = client.post("/tts/speak", json={"text": "hello"})
    assert res.status_code == 503
    body = res.json()
    assert body["backend"] == "edge"
    assert body["install_hint"] == "pip install edge-tts"

    # Now pretend edge works: stub synthesis, assert contract + headers.
    monkeypatch.setattr(backend, "status",
                        lambda: {"available": True, "version": "test"})
    monkeypatch.setattr(backend, "speak",
                        lambda req: (b"RIFFfake-wav-bytes", "audio/wav"))
    res = client.post("/tts/speak", json={"text": "hello"})
    assert res.status_code == 200
    assert res.content == b"RIFFfake-wav-bytes"
    assert res.headers["content-type"].startswith("audio/wav")
    assert res.headers["x-engine-backend"] == "edge"
    assert "x-engine-note" not in res.headers  # only set for mp3 passthrough


def test_mp3_passthrough_noted(client, monkeypatch):
    import router as r
    from backends import EdgeBackend

    backend = r._backends["edge"]
    monkeypatch.setattr(backend, "status", lambda: {"available": True})
    monkeypatch.setattr(backend, "speak",
                        lambda req: (b"ID3fake-mp3", "audio/mpeg"))
    res = client.post("/tts/speak", json={"text": "hello"})
    assert res.status_code == 200
    assert res.headers["content-type"].startswith("audio/mpeg")
    assert "mp3 passthrough" in res.headers.get("x-engine-note", "")


def test_backend_crash_maps_to_502_not_500(client, monkeypatch):
    import router as r
    from backends import EdgeBackend

    backend = r._backends["edge"]
    monkeypatch.setattr(backend, "status", lambda: {"available": True})

    def boom(req):
        raise RuntimeError("synth exploded")

    monkeypatch.setattr(backend, "speak", boom)
    res = client.post("/tts/speak", json={"text": "hello"})
    assert res.status_code == 502
    assert "exploded" in res.json()["error"]


def test_additive_fields_accepted(client, monkeypatch):
    """prosody / take_seed / language must flow into the backend request,
    and legacy payloads (no additive fields) must still validate."""
    from backends import EdgeBackend
    import router as r

    captured = {}

    class Stub:
        def status(self):
            return {"available": True}

        def speak(self, req):
            captured["req"] = req
            return (b"x", "audio/wav")

    r._backends["edge"] = Stub()
    try:
        res = client.post("/tts/speak", json={
            "text": "chao ban",
            "instruct": "warm",
            "voice": "HoaiMy",
            "seed": 7,
            "reference_wav": None,
            "backend": "edge",
            "prosody": {"rate": "+10%", "pitch": "+2Hz"},
            "take_seed": 42,
            "language": "vi-VN",
        })
        assert res.status_code == 200
        req = captured["req"]
        assert req.text == "chao ban"
        assert req.prosody == {"rate": "+10%", "pitch": "+2Hz"}
        assert req.take_seed == 42
        assert req.language == "vi-VN"

        # Legacy C# payload (no additive fields at all) must pass validation.
        res = client.post("/tts/speak", json={
            "text": "legacy", "instruct": "", "voice": "Ryan",
            "seed": None, "reference_wav": None})
        assert res.status_code == 200
        assert captured["req"].language == ""
    finally:
        r._backends["edge"] = EdgeBackend()


def test_lora_contract_still_works(client):
    res = client.post("/lora/train", json={
        "adapter": "a1", "dataset": "d", "epochs": 2,
        "lr": "5e-6", "lora_r": 32, "lora_alpha": 64})
    assert res.status_code == 200
    job_id = res.json()["jobId"]

    res = client.get(f"/lora/status/{job_id}")
    assert res.status_code == 200
    body = res.json()
    assert body["status"] == "done"
    assert body["progress"] == 1.0
    assert body["adapterId"]

    res = client.get("/lora/models")
    assert res.status_code == 200
    assert any(m["adapterId"] == body["adapterId"] for m in res.json())

    res = client.get("/lora/status/does-not-exist")
    assert res.status_code == 200
    assert res.json()["status"] == "error"


def test_voices_table_endpoint(client):
    res = client.get("/tts/voices")
    assert res.status_code == 200
    body = res.json()
    assert body["default_language"] == "vi-VN"
    assert "vi-VN" in body["table"]

