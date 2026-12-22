"""
Company-corpus ingestion (plan §8.2): per-company, per-project content, kept fresh
by `poll_activity()` reading the `preconicai.ActivityEvent` change feed (plan §8.3).

Reads are against `preconicai` tables (via the `preconic_ai` role's read-only grants --
see db/migrations/017_ai_schema.sql §17.6); writes only ever go to `ai.chunk`.

Tables read, and why:
  - ScopeLine                      line text, section, trade -> source_type='scope_line'
  - ScopeAnswer + Bid              bidder's answer/note on a line -> source_type='note'
  - Qualification                  project/trade clarifications -> source_type='clarification'
                                    NOTE: `Qualification` (the per-project instance table,
                                    db/migrations/005_scope_parity.sql:9) is NOT in migration
                                    017's GRANT list for `preconic_ai` -- only the *template*
                                    tables `QualificationSet`/`QualificationSetLine` are
                                    granted. This needs an additional
                                    `GRANT SELECT ON preconicai.Qualification TO preconic_ai;`
                                    before this function will actually return rows in
                                    production. Flagged for reconciliation with the .NET-side
                                    migration.
  - TeamMember.Note                 crew notes -> source_type='note'
  - Document (PDF)                  proposal/drawing text via pypdf -> source_type='document'
  - ScopeKit/ScopeKitLine,
    RequirementSet/RequirementLine,
    CostKit/CostKitItem,
    QualificationSet/QualificationSetLine   template library (company-wide) -> source_type='template'
  - TradePartner/PartnerBranch/PartnerPerson  subcontractor directory (company-wide) -> source_type='partner'

Not indexed (plan §8.2): numbers (they come from tools, never retrieval), personal
data (emails, phones), passwords/tokens, AppUser, Session.
"""
from __future__ import annotations

import logging

from app.embedding import chunk_text, content_hash
from app.db import create_pool

logger = logging.getLogger("ingest_company")

BATCH_UPSERT_CHUNK_SIZE = 200


async def _upsert(conn, embedder, *, corpus, company_id, project_id, version_id, source_type, source_key, title, url, content):
    content = (content or "").strip()
    if not content:
        return "skipped"

    chash = content_hash(content)
    existing = await conn.fetchrow(
        "SELECT content_hash FROM ai.chunk WHERE corpus = $1 AND company_id = $2 AND source_key = $3",
        corpus, company_id, source_key,
    )
    if existing and existing["content_hash"] == chash:
        return "skipped"

    embedding = embedder.embed_one(content)
    vec_literal = "[" + ",".join(str(x) for x in embedding) + "]"

    await conn.execute(
        """
        INSERT INTO ai.chunk (corpus, company_id, project_id, version_id, source_type, source_key, title, url, content, content_hash, embedding, updated_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11::vector, now())
        ON CONFLICT (corpus, company_id, source_key) DO UPDATE SET
            project_id = EXCLUDED.project_id, version_id = EXCLUDED.version_id, source_type = EXCLUDED.source_type,
            title = EXCLUDED.title, url = EXCLUDED.url, content = EXCLUDED.content, content_hash = EXCLUDED.content_hash,
            embedding = EXCLUDED.embedding, updated_at = now()
        """,
        corpus, company_id, project_id, version_id, source_type, source_key, title, url, content, chash, vec_literal,
    )
    return "updated" if existing else "added"


async def _delete_source(conn, corpus: str, company_id: int, source_key: str) -> None:
    await conn.execute("DELETE FROM ai.chunk WHERE corpus = $1 AND company_id = $2 AND source_key = $3", corpus, company_id, source_key)


def _deep_link(project_no: str, version_no: int, page: str, **query) -> str:
    base = f"/p/{project_no}/v/{version_no}/{page}"
    qs = "&".join(f"{k}={v}" for k, v in query.items() if v is not None)
    return f"{base}?{qs}" if qs else base


async def _ingest_scope_lines(conn, embedder, stats: dict, company_id: int | None = None, trade_id: int | None = None) -> None:
    where = ["l.ArchivedAt IS NULL"]
    params: list = []
    if company_id is not None:
        params.append(company_id)
        where.append(f"p.CompanyId = ${len(params)}")
    if trade_id is not None:
        params.append(trade_id)
        where.append(f"t.TradeId = ${len(params)}")

    rows = await conn.fetch(
        f"""
        SELECT l.LineId, l.Section, l.LineText, l.LineNote, t.TradeId, t.CsiCode, t.TradeName,
               v.VersionId, v.VersionNo, p.ProjectId, p.ProjectNo, p.CompanyId
        FROM ScopeLine l
        JOIN Trade t ON t.TradeId = l.TradeId
        JOIN ProjectVersion v ON v.VersionId = t.VersionId
        JOIN Project p ON p.ProjectId = t.ProjectId
        WHERE {' AND '.join(where)}
        """,
        *params,
    )
    for row in rows:
        text = f"Trade {row['csicode']} {row['tradename']} -- {row['section']}: {row['linetext']}"
        if row["linenote"]:
            text += f"\nNote: {row['linenote']}"
        url = _deep_link(row["projectno"], row["versionno"], "scope-match", trade=row["tradeid"])
        result = await _upsert(
            conn, embedder, corpus="company", company_id=row["companyid"], project_id=row["projectid"],
            version_id=row["versionid"], source_type="scope_line", source_key=f"ScopeLine:{row['lineid']}",
            title=f"{row['tradename']} -- scope line", url=url, content=text,
        )
        stats[result] = stats.get(result, 0) + 1


async def _ingest_scope_answers(conn, embedder, stats: dict, company_id: int | None = None) -> None:
    params: list = []
    where = ["a.Note IS NOT NULL", "trim(a.Note) <> ''"]
    if company_id is not None:
        params.append(company_id)
        where.append(f"p.CompanyId = ${len(params)}")

    rows = await conn.fetch(
        f"""
        SELECT a.LineId, a.BidId, a.Kind, a.Note, b.BidderName, l.LineText, t.TradeId, t.CsiCode, t.TradeName,
               v.VersionId, v.VersionNo, p.ProjectId, p.ProjectNo, p.CompanyId
        FROM ScopeAnswer a
        JOIN Bid b ON b.BidId = a.BidId
        JOIN ScopeLine l ON l.LineId = a.LineId
        JOIN Trade t ON t.TradeId = l.TradeId
        JOIN ProjectVersion v ON v.VersionId = t.VersionId
        JOIN Project p ON p.ProjectId = t.ProjectId
        WHERE {' AND '.join(where)}
        """,
        *params,
    )
    for row in rows:
        text = f"{row['biddername']} on {row['tradename']} ({row['linetext']}): {row['kind']} -- {row['note']}"
        url = _deep_link(row["projectno"], row["versionno"], "scope-match", trade=row["tradeid"])
        result = await _upsert(
            conn, embedder, corpus="company", company_id=row["companyid"], project_id=row["projectid"],
            version_id=row["versionid"], source_type="note", source_key=f"ScopeAnswer:{row['lineid']}:{row['bidid']}",
            title=f"{row['biddername']} -- {row['tradename']} note", url=url, content=text,
        )
        stats[result] = stats.get(result, 0) + 1


async def _ingest_clarifications(conn, embedder, stats: dict, company_id: int | None = None) -> None:
    """Reads the per-project `Qualification` table. See module docstring: the
    `preconic_ai` role needs an explicit GRANT on this table (not yet in migration 017)."""
    params: list = []
    where = []
    if company_id is not None:
        params.append(company_id)
        where.append(f"p.CompanyId = ${len(params)}")
    where_sql = f"WHERE {' AND '.join(where)}" if where else ""

    try:
        rows = await conn.fetch(
            f"""
            SELECT q.QualificationId, q.Kind, q.QualText, q.TradeId, t.CsiCode, t.TradeName,
                   v.VersionId, v.VersionNo, p.ProjectId, p.ProjectNo, p.CompanyId
            FROM Qualification q
            JOIN ProjectVersion v ON v.VersionId = q.VersionId
            JOIN Project p ON p.ProjectId = v.ProjectId
            LEFT JOIN Trade t ON t.TradeId = q.TradeId
            {where_sql}
            """,
            *params,
        )
    except Exception as exc:  # noqa: BLE001
        logger.warning("could not read Qualification (grant likely missing, see module docstring): %s", exc)
        return

    for row in rows:
        scope = f"Trade {row['csicode']} {row['tradename']}" if row["tradeid"] else "Whole project"
        text = f"{scope} -- {row['kind']}: {row['qualtext']}"
        url = _deep_link(row["projectno"], row["versionno"], "scope-match", trade=row["tradeid"])
        result = await _upsert(
            conn, embedder, corpus="company", company_id=row["companyid"], project_id=row["projectid"],
            version_id=row["versionid"], source_type="clarification", source_key=f"Qualification:{row['qualificationid']}",
            title=f"{scope} -- {row['kind']}", url=url, content=text,
        )
        stats[result] = stats.get(result, 0) + 1


async def _ingest_team_notes(conn, embedder, stats: dict, company_id: int | None = None) -> None:
    params: list = []
    where = ["m.Note IS NOT NULL", "trim(m.Note) <> ''"]
    if company_id is not None:
        params.append(company_id)
        where.append(f"p.CompanyId = ${len(params)}")

    rows = await conn.fetch(
        f"""
        SELECT m.TeamMemberId, m.RoleLabel, m.Note, p.ProjectId, p.ProjectNo, p.CompanyId
        FROM TeamMember m
        JOIN Project p ON p.ProjectId = m.ProjectId
        WHERE {' AND '.join(where)}
        """,
        *params,
    )
    for row in rows:
        text = f"Crew note -- {row['rolelabel']}: {row['note']}"
        url = f"/p/{row['projectno']}/v/1/crew-plan"
        result = await _upsert(
            conn, embedder, corpus="company", company_id=row["companyid"], project_id=row["projectid"],
            version_id=None, source_type="note", source_key=f"TeamMember:{row['teammemberid']}",
            title=f"{row['rolelabel']} -- crew note", url=url, content=text,
        )
        stats[result] = stats.get(result, 0) + 1


async def _ingest_documents(conn, embedder, stats: dict, storage_root: str, company_id: int | None = None) -> None:
    import os

    params: list = []
    where = ["d.ContentType = 'application/pdf' OR lower(d.FileName) LIKE '%.pdf'"]
    if company_id is not None:
        params.append(company_id)
        where.append(f"p.CompanyId = ${len(params)}")

    rows = await conn.fetch(
        f"""
        SELECT d.DocumentId, d.FileName, d.StoragePath, d.TradeId, t.CsiCode, t.TradeName,
               v.VersionId, v.VersionNo, p.ProjectId, p.ProjectNo, p.CompanyId
        FROM Document d
        JOIN Project p ON p.ProjectId = d.ProjectId
        LEFT JOIN Trade t ON t.TradeId = d.TradeId
        LEFT JOIN ProjectVersion v ON v.VersionId = t.VersionId
        WHERE {' AND '.join(where)}
        """,
        *params,
    )

    try:
        from pypdf import PdfReader
    except ImportError:
        logger.warning("pypdf not installed, skipping Document PDF ingestion")
        return

    for row in rows:
        full_path = os.path.join(storage_root, row["storagepath"])
        if not os.path.isfile(full_path):
            continue
        try:
            reader = PdfReader(full_path)
        except Exception as exc:  # noqa: BLE001
            logger.warning("could not read PDF %s: %s", full_path, exc)
            continue

        version_no = row["versionno"] or 1
        for page_no, page in enumerate(reader.pages, start=1):
            try:
                text = page.extract_text() or ""
            except Exception:  # noqa: BLE001
                text = ""
            if not text.strip():
                continue
            for i, chunk in enumerate(chunk_text(text)):
                source_key = f"Document:{row['documentid']}#p{page_no}" + (f".{i}" if i else "")
                url = _deep_link(row["projectno"], version_no, "scope-match", trade=row["tradeid"])
                result = await _upsert(
                    conn, embedder, corpus="company", company_id=row["companyid"], project_id=row["projectid"],
                    version_id=row["versionid"], source_type="document", source_key=source_key,
                    title=f"{row['filename']} p{page_no}", url=url, content=chunk,
                )
                stats[result] = stats.get(result, 0) + 1


async def _ingest_templates(conn, embedder, stats: dict, company_id: int | None = None) -> None:
    params = [company_id] if company_id is not None else []
    cid_filter = "WHERE k.CompanyId = $1" if company_id is not None else ""

    scope_kits = await conn.fetch(
        f"""
        SELECT kl.KitLineId, kl.LineText, k.KitName, k.CompanyId
        FROM ScopeKitLine kl JOIN ScopeKit k ON k.KitId = kl.KitId
        {cid_filter}
        """,
        *params,
    )
    for row in scope_kits:
        result = await _upsert(
            conn, embedder, corpus="company", company_id=row["companyid"], project_id=None, version_id=None,
            source_type="template", source_key=f"ScopeKitLine:{row['kitlineid']}",
            title=f"Scope kit: {row['kitname']}", url="/admin/template-library",
            content=f"Scope kit '{row['kitname']}': {row['linetext']}",
        )
        stats[result] = stats.get(result, 0) + 1

    cid_filter2 = "WHERE s.CompanyId = $1" if company_id is not None else ""
    req_lines = await conn.fetch(
        f"""
        SELECT rl.RequirementLineId, rl.LineText, rl.SectionName, s.SetName, s.CompanyId
        FROM RequirementLine rl JOIN RequirementSet s ON s.RequirementSetId = rl.RequirementSetId
        {cid_filter2}
        """,
        *params,
    )
    for row in req_lines:
        result = await _upsert(
            conn, embedder, corpus="company", company_id=row["companyid"], project_id=None, version_id=None,
            source_type="template", source_key=f"RequirementLine:{row['requirementlineid']}",
            title=f"Base requirements: {row['setname']}", url="/admin/template-library",
            content=f"Base requirements '{row['setname']}' ({row['sectionname'] or ''}): {row['linetext']}",
        )
        stats[result] = stats.get(result, 0) + 1

    cid_filter3 = "WHERE ck.CompanyId = $1" if company_id is not None else ""
    cost_items = await conn.fetch(
        f"""
        SELECT ci.CostKitItemId, ci.CategoryName, ci.ItemName, ck.KitName, ck.CompanyId
        FROM CostKitItem ci JOIN CostKit ck ON ck.CostKitId = ci.CostKitId
        {cid_filter3}
        """,
        *params,
    )
    for row in cost_items:
        result = await _upsert(
            conn, embedder, corpus="company", company_id=row["companyid"], project_id=None, version_id=None,
            source_type="template", source_key=f"CostKitItem:{row['costkititemid']}",
            title=f"Cost kit: {row['kitname']}", url="/admin/template-library",
            content=f"Cost kit '{row['kitname']}' -- {row['categoryname']}: {row['itemname']}",
        )
        stats[result] = stats.get(result, 0) + 1

    cid_filter4 = "WHERE qs.CompanyId = $1" if company_id is not None else ""
    qual_lines = await conn.fetch(
        f"""
        SELECT ql.QualificationSetLineId, ql.Kind, ql.QualText, qs.SetName, qs.CompanyId
        FROM QualificationSetLine ql JOIN QualificationSet qs ON qs.QualificationSetId = ql.QualificationSetId
        {cid_filter4}
        """,
        *params,
    )
    for row in qual_lines:
        result = await _upsert(
            conn, embedder, corpus="company", company_id=row["companyid"], project_id=None, version_id=None,
            source_type="template", source_key=f"QualificationSetLine:{row['qualificationsetlineid']}",
            title=f"Qualification set: {row['setname']}", url="/admin/template-library",
            content=f"Qualification set '{row['setname']}' -- {row['kind']}: {row['qualtext']}",
        )
        stats[result] = stats.get(result, 0) + 1


async def _ingest_partners(conn, embedder, stats: dict, company_id: int | None = None) -> None:
    params = [company_id] if company_id is not None else []
    cid_filter = "WHERE p.CompanyId = $1" if company_id is not None else ""

    partners = await conn.fetch(
        f"""
        SELECT p.PartnerId, p.CompanyName, p.Website, p.CompanyId,
               string_agg(DISTINCT pb.City || ', ' || pb.StateCode, '; ') AS locations,
               string_agg(DISTINCT pp.FullName || ' (' || coalesce(pp.JobTitle, 'contact') || ')', '; ') AS contacts
        FROM TradePartner p
        LEFT JOIN PartnerBranch pb ON pb.PartnerId = p.PartnerId
        LEFT JOIN PartnerPerson pp ON pp.PartnerId = p.PartnerId
        {cid_filter}
        GROUP BY p.PartnerId, p.CompanyName, p.Website, p.CompanyId
        """,
        *params,
    )
    for row in partners:
        text = f"Subcontractor: {row['companyname']}"
        if row["locations"]:
            text += f"\nLocations: {row['locations']}"
        if row["contacts"]:
            text += f"\nContacts: {row['contacts']}"
        if row["website"]:
            text += f"\nWebsite: {row['website']}"
        result = await _upsert(
            conn, embedder, corpus="company", company_id=row["companyid"], project_id=None, version_id=None,
            source_type="partner", source_key=f"TradePartner:{row['partnerid']}",
            title=row["companyname"], url="/admin/partners", content=text,
        )
        stats[result] = stats.get(result, 0) + 1


async def backfill(pool=None, storage_root: str = "/data") -> dict:
    """Full scan across every company -- used on first run, or every N iterations as
    a cheap "nightly reconcile" substitute (plan §8.3)."""
    import asyncpg

    from app.embedding import get_embedder
    from app.settings import get_settings

    settings = get_settings()
    own_pool = pool is None
    if own_pool:
        pool = await create_pool(settings.database_url, min_size=1, max_size=5)
    embedder = get_embedder()

    stats: dict[str, int] = {}
    try:
        async with pool.acquire() as conn:
            await _ingest_scope_lines(conn, embedder, stats)
            await _ingest_scope_answers(conn, embedder, stats)
            await _ingest_clarifications(conn, embedder, stats)
            await _ingest_team_notes(conn, embedder, stats)
            await _ingest_documents(conn, embedder, stats, storage_root)
            await _ingest_templates(conn, embedder, stats)
            await _ingest_partners(conn, embedder, stats)

            await conn.execute(
                """
                INSERT INTO ai.ingest_run (kind, finished_at, chunks_added, chunks_updated, chunks_deleted)
                VALUES ('company_backfill', now(), $1, $2, 0)
                """,
                stats.get("added", 0), stats.get("updated", 0),
            )
        logger.info("company backfill: %s", stats)
        return stats
    finally:
        if own_pool:
            await pool.close()


async def poll_activity(pool, storage_root: str = "/data") -> dict:
    """Change-feed poll (plan §8.3): read `ActivityEvent` rows after the saved cursor,
    group by (SubjectType, SubjectKey), and re-derive just the affected rows' chunks.

    Only a curated subset of SubjectTypes are handled individually (trade/line/answer/
    qualification/team/document/cost -- the ones that map to something we index);
    anything else is ignored. This is intentionally approximate: re-deriving "just the
    one changed row" for a compound join (e.g. a ScopeAnswer note) means re-running the
    relevant `_ingest_*` helper scoped to that one id where practical, and falling back
    to "re-scan the owning project" when a precise single-row query isn't worth the
    extra code for phase 1.
    """
    stats: dict[str, int] = {}

    async with pool.acquire() as conn:
        cursor_row = await conn.fetchrow(
            "INSERT INTO ai.ingest_cursor (name) VALUES ('activity') ON CONFLICT (name) DO NOTHING RETURNING last_event_id"
        )
        if cursor_row is None:
            cursor_row = await conn.fetchrow("SELECT last_event_id FROM ai.ingest_cursor WHERE name = 'activity'")
        last_event_id = cursor_row["last_event_id"]

        events = await conn.fetch(
            """
            SELECT EventId, ProjectId, VersionId, Verb, SubjectType, SubjectKey
            FROM ActivityEvent WHERE EventId > $1 ORDER BY EventId LIMIT 2000
            """,
            last_event_id,
        )
        if not events:
            return stats

        from app.embedding import get_embedder

        embedder = get_embedder()

        project_ids = {e["projectid"] for e in events if e["projectid"]}
        company_by_project: dict[int, int] = {}
        if project_ids:
            rows = await conn.fetch(
                "SELECT ProjectId, CompanyId FROM Project WHERE ProjectId = ANY($1::bigint[])", list(project_ids)
            )
            company_by_project = {r["projectid"]: r["companyid"] for r in rows}

        subjects = {(e["subjecttype"], e["subjectkey"]) for e in events}
        for subject_type, subject_key in subjects:
            # SubjectKey can be a trade's CsiCode (legacy seed data) or a numeric id
            # depending on which endpoint logged the event -- scope the re-derivation
            # to the project(s) involved in this batch, which is cheap and correct even
            # if imprecise about exactly which single chunk changed.
            for project_id in project_ids:
                company_id = company_by_project.get(project_id)
                if company_id is None:
                    continue
                if subject_type in ("trade", "line", "answer"):
                    await _ingest_scope_lines(conn, embedder, stats, company_id=company_id)
                    await _ingest_scope_answers(conn, embedder, stats, company_id=company_id)
                elif subject_type == "qualification":
                    await _ingest_clarifications(conn, embedder, stats, company_id=company_id)
                elif subject_type == "team":
                    await _ingest_team_notes(conn, embedder, stats, company_id=company_id)
                elif subject_type == "document":
                    await _ingest_documents(conn, embedder, stats, storage_root, company_id=company_id)

        max_event_id = max(e["eventid"] for e in events)
        await conn.execute(
            "UPDATE ai.ingest_cursor SET last_event_id = $1, updated_at = now() WHERE name = 'activity'", max_event_id
        )
        await conn.execute(
            """
            INSERT INTO ai.ingest_run (kind, finished_at, chunks_added, chunks_updated, chunks_deleted)
            VALUES ('activity_poll', now(), $1, $2, 0)
            """,
            stats.get("added", 0), stats.get("updated", 0),
        )

    logger.info("activity poll: %d events, %s", len(events), stats)
    return stats
