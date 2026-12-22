"""
Preconic Assistant — One-click Demo Launcher (developer view)
=============================================================
Same idea as hpm-ai-demo's demo.py: one command starts the assistant and opens a full chat
page in the browser — sign in, pick a project, ask, see chat history. This view also shows
the pipeline for every answer (status steps, tools, citations, timings, tokens).

    python demo.py                    # default: Claude Sonnet (AZURE_CLAUDE_MODEL in ai/.env)
    python demo.py --model opus       # Claude Opus (AZURE_OPUS_MODEL)
    python demo.py --model claude     # Claude Sonnet (AZURE_CLAUDE_MODEL)
    python demo.py --model gpt        # Azure OpenAI deployment (AZURE_OPENAI_DEPLOYMENT)
    python demo.py --model ollama     # local Ollama model
    python demo.py --model lmstudio   # local LM Studio model

Opens http://localhost:8001 in your browser automatically.
For the clean executive view (no pipeline details) run demo2.py instead.

What it needs running:
  - the PreconicAI .NET API (default http://localhost:5080) with Ai:Enabled / Ai:BaseUrl /
    Ai:SharedSecret set (see ai/README.md), and the AI turned on for your company;
  - the ai service on http://127.0.0.1:8000 — started for you with the chosen --model if it
    isn't already running (pass --no-start to never start it).

Everything goes through the real .NET API, exactly like the web app: you sign in with your
PreconicAI user, the API checks your access, and the assistant only sees projects you can open.
"""
from __future__ import annotations

import argparse
import json
from contextlib import asynccontextmanager
import os
import subprocess
import sys
import threading
import time
import webbrowser
from pathlib import Path

import httpx
import uvicorn
from fastapi import FastAPI, Request
from fastapi.responses import HTMLResponse, Response, StreamingResponse

HERE = Path(__file__).resolve().parent
STATIC = HERE / "demo_static" / "chat.html"

# --model choice -> LLM_PROVIDER for the ai service (same choices as the HPM demo)
MODELS = {
    "claude": ("claude", "Claude Sonnet (AZURE_CLAUDE_MODEL)"),
    "opus": ("opus", "Claude Opus (AZURE_OPUS_MODEL)"),
    "gpt": ("azure-openai", "Azure OpenAI (AZURE_OPENAI_DEPLOYMENT)"),
    "ollama": ("ollama", "Ollama (local)"),
    "lmstudio": ("lmstudio", "LM Studio (local)"),
}

# Hop-by-hop / length headers that must not be copied when proxying.
_SKIP_HEADERS = {"host", "content-length", "connection", "keep-alive", "transfer-encoding", "accept-encoding", "upgrade"}


def build_app(api_url: str, ai_url: str, app_url: str, exec_mode: bool, title: str) -> FastAPI:
    """A tiny web server: serves the demo page and forwards /api/* to the PreconicAI .NET API
    (same origin for the browser, so no CORS setup is needed)."""
    api_base = api_url.rstrip("/")
    client = httpx.AsyncClient(timeout=httpx.Timeout(180.0, connect=10.0))

    @asynccontextmanager
    async def lifespan(_app: FastAPI):
        yield
        await client.aclose()

    demo = FastAPI(title=title, docs_url=None, redoc_url=None, lifespan=lifespan)

    @demo.get("/", response_class=HTMLResponse)
    async def index():
        cfg = {"mode": "exec" if exec_mode else "dev", "title": title, "appUrl": app_url.rstrip("/")}
        html = STATIC.read_text(encoding="utf-8")
        return html.replace("/*__DEMO_CONFIG__*/{}", json.dumps(cfg))

    @demo.get("/demo/health")
    async def demo_health():
        """Which model the ai service is running (for the badge) and whether the API is up."""
        out = {"api": False, "ai": None}
        try:
            r = await client.get(f"{api_base}/api/health", timeout=5)
            out["api"] = r.status_code == 200
        except httpx.HTTPError:
            pass
        try:
            r = await client.get(f"{ai_url.rstrip('/')}/health", timeout=5)
            out["ai"] = r.json()
        except (httpx.HTTPError, ValueError):
            pass
        return out

    @demo.api_route("/api/{path:path}", methods=["GET", "POST", "PUT", "PATCH", "DELETE"])
    async def proxy(path: str, request: Request):
        headers = {k: v for k, v in request.headers.items() if k.lower() not in _SKIP_HEADERS}
        body = await request.body()
        url = f"{api_base}/api/{path}"
        req = client.build_request(request.method, url, params=request.query_params, headers=headers, content=body)
        try:
            resp = await client.send(req, stream=True)
        except httpx.HTTPError:
            # the PreconicAI API is down or restarting: a clear message instead of a stack trace
            msg = f"Can't reach the PreconicAI API at {api_base}. Check that it is running."
            return Response(content=json.dumps({"title": msg, "detail": msg, "status": 502, "code": "apidown"}),
                            status_code=502, media_type="application/problem+json")
        out_headers = {k: v for k, v in resp.headers.items() if k.lower() not in _SKIP_HEADERS | {"content-encoding"}}
        if resp.headers.get("content-type", "").startswith("text/event-stream"):
            async def relay():
                try:
                    async for chunk in resp.aiter_raw():
                        yield chunk
                finally:
                    await resp.aclose()
            out_headers["X-Accel-Buffering"] = "no"
            return StreamingResponse(relay(), status_code=resp.status_code, headers=out_headers, media_type="text/event-stream")
        content = await resp.aread()
        await resp.aclose()
        return Response(content=content, status_code=resp.status_code, headers=out_headers)

    return demo


# ---------------------------------------------------------------------- ai service

def _ai_health(ai_url: str) -> dict | None:
    try:
        r = httpx.get(f"{ai_url.rstrip('/')}/health", timeout=3)
        return r.json() if r.status_code == 200 else None
    except (httpx.HTTPError, ValueError):
        return None


def ensure_ai_service(ai_url: str, provider: str, start: bool) -> subprocess.Popen | None:
    """Start `uvicorn app.main:app` with LLM_PROVIDER=<provider> unless it's already up."""
    health = _ai_health(ai_url)
    if health:
        running = health.get("llm_provider")
        if running and running != provider:
            print(f"  ! The ai service is already running with LLM_PROVIDER={running}; --model {provider} only applies")
            print("    when this launcher starts it. Stop it first (ai\\stop.ps1) to switch models.")
        return None
    if not start:
        print(f"  ! The ai service isn't answering at {ai_url} — start it (ai\\start.ps1) or drop --no-start.")
        return None
    host_port = ai_url.split("://", 1)[-1].rstrip("/")
    host, _, port = host_port.partition(":")
    env = {**os.environ, "LLM_PROVIDER": provider}
    print(f"  Starting the ai service on {ai_url} (LLM_PROVIDER={provider}) — first start loads the embedding model…")
    proc = subprocess.Popen(
        [sys.executable, "-m", "uvicorn", "app.main:app", "--host", host or "127.0.0.1", "--port", port or "8000",
         "--timeout-keep-alive", "120"],
        cwd=str(HERE), env=env,
    )
    for _ in range(240):  # up to 2 minutes (model download on the very first run)
        if proc.poll() is not None:
            print("  ! The ai service exited — check ai/.env (DATABASE_URL, AI_SHARED_SECRET, model settings).")
            return None
        health = _ai_health(ai_url)
        if health:
            if not health.get("ok"):
                print(f"  ! ai service started but isn't fully ready: {health}")
            return proc
        time.sleep(0.5)
    print("  ! The ai service didn't answer within 2 minutes; the page will show its status.")
    return proc


def _open_browser(port: int):
    time.sleep(1.5)
    webbrowser.open(f"http://localhost:{port}")


def run(exec_mode: bool, default_port: int, title: str, description: str):
    parser = argparse.ArgumentParser(
        description=description,
        epilog="Examples:\n  python demo.py\n  python demo.py --model opus\n  python demo.py --api http://localhost:5080",
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    parser.add_argument("--model", choices=list(MODELS), default="claude",
                        help="LLM: claude (Sonnet), opus, gpt (Azure OpenAI), ollama or lmstudio")
    parser.add_argument("--api", default=os.environ.get("PRECONIC_API_URL", "http://localhost:5080"),
                        help="PreconicAI .NET API base URL (default http://localhost:5080)")
    parser.add_argument("--ai", default=os.environ.get("PRECONIC_AI_URL", "http://127.0.0.1:8000"),
                        help="ai service URL (default http://127.0.0.1:8000)")
    parser.add_argument("--app-url", default=None,
                        help="Where citation links open the PreconicAI web app (default: same as --api; use http://localhost:5173 with `npm run dev`)")
    parser.add_argument("--port", type=int, default=default_port)
    parser.add_argument("--no-start", action="store_true", help="Don't start the ai service; use the one already running")
    parser.add_argument("--no-browser", action="store_true")
    parser.add_argument("--host", default=os.environ.get("PRECONIC_DEMO_HOST", "127.0.0.1"),
                        help="Address to listen on (default 127.0.0.1; use 0.0.0.0 in a container or on a server)")
    args = parser.parse_args()

    provider, label = MODELS[args.model]
    print(f"\n  {title} ({label})")
    proc = ensure_ai_service(args.ai, provider, start=not args.no_start)
    app = build_app(args.api, args.ai, args.app_url or args.api, exec_mode=exec_mode, title=title)
    print(f"  PreconicAI API: {args.api}")
    print(f"  Opening http://localhost:{args.port}\n")
    if not args.no_browser:
        threading.Thread(target=_open_browser, args=(args.port,), daemon=True).start()
    try:
        uvicorn.run(app, host=args.host, port=args.port, log_level="warning", timeout_keep_alive=120)
    finally:
        if proc and proc.poll() is None:
            proc.terminate()


if __name__ == "__main__":
    run(exec_mode=False, default_port=8001, title="Preconic Assistant — Demo",
        description="Preconic Assistant — demo launcher (developer view with pipeline details)")
