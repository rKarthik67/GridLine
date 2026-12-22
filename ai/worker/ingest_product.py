"""
Product-corpus ingestion: `app md/**/*.md`, `README.md`, `SETUP.md`, `docs/*.md`
(skipping the internal planning docs 08/09), `api/src/Preconic.Api/Calc/*.cs`,
`web/packages/calc/src/**/*.ts`, plus the PreconicAI vocabulary (`data-was` attributes
across `web/src/**/*.tsx`, and `web/src/app/verbs.ts`'s activity-verb descriptions).

Rebuilt on every deploy (plan §8.1) -- it's versioned with the code, not per-company.
Each chunk's `content_hash` (sha256) is compared against the existing row before
re-embedding, so an unchanged chunk is a no-op re-run.

This module only touches the `ai` schema (read/write) through the `preconic_ai`
Postgres role -- it never writes to the `preconicai` application schema.
"""
from __future__ import annotations

import asyncio
import logging
import re
import sys
from pathlib import Path

logger = logging.getLogger("ingest_product")

# Repo root is two levels up from this file: PreconicAI/ai/worker/ingest_product.py
REPO_ROOT = Path(__file__).resolve().parents[2]

SKIP_DOCS = {"08-preconic-ai-rag-plan.md", "09-external-data-imports.md"}

METHOD_HEADER_RE = re.compile(
    r"^\s*(?:public|private|protected|internal|export|export\s+function|export\s+default|static)\b.*?"
    r"\b([A-Za-z_][A-Za-z0-9_]*)\s*\([^;{]*\)\s*(?::\s*[\w<>\[\],.\s]+)?\s*\{",
    re.MULTILINE,
)


def _md_chunks(text: str) -> list[str]:
    """Split markdown on `##` headings, then run each section through chunk_text."""
    from app.embedding import chunk_text

    sections = re.split(r"(?=^##\s)", text, flags=re.MULTILINE)
    sections = [s.strip() for s in sections if s.strip()]
    if not sections:
        sections = [text.strip()] if text.strip() else []

    out: list[str] = []
    for section in sections:
        out.extend(chunk_text(section))
    return out


def _code_method_chunks(text: str) -> list[str]:
    """Naive regex-based method/function boundary splitter: one chunk per top-level
    method, found by locating a method-looking header line and then matching braces
    to find the end of the body. Good enough for Calc/*.cs and the TS calc mirror --
    doesn't need a real parser."""
    chunks: list[str] = []
    for m in METHOD_HEADER_RE.finditer(text):
        start = m.start()
        brace_start = text.index("{", m.end() - 1)
        depth = 0
        i = brace_start
        end = len(text)
        for i in range(brace_start, len(text)):
            if text[i] == "{":
                depth += 1
            elif text[i] == "}":
                depth -= 1
                if depth == 0:
                    end = i + 1
                    break
        chunks.append(text[start:end])

    if not chunks and text.strip():
        from app.embedding import chunk_text

        chunks = chunk_text(text)
    return chunks


def _iter_markdown_sources() -> list[tuple[Path, str]]:
    """Returns (path, title) pairs for every markdown file to ingest."""
    out: list[tuple[Path, str]] = []

    app_md = REPO_ROOT / "app md"
    if app_md.is_dir():
        for p in sorted(app_md.rglob("*.md")):
            rel = p.relative_to(REPO_ROOT)
            title = str(rel.with_suffix("")).replace("\\", "/")
            out.append((p, title))

    for name in ("README.md", "SETUP.md"):
        p = REPO_ROOT / name
        if p.is_file():
            out.append((p, name))

    docs_dir = REPO_ROOT / "docs"
    if docs_dir.is_dir():
        for p in sorted(docs_dir.glob("*.md")):
            if p.name in SKIP_DOCS:
                continue
            out.append((p, f"docs/{p.name}"))

    return out


def _iter_code_sources() -> list[tuple[Path, str]]:
    out: list[tuple[Path, str]] = []
    calc_cs = REPO_ROOT / "api" / "src" / "Preconic.Api" / "Calc"
    if calc_cs.is_dir():
        for p in sorted(calc_cs.glob("*.cs")):
            out.append((p, f"Calc/{p.name}"))

    calc_ts = REPO_ROOT / "web" / "packages" / "calc" / "src"
    if calc_ts.is_dir():
        for p in sorted(calc_ts.rglob("*.ts")):
            rel = p.relative_to(REPO_ROOT)
            out.append((p, str(rel).replace("\\", "/")))

    return out


DATA_WAS_RE = re.compile(r'data-was="([^"]+)"[^>]*>(?:\s*<[^>]+>)*\s*([^<{]{1,80})', re.DOTALL)
DATA_WAS_SIMPLE_RE = re.compile(r'data-was="([^"]+)"')
VERB_ENTRY_RE = re.compile(r"'([\w.]+)':\s*'([^']+)'")


def _vocabulary_chunks() -> list[tuple[str, str, str]]:
    """Returns (source_key, title, content) tuples: one per `data-was` mapping (plus
    one per verbs.ts entry), and a combined glossary chunk at the end."""
    out: list[tuple[str, str, str]] = []
    pairs: list[tuple[str, str]] = []

    web_src = REPO_ROOT / "web" / "src"
    if web_src.is_dir():
        for p in sorted(web_src.rglob("*.tsx")):
            try:
                text = p.read_text(encoding="utf-8", errors="ignore")
            except OSError:
                continue
            for m in DATA_WAS_RE.finditer(text):
                old_name = m.group(1).strip()
                nearby_text = m.group(2).strip()
                if old_name and nearby_text:
                    pairs.append((nearby_text, old_name))

    verbs_ts = web_src / "app" / "verbs.ts"
    if verbs_ts.is_file():
        try:
            text = verbs_ts.read_text(encoding="utf-8", errors="ignore")
            for m in VERB_ENTRY_RE.finditer(text):
                verb, description = m.group(1), m.group(2)
                out.append(
                    (
                        f"vocab:verb:{verb}",
                        f"Activity verb: {verb}",
                        f"Activity verb '{verb}' means: {description}.",
                    )
                )
        except OSError:
            pass

    seen = set()
    for current, old in pairs:
        key = (current.lower(), old.lower())
        if key in seen:
            continue
        seen.add(key)
        out.append(
            (
                f"vocab:data-was:{current}",
                f"Vocabulary: {current}",
                f"'{current}' is the current PreconicAI name. It was previously called '{old}' "
                f"(in the old HPM-style naming). If a user says '{old}', they mean '{current}'.",
            )
        )

    if seen:
        glossary_lines = [f"- {current} (was: {old})" for current, old in sorted(set(pairs))]
        out.append(
            (
                "vocab:glossary",
                "PreconicAI vocabulary glossary",
                "Full PreconicAI vocabulary glossary (current name -> old/HPM name):\n" + "\n".join(glossary_lines),
            )
        )

    return out


async def run(pool=None) -> dict:
    """Ingest the product corpus. If `pool` is None, opens its own asyncpg pool from
    settings (so this can run standalone via `python -m worker.ingest_product`)."""
    import asyncpg

    from app.embedding import content_hash, get_embedder
    from app.settings import get_settings

    settings = get_settings()
    own_pool = pool is None
    if own_pool:
        from app.db import create_pool
        pool = await create_pool(settings.database_url, min_size=1, max_size=5)

    embedder = get_embedder()

    added = updated = skipped = 0
    seen_keys: set[str] = set()

    try:
        async with pool.acquire() as conn:
            for path, title in _iter_markdown_sources():
                try:
                    text = path.read_text(encoding="utf-8", errors="ignore")
                except OSError:
                    continue
                rel = str(path.relative_to(REPO_ROOT)).replace("\\", "/")
                for i, chunk in enumerate(_md_chunks(text)):
                    source_key = f"{rel}#{i}"
                    seen_keys.add(source_key)
                    result = await _upsert_chunk(
                        conn, embedder, content_hash, source_type="doc",
                        source_key=source_key, title=title, url=rel, content=chunk,
                    )
                    added += result == "added"
                    updated += result == "updated"
                    skipped += result == "skipped"

            for path, title in _iter_code_sources():
                try:
                    text = path.read_text(encoding="utf-8", errors="ignore")
                except OSError:
                    continue
                for i, chunk in enumerate(_code_method_chunks(text)):
                    source_key = f"{title}#{i}"
                    seen_keys.add(source_key)
                    result = await _upsert_chunk(
                        conn, embedder, content_hash, source_type="code",
                        source_key=source_key, title=title, url=title, content=chunk,
                    )
                    added += result == "added"
                    updated += result == "updated"
                    skipped += result == "skipped"

            for source_key, title, content in _vocabulary_chunks():
                seen_keys.add(source_key)
                result = await _upsert_chunk(
                    conn, embedder, content_hash, source_type="vocab",
                    source_key=source_key, title=title, url=None, content=content,
                )
                added += result == "added"
                updated += result == "updated"
                skipped += result == "skipped"

            deleted = await conn.fetchval(
                """
                WITH gone AS (
                    DELETE FROM ai.chunk
                    WHERE corpus = 'product' AND source_key <> ALL($1::text[])
                    RETURNING 1
                )
                SELECT count(*) FROM gone
                """,
                list(seen_keys),
            )

            await conn.execute(
                """
                INSERT INTO ai.ingest_run (kind, finished_at, chunks_added, chunks_updated, chunks_deleted)
                VALUES ('product', now(), $1, $2, $3)
                """,
                added, updated, deleted,
            )

        logger.info("product ingest: added=%d updated=%d skipped=%d deleted=%d", added, updated, skipped, deleted)
        return {"added": added, "updated": updated, "skipped": skipped, "deleted": deleted}
    finally:
        if own_pool:
            await pool.close()


async def _upsert_chunk(conn, embedder, content_hash_fn, *, source_type, source_key, title, url, content) -> str:
    content = content.strip()
    if not content:
        return "skipped"

    chash = content_hash_fn(content)
    existing = await conn.fetchrow(
        "SELECT content_hash FROM ai.chunk WHERE corpus = 'product' AND company_id IS NULL AND source_key = $1",
        source_key,
    )
    if existing and existing["content_hash"] == chash:
        return "skipped"

    embedding = embedder.embed_one(content)
    vec_literal = "[" + ",".join(str(x) for x in embedding) + "]"

    await conn.execute(
        """
        INSERT INTO ai.chunk (corpus, company_id, project_id, version_id, source_type, source_key, title, url, content, content_hash, embedding, updated_at)
        VALUES ('product', NULL, NULL, NULL, $1, $2, $3, $4, $5, $6, $7::vector, now())
        ON CONFLICT (corpus, company_id, source_key) DO UPDATE SET
            source_type = EXCLUDED.source_type, title = EXCLUDED.title, url = EXCLUDED.url,
            content = EXCLUDED.content, content_hash = EXCLUDED.content_hash, embedding = EXCLUDED.embedding,
            updated_at = now()
        """,
        source_type, source_key, title, url, content, chash, vec_literal,
    )
    return "updated" if existing else "added"


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO)
    asyncio.run(run())
    sys.exit(0)
