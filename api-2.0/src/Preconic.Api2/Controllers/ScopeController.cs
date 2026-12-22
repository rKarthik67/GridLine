using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Dapper;
using Npgsql;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Models;
using Preconic.Services;

namespace Preconic.Controllers;

[Tags("Scope match")]
public sealed class ScopeController(Db db) : ApiControllerBase
{
    [HttpGet("trades/{id:long}/scope")]
    public async Task<IActionResult> GetScope(long id)
    {
        await using var c = await db.Open();
        await Access.Trade(c, HttpContext.Me(), id);
        return Reply(await ScopeService.Load(c, null, id));
    }

    // One cell or many (paste, fill down). All in one transaction; the trade and roll-up are recalculated once.
    [HttpPut("answers")]
    public async Task<IActionResult> SetAnswers([FromBody] AnswersIn body)
    {
        if (body.Items is null || body.Items.Count == 0)
        {
            throw ApiException.Bad("Nothing to save.");
        }
        if (body.Items.Count > 5000)
        {
            throw ApiException.Bad("Paste at most 5,000 cells at a time.");
        }
        await using var w = await Work.Begin(HttpContext);
        w.User.Require("scope.edit");
        var bidIds = body.Items.Select(i => i.BidId).Distinct().ToArray();
        var tradeIds = (await w.Query<long>("""
            SELECT DISTINCT TradeId
            FROM Bid
            WHERE BidId = ANY(@bidIds) AND ArchivedAt IS NULL
            """, new { bidIds })).ToList();
        if (tradeIds.Count != 1)
        {
            throw ApiException.Bad("All cells must be on one trade.");
        }
        var tradeId = tradeIds[0];
        var s = await Access.Trade(w, tradeId);
        var lines = (await w.Query<(long id, string section, bool heading, bool remainder)>("""
            SELECT l.LineId, l.Section::text, l.IsHeading, coalesce(z.IsRemainder, false)
            FROM ScopeLine l
            LEFT JOIN Zone z ON z.ZoneId = l.ZoneId
            WHERE l.TradeId = @tradeId AND l.ArchivedAt IS NULL
            """, new { tradeId })).ToDictionary(l => l.id);
        foreach (var it in body.Items)
        {
            if (!lines.TryGetValue(it.LineId, out var line))
            {
                throw ApiException.Bad("A scope line is not on this trade (it may have been deleted).");
            }
            if (line.heading)
            {
                continue;
            }
            if (it.RowRev is int rr && body.Force != true)
            {
                var cur = await w.One<(int rev, string? who)>("""
                    SELECT a.RowRev,
                      (SELECT u.GivenName || ' ' || u.FamilyName FROM AppUser u WHERE u.UserId = a.ChangedBy)
                    FROM ScopeAnswer a
                    WHERE a.LineId = @l AND a.BidId = @b FOR UPDATE
                    """, new { l = it.LineId, b = it.BidId });
                if (cur.rev != 0 && cur.rev != rr && rr != 0)
                {
                    throw ApiException.Clash(cur.who ?? "Someone", new { it.LineId, it.BidId });
                }
                if (cur.rev != 0 && rr == 0)
                {
                    throw ApiException.Clash(cur.who ?? "Someone", new { it.LineId, it.BidId });
                }
            }
            if (it.CellColour is not null and not ("red" or "yellow" or "green"))
            {
                throw ApiException.Bad("Cell colour must be red, yellow or green.");
            }
            if (it.Value is null)
            {   // colour / note only
                await w.Exec(
                    """
                    INSERT INTO ScopeAnswer (LineId, BidId, CellColour, Note, ChangedBy)
                    VALUES (@l, @b, @col, nullif(@note, ''), @u)
                    ON CONFLICT (LineId, BidId) DO UPDATE SET CellColour = CASE WHEN @clear THEN NULL ELSE coalesce(@col, ScopeAnswer.CellColour) END,
                      Note = CASE WHEN @note IS NULL THEN ScopeAnswer.Note ELSE nullif(@note, '') END,
                        ChangedBy = @u
                    """,
                    new
                    {
                        l = it.LineId,
                        b = it.BidId,
                        col = it.CellColour,
                        clear = it.ClearColour ?? false,
                        note = it.Note,
                        u = w.User.UserId,
                    });
                continue;
            }
            var a = Rules.ParseAnswer(it.Value);
            if (line.section == "zone")
            {   // zone lines hold the bidder's amount for that zone (they never count in scope adjustments)
                if (line.remainder)
                {
                    throw ApiException.Bad("This zone is the remainder of the base bid; it's calculated from the bid "
                        + "total minus the other zones.");
                }
                if (a.Kind is not ("amount" or "blank"))
                {
                    throw ApiException.Bad("Zone rows take an amount (or nothing), e.g. 125000.");
                }
            }
            await w.Exec(
                """
                INSERT INTO ScopeAnswer (LineId, BidId, Kind, Amount, AnswerText, Formula, CellColour, Note, Source,
                  ChangedBy)
                VALUES (@l, @b, @kind::AnswerKind, @amount, @text, @formula, @col, nullif(@note, ''), 'manual', @u)
                ON CONFLICT (LineId, BidId) DO UPDATE SET Kind = EXCLUDED.Kind, Amount = EXCLUDED.Amount,
                  AnswerText = EXCLUDED.AnswerText, Formula = EXCLUDED.Formula,
                  CellColour = CASE WHEN @clear THEN NULL ELSE coalesce(@col, ScopeAnswer.CellColour) END,
                  Note = CASE WHEN @note IS NULL THEN ScopeAnswer.Note ELSE nullif(@note, '') END,
                    Source = 'manual',
                    ChangedBy = @u
                """,
                new
                {
                    l = it.LineId,
                    b = it.BidId,
                    kind = a.Kind,
                    amount = a.Amount,
                    text = a.Text,
                    formula = a.Formula,
                    col = it.CellColour,
                    clear = it.ClearColour ?? false,
                    note = it.Note,
                    u = w.User.UserId,
                });
        }
        var (_, sum) = await Recalc.TradeAndSummary(w, tradeId, "answer.update", body.ClientHash);
        var first = body.Items[0];
        await w.Log(
            s.ProjectId,
            s.VersionId,
            "answer.update",
            "answer",
            body.Items.Count == 1 ? $"{first.LineId}:{first.BidId}" : $"{tradeId}:{body.Items.Count} cells",
            after: body.Items.Count <= 20 ? body.Items : null);
        await w.Commit();
        var keys = body.Items.Select(i => $"{i.LineId}:{i.BidId}").ToArray();
        return Ok(new
        {
            answers = await w.C.QueryAsync<AnswerDto>($"""
                SELECT {ScopeService.AnswerCols}
                FROM ScopeAnswer a
                WHERE (a.LineId::text || ':' || a.BidId::text) = ANY(@keys)
                """, new { keys }),
            trade = await TradeService.One(w.C, null, tradeId), totalsHash = sum.Hash, matched = sum.Matched,
        });
    }

    // Insert 1, 10 or 50 rows (or a header row) before a row, after a row, or at the end of the trade items — like the
    // original right-click menu.
    [HttpPost("trades/{id:long}/lines")]
    public async Task<IActionResult> AddLine(long id, [FromBody] NewScopeLineIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        w.User.Require("scope.edit");
        var s = await Access.Trade(w, id);
        if ((body.Section ?? "tradeitem") != "tradeitem")
        {
            throw ApiException.Bad("Only trade item lines can be added here. Base requirements come from the base "
                + "requirements checklist; zone lines from the project's zones.");
        }
        var n = Math.Clamp(body.Count ?? 1, 1, 50);
        var keys = await ScopeService.KeysFor(w, id, body.BeforeLineId, body.AfterLineId, n);
        var ids = new List<long>();
        foreach (var key in keys)
        {
            ids.Add(await w.Scalar<long>("""
                INSERT INTO ScopeLine (TradeId, Section, SortKey, IsHeading, LineText, Desired, Indent, ChangedBy)
                VALUES (@id, 'tradeitem', @key, coalesce(@IsHeading, false), coalesce(trim(@LineText), ''),
                  @Desired::DesiredKind, coalesce(@Indent, 0), @u)
                RETURNING LineId
                """, new { id, key, body.IsHeading, body.LineText, body.Desired, body.Indent, u = w.User.UserId }));
        }
        await w.Log(
            s.ProjectId,
            s.VersionId,
            "line.create",
            "line",
            ids[0],
            after: new { count = n, body.BeforeLineId, body.AfterLineId, body.IsHeading });
        await w.Commit();
        var lines = await w.C.QueryAsync<LineDto>($"""
            SELECT {ScopeService.LineCols}
            FROM ScopeLine
            WHERE LineId = ANY(@ids)
            ORDER BY SortKey
            """, new { ids = ids.ToArray() });
        return Created("", new { lines, firstLineId = ids[0] });
    }

    [HttpPatch("lines/{id:long}")]
    public async Task<IActionResult> UpdateLine(long id, [FromBody] LinePatch body)
    {
        await using var w = await Work.Begin(HttpContext);
        w.User.Require("scope.edit");
        var s = await Access.Line(w, id);
        await TradeService.CheckRev(w, "ScopeLine", "LineId", id, body.RowRev);
        var section = await w.Scalar<string>("SELECT Section::text FROM ScopeLine WHERE LineId = @id", new { id });
        if (section != "tradeitem"
            && (body.LineText is not null
                || body.IsHeading is not null
                || body.MoveAfterLineId is not null
                || body.MoveBeforeLineId is not null))
        {
            throw ApiException.Bad(section == "zone"
                ? "Zone lines follow the project's zones and can't be edited here."
                : "Base requirement text is locked. Change it in the requirement set.");
        }
        if (body.LineText is not null && await w.Scalar<long?>(
            "SELECT SumId FROM ScopeLine WHERE LineId = @id", new { id }) is not null)
        {
            throw ApiException.Bad("This is an allowance line. Change its text on the Allowances page.");
        }
        if (body.Indent is < 0 or > 6)
        {
            throw ApiException.Bad("Indent must be between 0 and 6.");
        }
        decimal? key = null;
        if (body.MoveAfterLineId is not null || body.MoveBeforeLineId is not null)
        {
            var tid = await w.Scalar<long>("SELECT TradeId FROM ScopeLine WHERE LineId = @id", new { id });
            // take it out of the order first
            await w.Exec("UPDATE ScopeLine SET SortKey = -SortKey - 1000000 WHERE LineId = @id", new { id });
            key = (await ScopeService.KeysFor(
                w,
                tid,
                body.MoveBeforeLineId,
                body.MoveAfterLineId is 0 ? null : body.MoveAfterLineId,
                1,
                atStart: body.MoveAfterLineId is 0))[0];
        }
        await w.Exec(
            """
            UPDATE ScopeLine SET LineText = coalesce(nullif(trim(@LineText), ''), LineText),
              Desired = CASE WHEN @ClearDesired THEN NULL ELSE coalesce(@Desired::DesiredKind, Desired) END,
              IsHeading = coalesce(@IsHeading, IsHeading), Indent = coalesce(@Indent, Indent),
                SkipInAdjustments = coalesce(@SkipInAdjustments, SkipInAdjustments),
              LineNote = CASE WHEN @LineNote IS NULL THEN LineNote ELSE nullif(@LineNote, '') END,
                SortKey = coalesce(@key, SortKey), ChangedBy = @u
            WHERE LineId = @id
            """,
            new
            {
                body.LineText,
                body.Desired,
                ClearDesired = body.ClearDesired ?? false,
                body.IsHeading,
                body.Indent,
                body.SkipInAdjustments,
                body.LineNote,
                key,
                u = w.User.UserId,
                id,
            });
        Recalc.SummaryResult? sum = null;
        if (body.SkipInAdjustments is not null || body.IsHeading is not null)
        {
            (_, sum) = await Recalc.TradeAndSummary(w, s.TradeId!.Value, "line.update");
        }
        await w.Log(s.ProjectId, s.VersionId, "line.update", "line", id, after: body);
        await w.Commit();
        return Ok(new { line = await w.C.QueryFirstAsync<LineDto>($"""
            SELECT {ScopeService.LineCols}
            FROM ScopeLine
            WHERE LineId = @id
            """, new { id }), totalsHash = sum?.Hash });
    }

    [HttpDelete("lines/{id:long}")]
    public async Task<IActionResult> DeleteLine(long id)
    {
        await using var w = await Work.Begin(HttpContext);
        w.User.Require("scope.edit");
        var s = await Access.Line(w, id);
        if (await w.Scalar<string>("SELECT Section::text FROM ScopeLine WHERE LineId = @id", new { id }) != "tradeitem")
        {
            throw ApiException.Bad("Only trade item lines can be deleted.");
        }
        if (await w.Scalar<long?>("SELECT SumId FROM ScopeLine WHERE LineId = @id", new { id }) is not null)
        {
            throw ApiException.Bad("This is an allowance line. Remove the allowance on the Allowances page.");
        }
        await w.Exec("""
            UPDATE ScopeLine
            SET ArchivedAt = now(), ChangedBy = @u
            WHERE LineId = @id
            """, new { id, u = w.User.UserId });
        var (_, sum) = await Recalc.TradeAndSummary(w, s.TradeId!.Value, "line.delete");
        await w.Log(s.ProjectId, s.VersionId, "line.delete", "line", id);
        await w.Commit();
        return Ok(new { totalsHash = sum.Hash });
    }

    [HttpPost("trades/{id:long}/apply-kit")]
    public async Task<IActionResult> ApplyKit(long id, [FromBody] KitIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        w.User.Require("scope.edit");
        var s = await Access.Trade(w, id);
        var n = await ScopeService.ApplyKit(w, id, body.KitId);
        await w.Exec("UPDATE Trade SET KitId = @k WHERE TradeId = @id", new { k = body.KitId, id });
        await w.Log(s.ProjectId, s.VersionId, "trade.kit", "trade", id, after: new { body.KitId, lines = n });
        await w.Commit();
        return Ok(new { added = n });
    }

    // ------------------------------------------------------------------ internal estimate tab
    [HttpGet("trades/{id:long}/estimate")]
    public async Task<IActionResult> GetEstimate(long id)
    {
        await using var c = await db.Open();
        await Access.Trade(c, HttpContext.Me(), id);
        return Reply(await ScopeService.Estimate(c, null, id));
    }

    [HttpPut("trades/{id:long}/estimate")]
    public async Task<IActionResult> SetEstimate(long id, [FromBody] List<EstimateRow> rows)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Trade(w, id);
        await w.Exec("DELETE FROM EstimateLine WHERE TradeId = @id", new { id });
        var k = 1;
        foreach (var r in rows.Where(r => !string.IsNullOrWhiteSpace(r.LineText)
            || r.Qty is not null
            || r.UnitCost is not null))
        {
            await w.Exec("""
                INSERT INTO EstimateLine (TradeId, SortKey, LineText, Qty, UomCode, UnitCost)
                VALUES (@id, @k, coalesce(nullif(trim(@LineText), ''), '—'), @Qty, nullif(@UomCode, ''), @UnitCost)
                """,
                new { id, k = k++, r.LineText, r.Qty, UomCode = r.UomCode?.Trim().ToUpperInvariant(), r.UnitCost });
        }
        await w.Log(s.ProjectId, s.VersionId, "estimate.update", "trade", id, after: new { rows = k - 1 });
        await w.Commit();
        return Ok(await ScopeService.Estimate(w.C, null, id));
    }

    // ------------------------------------------------------------------ scratch pad
    [HttpGet("trades/{id:long}/scratch")]
    public async Task<IActionResult> GetScratch(long id)
    {
        await using var c = await db.Open();
        await Access.Trade(c, HttpContext.Me(), id);
        var sheet = await c.ExecuteScalarAsync<string?>("""
            SELECT Sheet::text
            FROM ScratchSheet
            WHERE TradeId = @id
            """, new { id });
        return Content(sheet ?? "{}", "application/json");
    }

    [HttpPut("trades/{id:long}/scratch")]
    public async Task<IActionResult> SetScratch(long id, [FromBody] JsonElement sheet)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Trade(w, id);
        var text = sheet.GetRawText();
        if (text.Length > 1_000_000)
        {
            throw ApiException.Bad("The scratch pad is too large (1 MB max).");
        }
        await w.Exec("""
            INSERT INTO ScratchSheet (TradeId, Sheet)
            VALUES (@id, @t::jsonb)
            ON CONFLICT (TradeId) DO UPDATE SET Sheet = EXCLUDED.Sheet, ChangedAt = now()
            """, new { id, t = text });
        await w.Log(s.ProjectId, s.VersionId, "scratch.update", "trade", id);
        await w.Commit();
        return NoContent();
    }
}
