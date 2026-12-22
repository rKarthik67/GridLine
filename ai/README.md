# preconic-ai

FastAPI RAG service behind the "Ask Preconic" chat panel. Internal-only: it's reached
through the .NET API's `/api/ai/chat` proxy, never directly from the browser. See
`docs/08-preconic-ai-rag-plan.md` for the design.

## First-time setup (local, non-Docker)

```powershell
cd ai
python -m venv .venv
.venv\Scripts\pip install -r requirements.txt

copy .env.example .env
# then edit .env:
#   DATABASE_URL     -> postgresql://preconic_ai:<AI_DB_PASSWORD>@localhost:5432/preconicai
#                        (password set via: ALTER ROLE preconic_ai WITH PASSWORD '...';)
#   AI_SHARED_SECRET -> must match Ai:SharedSecret in
#                        api/src/Preconic.Api/appsettings.Development.private.json
#   API_BASE_URL     -> http://localhost:5080/api  (the .NET API's local port)
#   LLM_PROVIDER     -> azure-openai | claude | opus | ollama | lmstudio, plus that
#                        provider's credentials further down the file
```

Also set, in the API's `appsettings.Development.private.json`:
```json
"Ai": { "Enabled": true, "BaseUrl": "http://localhost:8000", "SharedSecret": "<same as AI_SHARED_SECRET>" }
```
and restart the API (or let it hot-reload the config).

## Start / stop

```powershell
ai\start.ps1     # starts it detached, survives closing the terminal
ai\stop.ps1      # stops it
```

First start downloads the embedding model (`BAAI/bge-base-en-v1.5`, ~400MB) into
`.models/` — can take a minute or two. Logs land in `ai\.run\ai-service.{out,err}.log`.

Check it's ready:
```sh
curl http://127.0.0.1:8000/health
# {"ok":true,"db":true,"embedding_model_loaded":true,"llm_configured":true}
```

Manual/foreground alternative (useful to see logs live, or to pick a different port):
```powershell
cd ai
.venv\Scripts\python -m uvicorn app.main:app --host 127.0.0.1 --port 8000
```

## Demos (one click, like hpm-ai-demo)

```powershell
cd ai
.venv\Scripts\python demo.py                 # developer view  -> http://localhost:8001
.venv\Scripts\python demo2.py                # executive view  -> http://localhost:8002
.venv\Scripts\python demo.py --model opus    # claude | opus | gpt | ollama | lmstudio
```

Both start the ai service with the chosen model if it isn't running yet (or reuse the one
that is — stop it first to switch models), then open a full chat page: sign in with your
PreconicAI user, pick a project / version / screen, ask, and see your chat history (open,
pin, rename, delete). Everything goes through the real .NET API, so access checks are the
same as in the app. `demo.py` also shows each answer's pipeline (steps, tools, citations,
timings, tokens); `demo2.py` shows only the answers.

Needs: the .NET API running (default `http://localhost:5080`, change with `--api`), `Ai`
settings set as above, and the AI turned on for your company (Administration → Company,
plus `feature.ai`). Citation links open the web app at `--app-url` (default: same as `--api`;
use `http://localhost:5173` when running `npm run dev`).

## Ingestion (optional, for search_knowledge / citations to return real results)

The product + company knowledge base (`ai.chunk`) is populated by a separate worker
process, not by `start.ps1`:
```powershell
cd ai
.venv\Scripts\python -m worker.run
```
This ingests the product docs once, then polls `ActivityEvent` for company-data changes
every 60s. Chat works without it running — tool calls and the LLM still respond — but
`search_knowledge` results and citations will be empty until it's run at least once.

## Tests

```powershell
cd ai
.venv\Scripts\python -m pytest tests
```
