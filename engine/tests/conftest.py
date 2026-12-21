"""Shared fixtures: make `engine\` importable, skip gracefully without deps."""
import sys
from pathlib import Path

import pytest

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

router = pytest.importorskip(
    "router",
    reason="fastapi/uvicorn not installed; engine router tests skipped "
           "(pip install fastapi uvicorn edge-tts)",
)

if not router.DEPS_AVAILABLE:
    pytest.skip("fastapi deps missing or broken", allow_module_level=True)


@pytest.fixture()
def client():
    """In-process TestClient against the router's FastAPI app."""
    try:
        from fastapi.testclient import TestClient
    except ImportError:
        pytest.skip("httpx unavailable for fastapi TestClient")
    return TestClient(router.app)
