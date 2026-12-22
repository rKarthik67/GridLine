"""
Preconic Assistant — Executive Demo Launcher
=============================================
Clean Q&A page for client / executive demos, like hpm-ai-demo's demov2.py:
sign in, pick a project, ask, chat history — no tool calls, sources pipeline or timings.

    python demo2.py                    # default: Claude Sonnet (AZURE_CLAUDE_MODEL in ai/.env)
    python demo2.py --model opus       # Claude Opus (AZURE_OPUS_MODEL)
    python demo2.py --model claude     # Claude Sonnet (AZURE_CLAUDE_MODEL)
    python demo2.py --model gpt        # Azure OpenAI deployment (AZURE_OPENAI_DEPLOYMENT)
    python demo2.py --model ollama     # local Ollama model
    python demo2.py --model lmstudio   # local LM Studio model

Opens http://localhost:8002 in your browser automatically.
Same requirements as demo.py (PreconicAI .NET API running with the AI turned on).
"""
from __future__ import annotations

from demo import run

if __name__ == "__main__":
    run(exec_mode=True, default_port=8002, title="Ask Preconic",
        description="Preconic Assistant — executive demo launcher (clean Q&A)")
