"""Backend-level unit tests: no server, no network, no real TTS."""
import pytest

from backends import (
    BackendUnavailable,
    DEFAULT_LANGUAGE,
    EdgeBackend,
    QwenBackend,
    SpeakRequest,
    VOICE_TABLE,
    mp3_bytes_to_wav,
)


def test_voice_table_has_vi_defaults():
    assert "vi-VN" in VOICE_TABLE
    assert VOICE_TABLE["vi-VN"]["default"].startswith("vi-VN-")


def test_language_resolution_defaults_to_vi():
    req = SpeakRequest(text="hello")
    assert req.resolved_language() == DEFAULT_LANGUAGE == "vi-VN"


def test_language_inferred_from_voice():
    assert SpeakRequest(text="x", voice="vi-VN-HoaiMyNeural").resolved_language() == "vi-VN"
    assert SpeakRequest(text="x", voice="en-US-GuyNeural").resolved_language() == "en-US"


def test_voice_mapping_by_character_name():
    req = SpeakRequest(text="x", voice="male", language="vi-VN")
    assert req.resolved_voice() == VOICE_TABLE["vi-VN"]["male"]
    # exact id passes through
    assert SpeakRequest(text="x", voice="vi-VN-NamMinhNeural").resolved_voice() == "vi-VN-NamMinhNeural"
    # unknown name falls back to language default
    assert SpeakRequest(text="x", voice="Gonzo", language="vi-VN").resolved_voice() == VOICE_TABLE["vi-VN"]["default"]


def test_edge_status_reports_install_state():
    status = EdgeBackend().status()
    assert isinstance(status.get("available"), bool)
    assert "detail" in status
    if not status["available"]:
        assert "hint" in status and "edge-tts" in status["hint"]


def test_qwen_unavailable_never_raises():
    status = QwenBackend(base_url="http://127.0.0.1:1").status()
    assert status["available"] is False
    assert status.get("requires_local_server") is True


def test_qwen_post_raises_unavailable_when_server_down():
    backend = QwenBackend(base_url="http://127.0.0.1:1")
    with pytest.raises(BackendUnavailable) as exc_info:
        backend.speak(SpeakRequest(text="hello", voice="a", language="en-US"))
    assert exc_info.value.hint  # must carry an actionable hint


def test_qwen_request_contract_shape():
    """The placeholder adapter must send the documented contract keys."""
    import json
    import urllib.request

    captured = {}

    class FakeResponse:
        status = 200
        headers = {"Content-Type": "audio/wav"}

        def __enter__(self):
            return self

        def __exit__(self, *a):
            return False

        def read(self):
            return b"RIFF"

    def fake_urlopen(req, timeout=None):
        captured["url"] = req.full_url
        captured["body"] = json.loads(req.data.decode("utf-8"))
        return FakeResponse()

    import urllib.error
    backend = QwenBackend(base_url="http://qwen.test")
    original = urllib.request.urlopen
    urllib.request.urlopen = fake_urlopen
    try:
        audio, ctype = backend.speak(SpeakRequest(
            text="t", instruct="sad", voice="v1",
            reference_wav="ref.wav", take_seed=99, language="ja-JP"))
    finally:
        urllib.request.urlopen = original

    assert audio == b"RIFF"
    assert ctype == "audio/wav"
    body = captured["body"]
    for key in ("text", "instruct", "voice", "reference_wav", "seed", "language"):
        assert key in body
    assert body["seed"] == 99  # take_seed maps to seed
    assert captured["url"] == "http://qwen.test/tts/speak"


def test_mp3_to_wav_returns_none_on_garbage():
    assert mp3_bytes_to_wav(b"not-an-mp3") is None


def test_speak_request_dataclass_defaults():
    req = SpeakRequest(text="x")
    assert req.instruct == "" and req.prosody is None
    assert req.take_seed is None and req.language == ""
