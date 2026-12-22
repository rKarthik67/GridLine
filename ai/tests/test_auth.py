import time

import pytest

from app.auth import AuthError, UserContext, sign_header, verify_header

SECRET = "test-shared-secret"


def test_round_trip():
    payload = {"userId": 42, "companyId": 7, "capabilities": ["ai.use"], "exp": int(time.time()) + 3600}
    header = sign_header(payload, SECRET)
    ctx = verify_header(header, SECRET)
    assert isinstance(ctx, UserContext)
    assert ctx.user_id == 42
    assert ctx.company_id == 7
    assert ctx.capabilities == ["ai.use"]


def test_expired_token_rejected():
    payload = {"userId": 1, "companyId": 1, "capabilities": [], "exp": int(time.time()) - 10}
    header = sign_header(payload, SECRET)
    with pytest.raises(AuthError):
        verify_header(header, SECRET)


def test_tampered_payload_rejected():
    payload = {"userId": 1, "companyId": 1, "capabilities": [], "exp": int(time.time()) + 3600}
    header = sign_header(payload, SECRET)
    payload_b64, sig_b64 = header.split(".")

    # Flip a character in the payload segment without re-signing.
    tampered_char = "A" if payload_b64[-1] != "A" else "B"
    tampered_header = payload_b64[:-1] + tampered_char + "." + sig_b64

    with pytest.raises(AuthError):
        verify_header(tampered_header, SECRET)


def test_wrong_secret_rejected():
    payload = {"userId": 1, "companyId": 1, "capabilities": [], "exp": int(time.time()) + 3600}
    header = sign_header(payload, SECRET)
    with pytest.raises(AuthError):
        verify_header(header, "a-different-secret")


def test_malformed_header_rejected():
    with pytest.raises(AuthError):
        verify_header("not-a-valid-header", SECRET)
    with pytest.raises(AuthError):
        verify_header("", SECRET)


def test_has_capability():
    ctx = UserContext(user_id=1, company_id=1, capabilities=["ai.use"])
    assert ctx.has_capability("ai.use")
    assert not ctx.has_capability("admin")

    admin_ctx = UserContext(user_id=1, company_id=1, capabilities=["*"])
    assert admin_ctx.has_capability("anything")
