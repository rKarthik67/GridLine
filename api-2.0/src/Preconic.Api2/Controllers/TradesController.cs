using Microsoft.AspNetCore.Mvc;
using Dapper;
using Npgsql;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Models;
using Preconic.Services;

namespace Preconic.Controllers;

[Tags("Bid board")]
public sealed class TradesController(Db db) : ApiControllerBase
{
    [HttpGet("versions/{id:long}/bid-board")]
    public async Task<IActionResult> GetBidBoard(long id)
    {
        await using var c = await db.Open();
        await Access.Version(c, HttpContext.Me(), id);
        var version = await c.QueryFirstAsync<VersionRow>($"""
            SELECT {ProjectService.VersionCols}
            FROM ProjectVersion
            WHERE VersionId = @id
            """, new { id });
        return Ok(new
        {
            version,
            zones = await ProjectService.Zones(c, id),
            trades = await TradeService.LoadTrades(c, null, id),
            budgets = await c.QueryAsync("""
                SELECT bc.BudgetColumnId AS "budgetColumnId", bc.BudgetName AS "budgetName",
                  (SELECT count(*) FROM BudgetValue x WHERE x.BudgetColumnId = bc.BudgetColumnId) AS "values"
                FROM BudgetColumn bc
                JOIN ProjectVersion v ON v.ProjectId = bc.ProjectId
                WHERE v.VersionId = @id
                ORDER BY bc.BudgetName
                """, new { id }),
            baselineName = version.BaselineName,
            totalsHash = await c.ExecuteScalarAsync<string?>("""
                SELECT TotalsHash
                FROM ProjectVersion
                WHERE VersionId = @id
                """, new { id }),
        });
    }

    [HttpGet("trades/{id:long}")]
    public async Task<IActionResult> GetTrade(long id)
    {
        await using var c = await db.Open();
        await Access.Trade(c, HttpContext.Me(), id);
        return Ok(await TradeService.One(c, null, id));
    }

    [HttpPost("versions/{id:long}/trades")]
    public async Task<IActionResult> AddTrade(long id, [FromBody] NewTradeIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, id);
        var (code, title, codeId) = await TradeService.ResolveCode(w, body.CsiCode, body.TradeName, body.CodeId);
        var scopeNo = await w.Scalar<int>("""
            SELECT coalesce(max(ScopeNo), 0) + 1
            FROM Trade
            WHERE VersionId = @id AND CsiCode = @code AND ArchivedAt IS NULL
            """, new { id, code });
        var tid = await w.Scalar<long>(
            """
            INSERT INTO Trade (VersionId, CodeId, CsiCode, TradeName, ScopeNo, KitId, EstimatorId, BidDueOn,
              BudgetValue, SortOrder, ChangedBy)
            VALUES (@id, @codeId, @code, @title, @scopeNo, @KitId, @EstimatorId, @BidDueOn, @BudgetValue,
                    (SELECT coalesce(max(SortOrder), 0) + 10 FROM Trade WHERE VersionId = @id),
                      @u) RETURNING TradeId
            """,
            new
            {
                id,
                codeId,
                code,
                title,
                scopeNo,
                body.KitId,
                body.EstimatorId,
                body.BidDueOn,
                body.BudgetValue,
                u = w.User.UserId,
            });
        await ScopeSetup.AddStandardLines(w, tid);
        await ScopeSetup.DefaultZoneSplit(w, tid);
        if (body.KitId is long kit)
        {
            await ScopeService.ApplyKit(w, tid, kit);
        }
        var (_, sum) = await Recalc.TradeAndSummary(w, tid, "trade.create");
        await w.Log(s.ProjectId, id, "trade.create", "trade", tid, after: new { code, title });
        await w.Commit();
        return Created($"/api/trades/{tid}", await TradeService.Reply(w, tid, sum));
    }

    [HttpPatch("trades/{id:long}")]
    public async Task<IActionResult> UpdateTrade(long id, [FromBody] TradePatch body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Trade(w, id);
        await TradeService.CheckRev(w, "Trade", "TradeId", id, body.RowRev);
        string? code = null, title = body.TradeName;
        long? codeId = body.CodeId;
        if (body.CsiCode is not null)
        {
            (code, title, codeId) = await TradeService.ResolveCode(w, body.CsiCode, body.TradeName, body.CodeId);
        }
        if (title is not null && string.IsNullOrWhiteSpace(title))
        {
            throw ApiException.Bad("Trade name can't be empty.");
        }
        var before = await w.One<dynamic>("""
            SELECT Adjustment, PlugAmount, BudgetValue, ClientNote, TeamNote, TradeName
            FROM Trade
            WHERE TradeId = @id
            """, new { id });
        await w.Exec(
            """
            UPDATE Trade
            SET TradeName = coalesce(@title, TradeName), CsiCode = coalesce(@code, CsiCode),
              CodeId = coalesce(@codeId, CodeId),
              Adjustment = coalesce(@Adjustment, Adjustment),
              PlugAmount = CASE WHEN @ClearPlug THEN NULL ELSE coalesce(@PlugAmount, PlugAmount) END,
              BudgetValue = CASE WHEN @ClearBudget THEN NULL ELSE coalesce(@BudgetValue, BudgetValue) END,
              ClientNote = CASE WHEN @SetClient THEN nullif(@ClientNote, '') ELSE ClientNote END,
              TeamNote = CASE WHEN @SetTeam THEN nullif(@TeamNote, '') ELSE TeamNote END,
              EstimatorId = coalesce(@EstimatorId, EstimatorId), BidDueOn = coalesce(@BidDueOn, BidDueOn),
                SortOrder = coalesce(@SortOrder, SortOrder),
              ChangedBy = @u
            WHERE TradeId = @id
            """,
            new
            {
                title,
                code,
                codeId,
                body.Adjustment,
                body.PlugAmount,
                ClearPlug = body.ClearPlug ?? false,
                body.BudgetValue,
                ClearBudget = body.ClearBudget ?? false,
                SetClient = body.ClientNote is not null,
                body.ClientNote,
                SetTeam = body.TeamNote is not null,
                body.TeamNote,
                body.EstimatorId,
                body.BidDueOn,
                body.SortOrder,
                u = w.User.UserId,
                id,
            });
        var (_, sum) = await Recalc.TradeAndSummary(w, id, "trade.update", body.ClientHash);
        var verb = body.PlugAmount is not null || body.ClearPlug == true
            ? "trade.plug"
            : body.ClientNote is not null || body.TeamNote is not null
                ? "trade.note"
                : body.Adjustment is not null ? "trade.adjust" : "trade.update";
        await w.Log(s.ProjectId, s.VersionId, verb, "trade", id, (object?)before, body);
        await w.Commit();
        return Ok(await TradeService.Reply(w, id, sum));
    }

    [HttpDelete("trades/{id:long}")]
    public async Task<IActionResult> DeleteTrade(long id)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Trade(w, id);
        await w.Exec("""
            UPDATE Trade
            SET ArchivedAt = now(), ChangedBy = @u
            WHERE TradeId = @id
            """, new { id, u = w.User.UserId });
        var sum = await Recalc.Summary(w, s.VersionId, "trade.delete");
        await w.Log(s.ProjectId, s.VersionId, "trade.delete", "trade", id);
        await w.Commit();
        return Ok(new { totalsHash = sum.Hash });
    }

    [HttpPut("trades/{id:long}/pick")]
    public async Task<IActionResult> PickBid(long id, [FromBody] CarryIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        w.User.Require("trade.pick");
        var s = await Access.Trade(w, id);
        if (body.BidId is long bid)
        {
            var ok = await w.One<string>("""
                SELECT State::text
                FROM Bid
                WHERE BidId = @bid AND TradeId = @id AND ArchivedAt IS NULL
                """, new { bid, id })
                     ?? throw ApiException.Bad("That bid is not on this trade.");
            if (ok is "disqualified" or "declined")
            {
                throw ApiException.Bad("A disqualified or declined bid can't be picked.");
            }
        }
        await w.Exec("""
            UPDATE Bid
            SET IsCarried = false, ChangedBy = @u
            WHERE TradeId = @id AND IsCarried
            """, new { id, u = w.User.UserId });
        if (body.BidId is long b2)
        {
            await w.Exec("""
                UPDATE Bid
                SET IsCarried = true, ChangedBy = @u
                WHERE BidId = @b2
                """, new { b2, u = w.User.UserId });
        }
        await w.Exec("UPDATE Trade SET ChangedBy = @u WHERE TradeId = @id", new { id, u = w.User.UserId });
        var (_, sum) = await Recalc.TradeAndSummary(w, id, "trade.pick", body.ClientHash);
        await w.Log(
            s.ProjectId,
            s.VersionId,
            body.BidId is null ? "bid.unpick" : "bid.pick",
            "trade",
            id,
            after: new { body.BidId });
        await w.Commit();
        return Ok(await TradeService.Reply(w, id, sum));
    }

    // Anticipated buyout from the Bid board (was: Trade summary "Buyout %" / "Anticipated Contract Value").
    // Either value sets the picked bid's anticipated buy savings, so Scope match's procurement analysis shows the same.
    [HttpPut("trades/{id:long}/buyout")]
    public async Task<IActionResult> SetBuyout(long id, [FromBody] BuyoutIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Trade(w, id);
        var given = (body.BuyoutPct is not null
            ? 1
            : 0) + (body.AnticipatedValue is not null ? 1 : 0) + (body.Clear == true ? 1 : 0);
        if (given != 1)
        {
            throw ApiException.Bad("Send one of: buyoutPct, anticipatedValue or clear.");
        }
        if (body.BuyoutPct is < -100 or > 100)
        {
            throw ApiException.Bad("Buyout % must be between -100 and 100.");
        }
        var picked = await w.One<(long bidId, decimal? total)>("""
            SELECT BidId, TotalAmount
            FROM Bid
            WHERE TradeId = @id AND IsCarried AND ArchivedAt IS NULL
            ORDER BY LaneNo
            LIMIT 1
            """, new { id });
        if (picked.bidId == 0 || picked.total is not > 0)
        {
            throw ApiException.Bad("Pick a bid first — the buyout comes from the picked bid's procurement analysis.");
        }
        var carried = await w.Scalar<decimal?>("""
            SELECT CarriedValue
            FROM Trade
            WHERE TradeId = @id
            """, new { id }) ?? picked.total.Value;
        decimal? quoteSavings = null;
        if (body.Clear != true)
        {
            // the trade's savings S = carried × % (or carried − anticipated); the bid holds S − (carried − picked),
            // like HPM
            var target = body.BuyoutPct is decimal p
                ? Rules.R2(carried * p / 100m)
                : Rules.R2(carried - body.AnticipatedValue!.Value);
            quoteSavings = Rules.R2(target - (carried - picked.total.Value));
        }
        await w.Exec("""
            UPDATE Bid
            SET BuyoutSavings = @quoteSavings, ChangedBy = @u
            WHERE BidId = @b
            """, new { quoteSavings, b = picked.bidId, u = w.User.UserId });
        await w.Exec("UPDATE Trade SET ChangedBy = @u WHERE TradeId = @id", new { id, u = w.User.UserId });
        var (_, sum) = await Recalc.TradeAndSummary(w, id, "trade.buyout", body.ClientHash);
        await w.Log(s.ProjectId, s.VersionId, "trade.buyout", "trade", id, after: body);
        await w.Commit();
        return Ok(await TradeService.Reply(w, id, sum));
    }

    [HttpPost("trades/{id:long}/bids")]
    public async Task<IActionResult> AddBid(long id, [FromBody] TradeBidIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Trade(w, id);
        var bidId = await TradeService.AddBid(w, id, body, "manual");
        var (_, sum) = await Recalc.TradeAndSummary(w, id, "bid.create");
        await w.Log(s.ProjectId, s.VersionId, "bid.create", "bid", bidId, after: body);
        await w.Commit();
        return Created("", await TradeService.Reply(w, id, sum));
    }

    [HttpPatch("bids/{id:long}")]
    public async Task<IActionResult> UpdateBid(long id, [FromBody] BidPatch body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Bid(w, id);
        await TradeService.CheckRev(w, "Bid", "BidId", id, body.RowRev);
        if (body.State is not null && !TradeService.States.Contains(body.State))
        {
            throw ApiException.Bad($"Unknown bid status '{body.State}'.");
        }
        if (body.BuyoutSavings is decimal bs && Math.Abs(bs) >= 1_000_000_000_000m)
        {
            throw ApiException.Bad("That buy savings amount is too large.");
        }
        var before = await w.One<dynamic>("""
            SELECT BidderName, BaseAmount, State::text AS State, BuyoutSavings
            FROM Bid
            WHERE BidId = @id
            """, new { id });
        await w.Exec(
            """
            UPDATE Bid SET BidderName = coalesce(nullif(trim(@BidderName), ''), BidderName),
              BaseAmount = CASE WHEN @ClearBase THEN NULL ELSE coalesce(@BaseAmount, BaseAmount) END,
              BuyoutSavings = CASE WHEN @ClearBuyout THEN NULL ELSE coalesce(round(@BuyoutSavings, 2), BuyoutSavings) END,
              BaseSource = CASE WHEN @BaseAmount IS NOT NULL THEN 'manual' ELSE BaseSource END,
              State = coalesce(@State::BidState, CASE WHEN @BaseAmount IS NOT NULL AND State IN ('invited','bidding') THEN 'posted'::BidState ELSE State END),
              ChangedBy = @u
            WHERE BidId = @id
            """,
            new
            {
                body.BidderName,
                body.BaseAmount,
                ClearBase = body.ClearBase ?? false,
                body.BuyoutSavings,
                ClearBuyout = body.ClearBuyout ?? false,
                body.State,
                u = w.User.UserId,
                id,
            });
        await w.Exec("""
            UPDATE Bid SET IsPosted = (BaseAmount IS NOT NULL AND State NOT IN ('invited','bidding','declined')),
                           IsCarried = IsCarried AND State NOT IN ('disqualified','declined')
            WHERE BidId = @id
            """, new { id });
        var (_, sum) = await Recalc.TradeAndSummary(w, s.TradeId!.Value, "bid.update", body.ClientHash);
        await w.Log(
            s.ProjectId,
            s.VersionId,
            body.State is not null
                ? "bid.status"
                : body.BuyoutSavings is not null || body.ClearBuyout == true ? "bid.buyout" : "bid.update",
            "bid",
            id,
            (object?)before,
            body);
        await w.Commit();
        return Ok(await TradeService.Reply(w, s.TradeId.Value, sum));
    }

    [HttpDelete("bids/{id:long}")]
    public async Task<IActionResult> DeleteBid(long id)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Bid(w, id);
        await w.Exec("""
            UPDATE Bid
            SET ArchivedAt = now(), IsCarried = false, LaneNo = -1 - (BidId % 30000)::int, ChangedBy = @u
            WHERE BidId = @id
            """, new { id, u = w.User.UserId });
        var (_, sum) = await Recalc.TradeAndSummary(w, s.TradeId!.Value, "bid.delete");
        await w.Log(s.ProjectId, s.VersionId, "bid.delete", "bid", id);
        await w.Commit();
        return Ok(await TradeService.Reply(w, s.TradeId.Value, sum));
    }

    // Bidder columns on scope match: order (lane letters follow it) and which ones are hidden (was: hide subcontractor
    // / column order)
    [HttpPut("trades/{id:long}/lanes")]
    public async Task<IActionResult> SetLanes(long id, [FromBody] LanesIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Trade(w, id);
        var bids = (await w.Query<long>("""
            SELECT BidId
            FROM Bid
            WHERE TradeId = @id AND ArchivedAt IS NULL
            ORDER BY LaneNo
            """, new { id })).ToList();
        if (body.Order is { Count: > 0 } order)
        {
            if (order.Count != bids.Count || order.Except(bids).Any())
            {
                throw ApiException.Bad("The new order must list every bid on this trade once.");
            }
            await w.Exec("""
                UPDATE Bid
                SET LaneNo = LaneNo + 10000
                WHERE TradeId = @id AND ArchivedAt IS NULL
                """, new { id });
            for (var i = 0; i < order.Count; i++)
            {
                await w.Exec("UPDATE Bid SET LaneNo = @n WHERE BidId = @b", new { n = (short)(i + 1), b = order[i] });
            }
        }
        if (body.Hidden is not null)
        {
            await w.Exec("""
                UPDATE Bid
                SET HiddenInScope = (BidId = ANY(@hidden))
                WHERE TradeId = @id AND ArchivedAt IS NULL
                """, new { id, hidden = body.Hidden.ToArray() });
        }
        await w.Log(s.ProjectId, s.VersionId, "trade.lanes", "trade", id, after: body);
        await w.Commit();
        return Ok(await TradeService.One(w.C, null, id));
    }

    [HttpPut("trades/{id:long}/zones")]
    public async Task<IActionResult> SetTradeZones(long id, [FromBody] ZonesIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Trade(w, id);
        if (await w.Scalar<bool>("SELECT ZonesFromScope FROM Trade WHERE TradeId = @id", new { id }))
        {
            throw ApiException.Bad("This trade's zone split comes from the zone amounts in Scope match. Change them "
                + "there (or clear them) to split it by hand.");
        }
        var total = body.Shares.Values.Sum();
        if (body.Shares.Values.Any(v => v < 0) || (body.Shares.Count > 0 && Math.Abs(total - 1m) > 0.0005m))
        {
            throw ApiException.Bad($"The zone split must add up to 100% (it adds up to {total * 100:0.##}%).");
        }
        await w.Exec("DELETE FROM TradeZone WHERE TradeId = @id", new { id });
        foreach (var (code, share) in body.Shares.Where(kv => kv.Value > 0))
        {
            var n = await w.Exec("""
                INSERT INTO TradeZone (TradeId, ZoneId, Share) SELECT @id, ZoneId, @share
                FROM Zone
                WHERE VersionId = @v AND ZoneCode = @code
                """, new { id, share, v = s.VersionId, code });
            if (n == 0)
            {
                throw ApiException.Bad($"Zone '{code}' is not in this version.");
            }
        }
        var (_, sum) = await Recalc.TradeAndSummary(w, id, "trade.zones");
        await w.Log(s.ProjectId, s.VersionId, "trade.zones", "trade", id, after: body.Shares);
        await w.Commit();
        return Ok(await TradeService.Reply(w, id, sum));
    }

    // ------------------------------------------------------------------ budgets
    [HttpGet("projects/{id:long}/budgets")]
    public async Task<IActionResult> GetBudgets(long id)
    {
        await using var c = await db.Open();
        await Access.Project(c, null, HttpContext.Me(), id, "viewer");
        var cols = (await c.QueryAsync<(long id, string name)>("""
            SELECT BudgetColumnId, BudgetName
            FROM BudgetColumn
            WHERE ProjectId = @id
            ORDER BY BudgetName
            """, new { id })).ToList();
        var vals = (await c.QueryAsync<(long id, string code, decimal amount)>("""
            SELECT v.BudgetColumnId, v.CsiCode, v.Amount
            FROM BudgetValue v
            JOIN BudgetColumn b ON b.BudgetColumnId = v.BudgetColumnId
            WHERE b.ProjectId = @id
            """, new { id })).ToLookup(x => x.id);
        return Ok(cols.Select(x => new
        {
            budgetColumnId = x.id,
            budgetName = x.name,
            values = vals[x.id].ToDictionary(v => v.code, v => v.amount),
        }));
    }

    [HttpPost("projects/{id:long}/budgets")]
    public async Task<IActionResult> AddBudget(long id, [FromBody] BudgetIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Project(w, id);
        if (string.IsNullOrWhiteSpace(body.BudgetName))
        {
            throw ApiException.Bad("Give the budget a name.");
        }
        var bid = await w.Scalar<long>("""
            INSERT INTO BudgetColumn (ProjectId, BudgetName)
            VALUES (@id, @n)
            ON CONFLICT (ProjectId, BudgetName) DO UPDATE SET BudgetName = EXCLUDED.BudgetName
            RETURNING BudgetColumnId
            """, new { id, n = body.BudgetName.Trim() });
        foreach (var v in body.Values ?? [])
        {
            await w.Exec("""
                INSERT INTO BudgetValue (BudgetColumnId, CsiCode, Amount)
                VALUES (@bid, @c, @a)
                ON CONFLICT (BudgetColumnId, CsiCode) DO UPDATE SET Amount = EXCLUDED.Amount
                """, new { bid, c = v.CsiCode.Trim(), a = v.Amount });
        }
        foreach (var vid in await w.Query<long>("""
            SELECT VersionId
            FROM ProjectVersion
            WHERE ProjectId = @id AND BaselineName = @n AND Status <> 'locked'
            """, new { id, n = body.BudgetName.Trim() }))
        { await Budgets.ApplyBaseline(w, vid);
        await Recalc.Version(w, vid, "budget.update"); }
        await w.Log(
            id, null, "budget.update", "budget", bid, after: new { body.BudgetName, count = body.Values?.Count ?? 0 });
        await w.Commit();
        return Ok(new { budgetColumnId = bid });
    }

    [HttpPost("versions/{id:long}/budgets/copy")]
    public async Task<IActionResult> CopyBudget(long id, [FromBody] CopyBudgetIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, id);
        var src = await Access.Version(w, body.FromVersionId, "viewer");
        if (src.ProjectId != s.ProjectId)
        {
            throw ApiException.Bad("Budgets can only be copied between versions of the same project.");
        }
        var n = await w.Exec("""
            UPDATE Trade t SET BudgetValue = f.BudgetValue FROM Trade f
            WHERE f.VersionId = @from AND f.ArchivedAt IS NULL AND t.VersionId = @id AND t.ArchivedAt IS NULL
              AND t.CsiCode = f.CsiCode AND t.ScopeNo = f.ScopeNo
            """, new { id, from = body.FromVersionId });
        await Recalc.Version(w, id, "budget.copy");
        await w.Log(
            s.ProjectId, id, "budget.copy", "version", id, after: new { from = body.FromVersionId, trades = n });
        await w.Commit();
        return Ok(new { trades = n });
    }

    [HttpGet("benchmarks")]
    public async Task<IActionResult> GetBenchmarks([FromQuery] string? csi, [FromQuery] string? type)
    {
        await using var c = await db.Open();
        return Ok(await c.QueryAsync("""
            SELECT CsiCode AS "csiCode", ProjectType AS "projectType", Projects AS "projects", LowPerSf AS "lowPerSf",
              MedianPerSf AS "medianPerSf", HighPerSf AS "highPerSf"
            FROM TradeBenchmark
            WHERE CompanyId = @cid AND (@csi IS NULL OR CsiCode = @csi)
              AND (@type IS NULL OR ProjectType = @type)
            ORDER BY CsiCode, ProjectType
            """, new { csi, type, cid = HttpContext.Me().CompanyId }));
    }
}
