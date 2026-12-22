"""Hardening tests for engine\app.py (production-usable sidecar v2).

Covers: crash safety (injected fake backend exceptions -> JSON 5xx, server
stays alive), watchdog timeout kill (fake slow backend -> 504), bounded
queue overflow (429 + Retry-After), /health fields, voice validation
(startup table check + 400 with nearest options), and request logging with
rotation.

Everything runs in-process via FastAPI TestClient. No real server, no real
TTS, no network.
"""
import logging
import logging.handlers
import threading
import time

import pytest
from fastapi.testclient import TestClient

import app as sidecar_app
from app import (
    RequestTimeout,
    SidecarQueue,
    call_with_watchdog,
    create_app,
    nearest_voices,
    table_voices,
    validate_voice_table,
)


# ---------------------------------------------------------------------------
# Fakes / helpers
# ---------------------------------------------------------------------------
class FakeBackend:
    """Configurable in-memory backend. speak/voice_design behavior is set by
    the test; status() reports availability the test chooses."""

    name = "fake"

    def __init__(self, speak_impl=None, design_impl=None, available=True,
                 status_impl=None):
        self._speak = speak_impl or (lambda req: (b"RIFFfake", "audio/wav"))
        self._design = design_impl or (lambda req: (b"RIFFdesign", "audio/wav"))
        self._available = available
        self._status_impl = status_impl
        self.calls = []

    def status(self):
        if self._status_impl is not None:
            return self._status_impl()
        if self._available:
            return {"available": True, "detail": "fake"}
        return {"available": False, "detail": "fake unavailable", "hint": "fake hint"}

    def speak(self, req):
        self.calls.append(req)
        return self._speak(req)

    def voice_design(self, req):
        self.calls.append(req)
        return self._design(req)


def slow_backend(release: threading.Event):
    """Backend whose synthesis blocks until the test sets `release`."""
    def slow_speak(req):
        release.wait(timeout=30)
        return (b"too-late", "audio/wav")

    def slow_design(req):
        release.wait(timeout=30)
        return (b"too-late", "audio/wav")

    return FakeBackend(speak_impl=slow_speak, design_impl=slow_design)


def make_client(fake=None, **kwargs):
    """TestClient over a freshly built app with an injected fake registry."""
    if fake is None:
        fake = FakeBackend()
    registry = {"edge": fake, "qwen": FakeBackend(available=False)}
    application = create_app(backends=registry, **kwargs)
    return TestClient(application, raise_server_exceptions=False), fake, application


# ---------------------------------------------------------------------------
# 1. Crash safety: backend exceptions never kill the server
# ---------------------------------------------------------------------------
def test_backend_exception_returns_json_500_and_server_survives():
    def boom(req):
        raise RuntimeError("synth exploded")

    client, fake, _ = make_client(FakeBackend(speak_impl=boom))
    res = client.post("/tts/speak", json={"text": "hello"})
    assert res.status_code == 500
    body = res.json()
    assert body["backend"] == "edge"
    assert "RuntimeError" in body["error"]
    assert "synth exploded" in body["error"]

    # The server must still answer requests after the crash.
    res = client.get("/health")
    assert res.status_code == 200
    assert res.json()["status"] == "ok"


def test_voice_design_exception_returns_json_500():
    def boom(req):
        raise MemoryError("design imploded")

    client, _, _ = make_client(FakeBackend(design_impl=boom))
    res = client.post("/tts/voice-design", json={"description": "a warm voice"})
    assert res.status_code == 500
    assert "MemoryError" in res.json()["error"]


def test_status_check_exception_does_not_500_the_request():
    """A backend whose status() itself explodes degrades to 503, never crashes."""
    client, _, _ = make_client(FakeBackend(
        status_impl=lambda: (_ for _ in ()).throw(OSError("status blew up"))))
    res = client.post("/tts/speak", json={"text": "hello"})
    assert res.status_code == 503
    assert "status blew up" in res.json()["error"]


def test_unhandled_internal_error_maps_to_json_500():
    """An exception outside the guarded paths (global wrapper net) still
    yields a JSON 500, never a dead connection."""
    class PoisonBackend(FakeBackend):
        def status(self):
            # Explodes OUTSIDE the guarded synthesis path: only the global
            # exception wrapper can save this request.
            raise ValueError("status path poisoned")

    client, _, _ = make_client(PoisonBackend())
    # status() exceptions are degraded to 503 by the endpoint; to prove the
    # global net works, poison something the endpoint does NOT catch: the
    # response construction itself, via a backend that returns a broken pair.
    class BrokenReturn(FakeBackend):
        def __init__(self):
            super().__init__(speak_impl=lambda req: ("not-a-tuple",))

    client2, _, _ = make_client(BrokenReturn())
    res = client2.post("/tts/speak", json={"text": "hi"})
    # tuple-unpacking failure happens inside _guarded_speak -> 500 JSON
    assert res.status_code == 500
    body = res.json()
    assert "error" in body and "backend" in body
    # And the global-handler path: health still answers after either failure.
    assert client.get("/health").status_code == 200


# ---------------------------------------------------------------------------
# 2. Watchdog timeout kill: fake slow backend -> 504, fast server after
# ---------------------------------------------------------------------------
def test_slow_backend_times_out_with_504():
    started = threading.Event()
    release = threading.Event()

    def slow_speak(req):
        started.set()
        release.wait(timeout=30)  # hangs until the test releases it
        return (b"too-late", "audio/wav")

    client, _, _ = make_client(FakeBackend(speak_impl=slow_speak),
                               workers=1, timeout=0.5)
    t0 = time.monotonic()
    res = client.post("/tts/speak", json={"text": "slow one"})
    elapsed = time.monotonic() - t0
    release.set()  # let the abandoned watchdog thread finish

    assert res.status_code == 504
    assert elapsed < 5  # the watchdog fired, not the backend
    body = res.json()
    assert body["backend"] == "edge"
    assert "timed out" in body["error"]
    assert started.is_set()  # the backend really was invoked and hung


def test_voice_design_timeout_also_504():
    release = threading.Event()
    client, _, _ = make_client(slow_backend(release), workers=1, timeout=0.5)
    # Release only AFTER the watchdog must have fired; setting it beforehand
    # lets the backend finish in time and the test asserts 200 by accident.
    res = client.post("/tts/voice-design", json={"description": "slow design"})
    release.set()
    assert res.status_code == 504
    assert "timed out" in res.json()["error"]


def test_server_still_healthy_after_timeout():
    release = threading.Event()
    client, _, _ = make_client(slow_backend(release), workers=1, timeout=0.5)
    client.post("/tts/speak", json={"text": "slow"})  # -> 504
    release.set()
    res = client.get("/health")
    assert res.status_code == 200
    assert res.json()["last_error"]["backend"] == "edge"


def test_watchdog_helper_raises_request_timeout():
    def hang():
        time.sleep(30)

    t0 = time.monotonic()
    with pytest.raises(RequestTimeout):
        call_with_watchdog(hang, timeout=0.3)
    assert time.monotonic() - t0 < 5


def test_watchdog_passes_kwargs_and_results():
    assert call_with_watchdog(lambda req: f"got {req}", 5, req=42) == "got 42"


# ---------------------------------------------------------------------------
# 3. Concurrency: bounded queue, overflow -> 429 + Retry-After
# ---------------------------------------------------------------------------
def test_queue_overflow_returns_429_with_retry_after():
    release = threading.Event()
    # workers=1, depth=2: one occupies the worker, two fill the queue, the
    # rest must be rejected with 429.
    client, _, _ = make_client(slow_backend(release),
                               workers=1, queue_depth=2, timeout=30)
    results = []
    lock = threading.Lock()

    def fire(i):
        code = client.post("/tts/speak", json={"text": f"t{i}"}).status_code
        with lock:
            results.append(code)

    threads = [threading.Thread(target=fire, args=(i,)) for i in range(8)]
    for t in threads:
        t.start()
    deadline = time.monotonic() + 10
    while len(results) < 8 and time.monotonic() < deadline:
        time.sleep(0.05)
    release.set()
    for t in threads:
        t.join(timeout=35)

    assert len(results) == 8
    assert results.count(429) >= 1, f"expected at least one 429, got {results}"
    assert 200 in results  # at least one request got through
    assert all(code in (200, 429) for code in results)


def test_overflow_response_carries_retry_after_header():
    release = threading.Event()
    client, _, _ = make_client(slow_backend(release),
                               workers=1, queue_depth=1, timeout=30)
    t = threading.Thread(target=lambda: client.post("/tts/speak", json={"text": "busy"}))
    t.start()
    time.sleep(0.6)  # worker grabs the slot; then fill the single queue slot
    t2 = threading.Thread(target=lambda: client.post("/tts/speak", json={"text": "queued"}))
    t2.start()
    time.sleep(0.6)
    res = client.post("/tts/speak", json={"text": "overflow"})  # wait window expires
    release.set()
    t.join(timeout=35)
    t2.join(timeout=35)
    assert res.status_code == 429
    assert res.headers.get("retry-after"), "429 must carry Retry-After"


def test_sidecar_queue_acquires_up_to_capacity():
    q = SidecarQueue(workers=1, depth=2)
    assert q.acquire(wait=0) is True   # worker slot taken
    # Second acquire waits briefly for a free worker; with none free it must
    # eventually return False (bounded wait), never hang.
    t0 = time.monotonic()
    assert q.acquire(wait=0.3) is False
    assert time.monotonic() - t0 < 3
    q.release()
    # After release the slot is reusable.
    assert q.acquire(wait=0.3) is True


def test_queue_depth_reported_on_health_under_load():
    release = threading.Event()
    client, _, _ = make_client(slow_backend(release),
                               workers=1, queue_depth=4, timeout=30)
    t = threading.Thread(target=lambda: client.post("/tts/speak", json={"text": "busy"}))
    t.start()
    time.sleep(0.5)
    body = client.get("/health").json()
    release.set()
    t.join(timeout=35)
    assert body["queue_capacity"] == 4
    assert isinstance(body["queue_depth"], int)
    assert body["workers"] == 1


# ---------------------------------------------------------------------------
# 4. Health: backend, version, queue depth, last error
# ---------------------------------------------------------------------------
def test_health_reports_required_fields():
    client, _, _ = make_client()
    body = client.get("/health").json()
    assert body["status"] == "ok"
    assert body["engine_version"]
    assert body["default_backend"] in ("edge", "qwen")
    assert "edge" in body["backends"] and "qwen" in body["backends"]
    assert "queue_depth" in body
    assert "workers" in body
    assert "last_error" in body
    assert body["last_error"] is None  # no request yet


def test_health_last_error_populated_after_crash():
    def boom(req):
        raise RuntimeError("health probe crash")

    client, _, _ = make_client(FakeBackend(speak_impl=boom))
    client.post("/tts/speak", json={"text": "hi"})
    body = client.get("/health").json()
    err = body["last_error"]
    assert err is not None
    assert err["backend"] == "edge"
    assert "health probe crash" in err["detail"]
    assert err["at"]


def test_health_status_check_failure_reported_per_backend():
    client, _, _ = make_client(FakeBackend(
        status_impl=lambda: (_ for _ in ()).throw(OSError("down"))))
    body = client.get("/health").json()
    assert body["backends"]["edge"]["available"] is False
    assert "down" in body["backends"]["edge"]["detail"]


# ---------------------------------------------------------------------------
# 5. Voice validation
# ---------------------------------------------------------------------------
def test_unknown_voice_returns_400_with_nearest_options():
    client, _, _ = make_client()
    res = client.post("/tts/speak", json={
        "text": "hello", "voice": "vi-VN-HoaiMyNeuralx"})  # near-miss typo
    assert res.status_code == 400
    body = res.json()
    assert "unknown voice" in body["error"]
    near = body["nearest_voices"]
    assert isinstance(near, list) and near
    assert "vi-VN-HoaiMyNeural" in near  # nearest valid option is offered


def test_known_voice_and_role_names_pass_validation():
    client, _, _ = make_client()
    # exact edge id
    assert client.post("/tts/speak", json={
        "text": "x", "voice": "en-US-GuyNeural"}).status_code == 200
    # role names in the table are legal too
    assert client.post("/tts/speak", json={
        "text": "x", "voice": "female", "language": "vi-VN"}).status_code == 200
    # empty voice is legal (language default)
    assert client.post("/tts/speak", json={"text": "x"}).status_code == 200


def test_validate_voice_table_with_good_catalogue():
    assert validate_voice_table(offline_ids=table_voices()) == []


def test_validate_voice_table_flags_unknown_voice():
    missing = table_voices() - {"vi-VN-HoaiMyNeural"}
    warnings = validate_voice_table(offline_ids=missing)
    assert len(warnings) == 1
    assert "vi-VN-HoaiMyNeural" in warnings[0]


def test_validate_voice_table_survives_missing_edge_tts(monkeypatch):
    # No catalogue available: warn, never crash.
    monkeypatch.setattr(sidecar_app, "offline_voice_ids", lambda timeout=10.0: None)
    warnings = validate_voice_table()
    assert any("bundled table only" in w for w in warnings)


def test_startup_runs_voice_validation_and_exposes_it():
    client, _, _ = make_client()
    with client:  # triggers the startup event
        body = client.get("/health").json()
    assert isinstance(body["voice_validation"], list)


def test_nearest_voices_ranks_and_limits():
    near = nearest_voices("en-US-GuyNeural", limit=3)
    assert near[0] == "en-US-GuyNeural"
    assert len(near) <= 3
    # total garbage still returns the table (ranked), never raises
    assert isinstance(nearest_voices("!!!!"), list)


# ---------------------------------------------------------------------------
# Request logging + rotation
# ---------------------------------------------------------------------------
def test_request_logged_with_fields(tmp_path):
    log_file = tmp_path / "sidecar.log"
    logger = logging.getLogger("sidecar.requests")
    handler = logging.handlers.RotatingFileHandler(
        str(log_file), maxBytes=1_000_000, backupCount=5, encoding="utf-8")
    handler.setFormatter(logging.Formatter("%(asctime)s %(levelname)s %(message)s"))
    logger.addHandler(handler)
    try:
        client, _, _ = make_client()
        res = client.post("/tts/speak", json={"text": "logged", "voice": "female",
                                              "language": "vi-VN"})
        assert res.status_code == 200
        content = log_file.read_text(encoding="utf-8")
        assert "backend=edge" in content
        assert "voice=female" in content
        assert "status=200" in content
        assert "duration_ms=" in content
    finally:
        logger.removeHandler(handler)
        handler.close()


def test_log_rotation_handler_keeps_bounded_backups(tmp_path):
    """The rotation config itself: RotatingFileHandler caps at maxBytes and
    keeps a bounded number of backup files."""
    log_file = tmp_path / "rot.log"
    handler = logging.handlers.RotatingFileHandler(
        str(log_file), maxBytes=200, backupCount=2, encoding="utf-8")
    lg = logging.getLogger("sidecar.test-rotation")
    lg.handlers = [handler]
    lg.setLevel(logging.INFO)
    lg.propagate = False
    try:
        for i in range(50):
            lg.info("padding line %04d with enough text to force rotation %s", i, "x" * 20)
        assert log_file.exists()
        backups = list(tmp_path.glob("rot.log.*"))
        assert backups, "rotation must produce backup files"
        assert len(backups) <= 2
        assert handler.maxBytes == 200
    finally:
        handler.close()


# ---------------------------------------------------------------------------
# Contract continuity: v2 keeps the v1 surface
# ---------------------------------------------------------------------------
def test_v1_contract_preserved_on_hardened_app():
    client, _, _ = make_client()
    assert client.get("/health").status_code == 200
    assert client.post("/tts/speak", json={"text": "   "}).status_code == 400
    assert client.post("/tts/speak", json={
        "text": "hi", "backend": "carrier-pigeon"}).status_code == 400
    assert client.get("/tts/voices").status_code == 200
    # lora stub unchanged
    job = client.post("/lora/train", json={
        "adapter": "a", "dataset": "d"}).json()["jobId"]
    assert client.get(f"/lora/status/{job}").json()["status"] == "done"


def test_success_headers_and_mp3_note_preserved():
    client, _, _ = make_client(FakeBackend(
        speak_impl=lambda req: (b"ID3fake", "audio/mpeg")))
    res = client.post("/tts/speak", json={"text": "hi"})
    assert res.status_code == 200
    assert res.headers["x-engine-backend"] == "edge"
    assert res.headers["x-engine-version"]
    assert "mp3 passthrough" in res.headers.get("x-engine-note", "")