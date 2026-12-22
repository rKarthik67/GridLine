"""
Hybrid retrieval: pgvector cosine search + Postgres full-text search, merged with
Reciprocal Rank Fusion (RRF). Tenant isolation is baked into the SQL -- never left to
the model (plan §4.4 / §11.2): every query is filtered by
`(corpus = 'product') OR (company_id = :company_id AND (project_id = :project_id OR project_id IS NULL))`.

Product and company corpora are searched as two separate queries so product docs never
crowd out the user's own project data (plan §8.4.5); results are then combined with
corpus-aware weighting by fetching top k/2 from each corpus independently.

No cross-encoder reranker here (phase 2, explicitly deferred) -- RRF only.
"""
from __future__ import annotations

from dataclasses import dataclass

RRF_K = 60  # standard Reciprocal Rank Fusion constant


@dataclass
class Chunk:
    chunk_id: int
    corpus: str
    source_type: str
    source_key: str
    title: str | None
    url: str | None
    content: str
    score: float = 0.0


def rrf_merge(ranked_lists: list[list[str]], boost_ids: set[str] | None = None, boost_factor: float = 1.15) -> list[tuple[str, float]]:
    """Merge several ranked lists of ids (best first) with Reciprocal Rank Fusion.

    score(id) = sum over lists containing id of 1 / (RRF_K + rank), rank is 0-based.
    `boost_ids` (e.g. ids matching the user's current page/trade context) get their
    score multiplied by `boost_factor` as a tiebreak/boost, not a hard override.

    Returns ids sorted by descending score.
    """
    scores: dict[str, float] = {}
    for ranked in ranked_lists:
        for rank, item_id in enumerate(ranked):
            scores[item_id] = scores.get(item_id, 0.0) + 1.0 / (RRF_K + rank)

    if boost_ids:
        for item_id in list(scores.keys()):
            if item_id in boost_ids:
                scores[item_id] *= boost_factor

    return sorted(scores.items(), key=lambda kv: kv[1], reverse=True)


async def _search_corpus(
    pool,
    embed_fn,
    query: str,
    corpus: str,
    company_id: int,
    project_id: int | None,
    limit_each: int = 30,
) -> list[Chunk]:
    """Run the vector search and keyword search for one corpus, return the union of
    rows keyed by chunk_id (RRF merge happens in `retrieve`, this just fetches
    candidates + the two rankings).
    """
    embedding = await embed_fn(query)
    vec_literal = "[" + ",".join(str(x) for x in embedding) + "]"

    # vector_sql and keyword_sql each need their own parameter numbering -- a bind
    # parameter that never appears in a given query's text (e.g. the embedding vector,
    # which keyword search doesn't need) leaves Postgres unable to infer its type at
    # all, which asyncpg surfaces as "could not determine data type of parameter $1".
    vector_tenant_filter = (
        "(corpus = 'product') OR (company_id = $2 AND (project_id = $3 OR project_id IS NULL))"
    )
    keyword_tenant_filter = (
        "(corpus = 'product') OR (company_id = $1 AND (project_id = $2 OR project_id IS NULL))"
    )

    vector_sql = f"""
        SELECT chunk_id, corpus, source_type, source_key, title, url, content
        FROM ai.chunk
        WHERE corpus = $4 AND ({vector_tenant_filter})
        ORDER BY embedding <=> $1::vector
        LIMIT $5
    """
    keyword_sql = f"""
        SELECT chunk_id, corpus, source_type, source_key, title, url, content,
               ts_rank(tsv, websearch_to_tsquery('english', $5)) AS rank
        FROM ai.chunk
        WHERE corpus = $3 AND ({keyword_tenant_filter}) AND tsv @@ websearch_to_tsquery('english', $5)
        ORDER BY rank DESC
        LIMIT $4
    """

    async with pool.acquire() as conn:
        vector_rows = await conn.fetch(vector_sql, vec_literal, company_id, project_id, corpus, limit_each)
        keyword_rows = await conn.fetch(keyword_sql, company_id, project_id, corpus, limit_each, query)

    by_id: dict[int, Chunk] = {}
    vector_rank: list[str] = []
    keyword_rank: list[str] = []

    for row in vector_rows:
        cid = str(row["chunk_id"])
        vector_rank.append(cid)
        by_id[row["chunk_id"]] = Chunk(
            chunk_id=row["chunk_id"], corpus=row["corpus"], source_type=row["source_type"],
            source_key=row["source_key"], title=row["title"], url=row["url"], content=row["content"],
        )
    for row in keyword_rows:
        cid = str(row["chunk_id"])
        keyword_rank.append(cid)
        by_id.setdefault(
            row["chunk_id"],
            Chunk(
                chunk_id=row["chunk_id"], corpus=row["corpus"], source_type=row["source_type"],
                source_key=row["source_key"], title=row["title"], url=row["url"], content=row["content"],
            ),
        )

    return by_id, vector_rank, keyword_rank


async def retrieve(
    pool,
    embed_fn,
    query: str,
    company_id: int,
    project_id: int | None,
    page: str | None = None,
    trade_id: int | None = None,
    k: int = 12,
) -> list[Chunk]:
    """Retrieve the top `k` chunks for `query`, split roughly evenly between the
    product and company corpora, tenant-filtered in SQL.

    `embed_fn` is an async callable `str -> list[float]` (wraps the Embedder so retrieve
    stays independent of whether embedding runs in a thread pool).
    """
    k_each = max(1, k // 2)

    results: list[Chunk] = []
    for corpus in ("product", "company"):
        by_id, vector_rank, keyword_rank = await _search_corpus(
            pool, embed_fn, query, corpus, company_id, project_id,
        )
        if not by_id:
            continue

        boost_ids: set[str] = set()
        if page or trade_id:
            for cid, chunk in by_id.items():
                key = (chunk.source_key or "") + (chunk.url or "")
                if page and page.lower() in key.lower():
                    boost_ids.add(str(cid))
                if trade_id and f"trade={trade_id}" in key.lower():
                    boost_ids.add(str(cid))

        merged = rrf_merge([vector_rank, keyword_rank], boost_ids=boost_ids)
        for cid_str, score in merged[:k_each]:
            chunk = by_id[int(cid_str)]
            chunk.score = score
            results.append(chunk)

    return results
