using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Dapper;
using Preconic.Infrastructure;
using Preconic.Models;
using Preconic.Services;

namespace Preconic.Controllers;

/// <summary>
/// Scope match extras: files per trade, qualifications (was: clarifications) with reusable sets,
/// the base requirements checklist (was: general scope) and the feature switches.
/// </summary>
[Tags("Scope match: files, qualifications, base requirements")]
public sealed class ScopeExtrasController(Db db, Storage st) : ApiControllerBase
{
    [HttpGet("features")]
    public async Task<IActionResult> GetFeatures()
    {
        await using var c = await db.Open();
        return Ok((await c.QueryAsync<(string k, string v)>("""
            SELECT SettingKey, SettingValue::text
            FROM Setting
            WHERE SettingKey LIKE 'feature.%'
            """))
            .ToDictionary(x => x.k["feature.".Length..], x => x.v == "true"));
    }

    // ------------------------------------------------------------------ files on a trade (scope match → Files)
    [HttpGet("trades/{id:long}/documents")]
    public async Task<IActionResult> GetTradeDocuments(long id)
    {
        await using var c = await db.Open();
        await Access.Trade(c, HttpContext.Me(), id);
        return Ok(await c.QueryAsync("""
            SELECT d.DocumentId AS "documentId", d.DocKind AS "docKind", d.FileName AS "fileName",
              d.ByteSize AS "byteSize", d.BidId AS "bidId",
                   d.UploadedAt AS "uploadedAt", u.GivenName || ' ' || u.FamilyName AS "uploadedBy",
                     d.ForExport AS "forExport", d.SortOrder AS "sortOrder"
            FROM Document d
            LEFT JOIN AppUser u ON u.UserId = d.UploadedBy
            WHERE d.TradeId = @id
            ORDER BY d.SortOrder NULLS LAST, d.UploadedAt, d.DocumentId
            """, new { id }));
    }

    [HttpPost("trades/{id:long}/documents")]
    public async Task<IActionResult> AddTradeDocument(long id)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Trade(w, id);
        var form = await HttpContext.Request.ReadFormAsync();
        long? bidId = long.TryParse(form["bidId"].FirstOrDefault(), out var b) ? b : null;
        var added = new List<long>();
        foreach (var f in form.Files)
        {
            if (f.Length > 50L * 1024 * 1024)
            {
                throw ApiException.Bad($"{f.FileName} is larger than 50 MB.");
            }
            var key = Guid.NewGuid();
            var (rel, size) = await st.Save(f, $"documents/{s.ProjectId}", key + Path.GetExtension(f.FileName));
            added.Add(await w.Scalar<long>(
                """
                INSERT INTO Document (PublicKey, ProjectId, TradeId, BidId, DocKind, FileName, ContentType,
                  ByteSize,
                  StoragePath, UploadedBy, ForExport, SortOrder)
                VALUES (@key, @p, @id, @bidId,
                  CASE WHEN lower(@fn) LIKE '%.pdf'
                    AND @bidId IS NOT NULL THEN 'proposal' ELSE 'other' END, @fn, @ct,
                  @size, @rel, @u,
                        lower(@fn) LIKE '%.pdf',
                          (SELECT coalesce(max(SortOrder),
                            0) + 1 FROM Document WHERE TradeId = @id)) RETURNING DocumentId
                """,
                new
                {
                    key,
                    p = s.ProjectId,
                    id,
                    bidId,
                    fn = Path.GetFileName(f.FileName),
                    ct = f.ContentType,
                    size,
                    rel,
                    u = w.User.UserId,
                }));
        }
        if (added.Count == 0)
        {
            throw ApiException.Bad("Choose at least one file.");
        }
        await w.Log(s.ProjectId, s.VersionId, "document.upload", "trade", id, after: new { files = added.Count });
        await w.Commit();
        return Ok(new { added });
    }

    // "Include in PDF" (Trade Package PDF) and the order the files are appended in, like the original's Files grid
    [HttpPatch("documents/{id:long}/export")]
    public async Task<IActionResult> SetDocumentExport(long id, [FromBody] DocExportIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var tid = await w.Scalar<long?>("""
            SELECT TradeId
            FROM Document
            WHERE DocumentId = @id
            """, new { id }) ?? throw ApiException.NotFound("Trade file");
        var s = await Access.Trade(w, tid);
        if (body.ForExport && !await w.Scalar<bool>("""
            SELECT lower(FileName) LIKE '%.pdf'
            FROM Document
            WHERE DocumentId = @id
            """, new { id }))
        {
            throw ApiException.Bad("Only PDF files can be added to the trade package.");
        }
        await w.Exec("UPDATE Document SET ForExport = @f WHERE DocumentId = @id", new { id, f = body.ForExport });
        await w.Log(s.ProjectId, s.VersionId, "document.export", "document", id, after: body);
        await w.Commit();
        return NoContent();
    }

    [HttpPut("trades/{id:long}/documents/order")]
    public async Task<IActionResult> SetTradeDocumentOrder(long id, [FromBody] DocOrderIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Trade(w, id);
        var ids = body.Ids ?? [];
        if (await w.Scalar<int>("""
            SELECT count(*)::int
            FROM Document
            WHERE DocumentId = ANY(@ids) AND TradeId = @id
            """, new { ids = ids.ToArray(), id }) != ids.Distinct().Count())
        {
            throw ApiException.Bad("Those files aren't all on this trade.");
        }
        for (var i = 0; i < ids.Count; i++)
        {
            await w.Exec("UPDATE Document SET SortOrder = @o WHERE DocumentId = @d", new { o = i + 1, d = ids[i] });
        }
        await w.Log(s.ProjectId, s.VersionId, "document.order", "trade", id);
        await w.Commit();
        return NoContent();
    }

    // ------------------------------------------------------------------ qualifications (was: clarifications)
    [HttpGet("qualification-sets")]
    public async Task<IActionResult> GetQualificationSets()
    {
        await using var c = await db.Open();
        return Ok(await c.QueryAsync("""
            SELECT s.QualificationSetId AS "setId", s.SetName AS "setName",
              (SELECT count(*) FROM QualificationSetLine l WHERE l.QualificationSetId = s.QualificationSetId) AS "lines"
            FROM QualificationSet s WHERE s.CompanyId = @cid AND s.IsActive ORDER BY s.SetName
            """, new { cid = HttpContext.Me().CompanyId }));
    }

    [HttpGet("trades/{id:long}/qualifications")]
    public async Task<IActionResult> GetQualifications(long id)
    {
        await using var c = await db.Open();
        var s = await Access.Trade(c, HttpContext.Me(), id);
        return Reply(await ScopeExtrasService.Quals(c, s.VersionId, id));
    }

    [HttpPost("trades/{id:long}/qualifications")]
    public async Task<IActionResult> AddQualification(long id, [FromBody] QualIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Trade(w, id);
        var kind = body.Kind ?? "qualification";
        if (kind is not ("assumption" or "exclusion" or "qualification"))
        {
            throw ApiException.Bad("Kind must be assumption, exclusion or qualification.");
        }
        var tradeId = body.ProjectWide == true ? (long?)null : id;
        var key = (await w.Scalar<decimal?>("""
            SELECT max(SortKey)
            FROM Qualification
            WHERE VersionId = @v AND TradeId IS NOT DISTINCT
            FROM @tradeId
            """, new { v = s.VersionId, tradeId }) ?? 0) + 1;
        var qid = await w.Scalar<long>(
            """
            INSERT INTO Qualification (VersionId, TradeId, Kind, SortKey, QualText, ShowToClient, ChangedBy)
            VALUES (@v, @tradeId, @kind, @key, coalesce(nullif(trim(@t), ''), 'New qualification'),
              coalesce(@show, true), @u)
            RETURNING QualificationId
            """,
            new
            {
                v = s.VersionId,
                tradeId,
                kind,
                key,
                t = body.QualText,
                show = body.ShowToClient,
                u = w.User.UserId,
            });
        await w.Log(s.ProjectId, s.VersionId, "qualification.create", "qualification", qid);
        await w.Commit();
        return Ok(await ScopeExtrasService.Quals(w.C, s.VersionId, id));
    }

    [HttpPatch("qualifications/{id:long}")]
    public async Task<IActionResult> UpdateQualification(
        long id,
        [FromBody] QualIn body,
        [FromQuery, BindRequired] long tradeId)
    {
        await using var w = await Work.Begin(HttpContext);
        var vid = await w.Scalar<long?>("""
            SELECT VersionId
            FROM Qualification
            WHERE QualificationId = @id
            """, new { id }) ?? throw ApiException.NotFound("Qualification");
        var s = await Access.Version(w, vid);
        if (body.Kind is not null and not ("assumption" or "exclusion" or "qualification"))
        {
            throw ApiException.Bad("Kind must be assumption, exclusion or qualification.");
        }
        decimal? key = null;
        if (body.MoveAfterId is long after)
        {
            var a = after == 0 ? 0 : await w.Scalar<decimal>("""
                SELECT SortKey
                FROM Qualification
                WHERE QualificationId = @after
                """, new { after });
            var b = await w.Scalar<decimal?>("""
                SELECT min(SortKey)
                FROM Qualification q
                WHERE q.VersionId = @vid AND q.TradeId IS NOT DISTINCT
                FROM (SELECT TradeId FROM Qualification WHERE QualificationId = @id) AND SortKey > @a
                  AND QualificationId <> @id
                """, new { vid, id, a });
            key = b is null ? a + 1 : Math.Round((a + b.Value) / 2, 4);
        }
        await w.Exec(
            """
            UPDATE Qualification
            SET Kind = coalesce(@Kind, Kind), QualText = coalesce(nullif(trim(@QualText), ''), QualText),
              ShowToClient = coalesce(@ShowToClient, ShowToClient),
              TradeId = CASE WHEN @ProjectWide IS NULL THEN TradeId WHEN @ProjectWide THEN NULL ELSE @tradeId END,
                SortKey = coalesce(@key, SortKey), ChangedAt = now(), ChangedBy = @u
            WHERE QualificationId = @id
            """,
            new { body.Kind, body.QualText, body.ShowToClient, body.ProjectWide, tradeId, key, id, u = w.User.UserId });
        await w.Log(s.ProjectId, vid, "qualification.update", "qualification", id);
        await w.Commit();
        return Ok(await ScopeExtrasService.Quals(w.C, vid, tradeId));
    }

    [HttpDelete("qualifications/{id:long}")]
    public async Task<IActionResult> DeleteQualification(long id, [FromQuery, BindRequired] long tradeId)
    {
        await using var w = await Work.Begin(HttpContext);
        var vid = await w.Scalar<long?>("""
            SELECT VersionId
            FROM Qualification
            WHERE QualificationId = @id
            """, new { id }) ?? throw ApiException.NotFound("Qualification");
        var s = await Access.Version(w, vid);
        await w.Exec("DELETE FROM Qualification WHERE QualificationId = @id", new { id });
        await w.Log(s.ProjectId, vid, "qualification.delete", "qualification", id);
        await w.Commit();
        return Ok(await ScopeExtrasService.Quals(w.C, vid, tradeId));
    }

    [HttpPost("trades/{id:long}/qualifications/apply-set")]
    public async Task<IActionResult> ApplyQualificationSet(long id, [FromBody] SetIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Trade(w, id);
        await Access.QualificationSet(w, body.SetId);
        var start = await w.Scalar<decimal?>("""
            SELECT max(SortKey)
            FROM Qualification
            WHERE VersionId = @v AND TradeId = @id
            """, new { v = s.VersionId, id }) ?? 0;
        var n = await w.Exec("""
            INSERT INTO Qualification (VersionId, TradeId, Kind, SortKey, QualText, ChangedBy)
            SELECT @v, @id, l.Kind, @start + row_number() OVER (ORDER BY l.SortOrder, l.QualificationSetLineId),
              l.QualText, @u
            FROM QualificationSetLine l WHERE l.QualificationSetId = @set
              AND NOT EXISTS (SELECT 1 FROM Qualification q
                  WHERE q.VersionId = @v AND q.TradeId = @id AND lower(q.QualText) = lower(l.QualText))
            """, new { v = s.VersionId, id, start, set = body.SetId, u = w.User.UserId });
        await w.Log(s.ProjectId, s.VersionId, "qualification.set", "trade", id, after: new { body.SetId, added = n });
        await w.Commit();
        return Ok(await ScopeExtrasService.Quals(w.C, s.VersionId, id));
    }

    // ------------------------------------------------------------------ base requirements checklist (was: general
    // scope)
    [HttpGet("versions/{id:long}/requirements")]
    public async Task<IActionResult> GetRequirements(long id)
    {
        await using var c = await db.Open();
        await Access.Version(c, HttpContext.Me(), id);
        return Reply(await ScopeExtrasService.Requirements(c, null, id));
    }

    [HttpPost("versions/{id:long}/requirements/lines")]
    public async Task<IActionResult> AddRequirementLine(long id, [FromBody] ReqLineIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, id);
        var set = await ScopeExtrasService.OwnSet(w, id);
        var n = Math.Clamp(body.Count ?? 1, 1, 50);
        var lo = body.AfterId is long a ? await w.Scalar<decimal>("""
            SELECT SortKey
            FROM RequirementLine
            WHERE RequirementLineId = @a AND RequirementSetId = @set
            """, new { a, set })
                                        : await w.Scalar<decimal?>("""
                                            SELECT max(SortKey)
                                            FROM RequirementLine
                                            WHERE RequirementSetId = @set
                                            """, new { set }) ?? 0;
        var hi = await w.Scalar<decimal?>("""
            SELECT min(SortKey)
            FROM RequirementLine
            WHERE RequirementSetId = @set AND SortKey > @lo
            """, new { set, lo }) ?? lo + n + 1;
        if ((hi - lo) / (n + 1) < 0.0005m)
        {
            await ScopeExtrasService.Renumber(w, set);
            lo = body.AfterId is long a2 ? await w.Scalar<decimal>("""
                SELECT SortKey
                FROM RequirementLine
                WHERE RequirementLineId = @a2
                """, new { a2 }) : await w.Scalar<decimal?>("""
                    SELECT max(SortKey)
                    FROM RequirementLine
                    WHERE RequirementSetId = @set
                    """, new { set }) ?? 0;
            hi = await w.Scalar<decimal?>("""
                SELECT min(SortKey)
                FROM RequirementLine
                WHERE RequirementSetId = @set AND SortKey > @lo
                """, new { set, lo }) ?? lo + n + 1;
        }
        var section = body.SectionName ?? (body.AfterId is long a3 ? await w.Scalar<string?>("""
            SELECT SectionName
            FROM RequirementLine
            WHERE RequirementLineId = @a3
            """, new { a3 }) : null) ?? "General";
        for (var i = 1; i <= n; i++)
        {
            var key = Math.Round(lo + (hi - lo) / (n + 1) * i, 4);
            var rid = await w.Scalar<long>("""
                INSERT INTO RequirementLine (RequirementSetId, SortKey, SectionName, IsHeading, LineText, Desired)
                VALUES (@set, @key, @section, coalesce(@h, false),
                  coalesce(nullif(trim(@t), ''), CASE WHEN @h THEN 'New section' ELSE 'New requirement' END),
                  coalesce(@d, CASE WHEN @h THEN NULL ELSE 'included' END)::DesiredKind)
                RETURNING RequirementLineId
                """, new { set, key, section, h = body.IsHeading, t = body.LineText, d = body.Desired });
            // every trade of this version gets the new line
            await w.Exec("""
                INSERT INTO ScopeLine (TradeId, Section, RequirementLineId, SortKey, IsHeading, LineText, Desired,
                  SkipInAdjustments, Indent, ChangedBy)
                SELECT t.TradeId, 'baserequirement', r.RequirementLineId, r.SortKey, r.IsHeading, r.LineText,
                  r.Desired, r.SkipInAdjustments, r.Indent, @u
                FROM Trade t
                JOIN RequirementLine r ON r.RequirementLineId = @rid
                WHERE t.VersionId = @id AND t.ArchivedAt IS NULL
                """, new { rid, id, u = w.User.UserId });
        }
        await w.Exec("""
            UPDATE ScopeLine l
            SET SortKey = r.SortKey
            FROM RequirementLine r, Trade t
            WHERE l.RequirementLineId = r.RequirementLineId AND t.TradeId = l.TradeId AND t.VersionId = @id
              AND l.SortKey <> r.SortKey
            """, new { id });
        await w.Log(s.ProjectId, id, "requirement.create", "version", id, after: new { count = n });
        await w.Commit();
        return Ok(await ScopeExtrasService.Requirements(w.C, null, id));
    }

    [HttpPatch("requirements/lines/{rid:long}")]
    public async Task<IActionResult> UpdateRequirementLine(
        long rid,
        [FromQuery, BindRequired] long versionId,
        [FromBody] ReqLinePatch body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, versionId);
        var set = await ScopeExtrasService.OwnSet(w, versionId);
        rid = await ScopeExtrasService.MapLine(w, set, rid);
        decimal? key = null;
        if (body.MoveAfterId is long after)
        {
            var a = after == 0 ? 0 : await w.Scalar<decimal>("""
                SELECT SortKey
                FROM RequirementLine
                WHERE RequirementLineId = @x
                """, new { x = await ScopeExtrasService.MapLine(w, set, after) });
            var b = await w.Scalar<decimal?>("""
                SELECT min(SortKey)
                FROM RequirementLine
                WHERE RequirementSetId = @set AND SortKey > @a AND RequirementLineId <> @rid
                """, new { set, a, rid });
            key = b is null ? a + 1 : Math.Round((a + b.Value) / 2, 4);
        }
        await w.Exec(
            """
            UPDATE RequirementLine
            SET SectionName = coalesce(@SectionName, SectionName),
              LineText = coalesce(nullif(trim(@LineText), ''), LineText),
              Desired = CASE WHEN @ClearDesired THEN NULL ELSE coalesce(@Desired::DesiredKind, Desired) END,
                IsHeading = coalesce(@IsHeading, IsHeading), SortKey = coalesce(@key, SortKey)
            WHERE RequirementLineId = @rid
            """,
            new
            {
                body.SectionName,
                body.LineText,
                body.Desired,
                ClearDesired = body.ClearDesired ?? false,
                body.IsHeading,
                key,
                rid,
            });
        // push the change to every trade's copy of the line (answers stay)
        await w.Exec("""
            UPDATE ScopeLine l
            SET LineText = r.LineText, Desired = r.Desired, IsHeading = r.IsHeading, SortKey = r.SortKey, ChangedBy = @u
            FROM RequirementLine r, Trade t
            WHERE r.RequirementLineId = @rid AND l.RequirementLineId = r.RequirementLineId
              AND t.TradeId = l.TradeId AND t.VersionId = @versionId
            """, new { rid, versionId, u = w.User.UserId });
        await Calc.Recalc.Version(w, versionId, "requirement.update");
        await w.Log(s.ProjectId, versionId, "requirement.update", "requirement", rid, after: body);
        await w.Commit();
        return Ok(await ScopeExtrasService.Requirements(w.C, null, versionId));
    }

    [HttpDelete("requirements/lines/{rid:long}")]
    public async Task<IActionResult> DeleteRequirementLine(long rid, [FromQuery, BindRequired] long versionId)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, versionId);
        var set = await ScopeExtrasService.OwnSet(w, versionId);
        rid = await ScopeExtrasService.MapLine(w, set, rid);
        await w.Exec("""
            UPDATE ScopeLine l
            SET ArchivedAt = now(), RequirementLineId = NULL
            FROM Trade t
            WHERE l.RequirementLineId = @rid AND t.TradeId = l.TradeId AND t.VersionId = @versionId
            """, new { rid, versionId });
        await w.Exec("DELETE FROM RequirementLine WHERE RequirementLineId = @rid", new { rid });
        await Calc.Recalc.Version(w, versionId, "requirement.delete");
        await w.Log(s.ProjectId, versionId, "requirement.delete", "requirement", rid);
        await w.Commit();
        return Ok(await ScopeExtrasService.Requirements(w.C, null, versionId));
    }

    [HttpPost("versions/{id:long}/requirements/apply-template")]
    public async Task<IActionResult> ApplyRequirementTemplate(long id, [FromBody] SetIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, id);
        await Access.RequirementSet(w, body.SetId);
        var set = await ScopeExtrasService.OwnSet(w, id);
        var start = await w.Scalar<decimal?>("""
            SELECT max(SortKey)
            FROM RequirementLine
            WHERE RequirementSetId = @set
            """, new { set }) ?? 0;
        var n = await w.Exec("""
            INSERT INTO RequirementLine (RequirementSetId, SortKey, SectionName, IsHeading, LineText, Desired,
              SkipInAdjustments, Indent)
            SELECT @set, @start + row_number() OVER (ORDER BY l.SortKey), l.SectionName, l.IsHeading, l.LineText,
              l.Desired, l.SkipInAdjustments, l.Indent
            FROM RequirementLine l
            WHERE l.RequirementSetId = @tpl
            AND NOT EXISTS (SELECT 1 FROM RequirementLine x
                WHERE x.RequirementSetId = @set AND lower(x.LineText) = lower(l.LineText))
            """, new { set, start, tpl = body.SetId });
        await w.Exec("""
            INSERT INTO ScopeLine (TradeId, Section, RequirementLineId, SortKey, IsHeading, LineText, Desired,
              SkipInAdjustments, Indent, ChangedBy)
            SELECT t.TradeId, 'baserequirement', r.RequirementLineId, r.SortKey, r.IsHeading, r.LineText, r.Desired,
              r.SkipInAdjustments, r.Indent, @u
            FROM Trade t JOIN RequirementLine r ON r.RequirementSetId = @set
            WHERE t.VersionId = @id AND t.ArchivedAt IS NULL
            AND NOT EXISTS (SELECT 1 FROM ScopeLine l
                WHERE l.TradeId = t.TradeId AND l.RequirementLineId = r.RequirementLineId)
            """, new { set, id, u = w.User.UserId });
        await w.Log(s.ProjectId, id, "requirement.template", "version", id, after: new { body.SetId, added = n });
        await w.Commit();
        return Ok(await ScopeExtrasService.Requirements(w.C, null, id));
    }
}
