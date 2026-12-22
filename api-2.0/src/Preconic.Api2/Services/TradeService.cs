using Dapper;
using Npgsql;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Models;

namespace Preconic.Services;

/// <summary>Queries and helpers shared by the trades endpoints and other parts of the API.</summary>
public static class TradeService
{
    internal const string TradeCols = """
        t.TradeId, t.VersionId, t.CsiCode, t.CodeId, t.TradeName, t.ScopeNo, t.KitId, t.EstimatorId, t.BidDueOn, t.LowestValue, t.CarriedValue, t.Adjustment,
        t.BudgetValue, t.BudgetDelta, t.BuyoutPct, t.BuyoutSavings, t.AnticipatedValue, t.PlugAmount, t.ClientNote, t.TeamNote, t.SortOrder, t.RowRev, t.ChangedAt, t.ZonesFromScope,
        (SELECT u.GivenName || ' ' || u.FamilyName FROM AppUser u WHERE u.UserId = t.ChangedBy) AS ChangedByName
        """;

    internal const string BidCols = """
        b.BidId, b.TradeId, b.LaneNo, b.BidderName, b.PartnerId, b.State::text AS State, b.IsPosted, b.IsCarried, b.BaseAmount, b.ScopeAdjustments, b.TotalAmount,
        coalesce(tp.AddedByUser, false) AS AddedByUser, b.BaseSource, b.RowRev, b.HiddenInScope, b.BuyoutSavings,
        (SELECT pp.Email::text FROM PartnerPerson pp WHERE pp.PersonId = b.PersonId OR (b.PersonId IS NULL AND pp.PartnerId = b.PartnerId) ORDER BY pp.IsPrimary DESC LIMIT 1) AS Email,
        (SELECT pp.FullName FROM PartnerPerson pp WHERE pp.PersonId = b.PersonId OR (b.PersonId IS NULL AND pp.PartnerId = b.PartnerId) ORDER BY pp.IsPrimary DESC LIMIT 1) AS Contact
        """;

    public static async Task<List<TradeDto>> LoadTrades(
        NpgsqlConnection c,
        NpgsqlTransaction? tx,
        long versionId,
        long? tradeId = null)
    {
        var args = new { versionId, tradeId };
        var trades = (await c.QueryAsync<TradeDto>($"""
            SELECT {TradeCols}
            FROM Trade t
            WHERE t.VersionId = @versionId AND t.ArchivedAt IS NULL
              AND (@tradeId IS NULL OR t.TradeId = @tradeId)
            ORDER BY t.SortOrder NULLS LAST, t.CsiCode, t.ScopeNo
            """, args, tx)).ToList();
        var bids = (await c.QueryAsync<BidDto>($"""
            SELECT {BidCols}
            FROM Bid b
            JOIN Trade t ON t.TradeId = b.TradeId
            LEFT JOIN TradePartner tp ON tp.PartnerId = b.PartnerId
            WHERE t.VersionId = @versionId AND b.ArchivedAt IS NULL
              AND (@tradeId IS NULL OR t.TradeId = @tradeId)
            ORDER BY b.LaneNo
            """, args, tx)).ToLookup(b => b.TradeId);
        var shares = (await c.QueryAsync<(long tradeId, string zoneCode, decimal share)>("""
            SELECT tz.TradeId, z.ZoneCode, tz.Share
            FROM TradeZone tz
            JOIN Zone z ON z.ZoneId = tz.ZoneId
            JOIN Trade t ON t.TradeId = tz.TradeId
            WHERE t.VersionId = @versionId AND (@tradeId IS NULL OR t.TradeId = @tradeId)
            """, args, tx)).ToLookup(x => x.tradeId);
        var bench = (await c.QueryAsync<Benchmark>("""
            SELECT t.CsiCode, round(min(t.CarriedValue / v.GrossArea), 2) AS LowPerSf,
                   round((percentile_cont(0.5) WITHIN GROUP (ORDER BY t.CarriedValue / v.GrossArea))::numeric, 2) AS MedianPerSf,
                   round(max(t.CarriedValue / v.GrossArea), 2) AS HighPerSf, count(*)::int AS Projects
            FROM Trade t
            JOIN ProjectVersion v ON v.VersionId = t.VersionId AND v.IsPrimary
            JOIN Project p ON p.ProjectId = v.ProjectId
            JOIN ProjectVersion me ON me.VersionId = @versionId JOIN Project mp ON mp.ProjectId = me.ProjectId
            WHERE t.ArchivedAt IS NULL AND t.CarriedValue > 0 AND v.GrossArea > 0
              AND p.ProjectId <> mp.ProjectId AND p.ArchivedAt IS NULL
              AND p.CompanyId = mp.CompanyId   -- a company's benchmarks come only from its own past projects
              AND p.ProjectType IS NOT DISTINCT
              FROM mp.ProjectType AND p.Stage IN ('submitted','awarded','lost','bidding')
            GROUP BY t.CsiCode
            """, args, tx)).ToDictionary(b => b.CsiCode);
        foreach (var t in trades)
        {
            t.Bids = bids[t.TradeId].ToList();
            var ranked = t.Bids.Where(b => b.IsPosted
                && b.State != "disqualified"
                && b.TotalAmount != null).OrderBy(b => b.TotalAmount).ToList();
            for (var i = 0; i < ranked.Count; i++)
            {
                ranked[i].Rank = i > 0 && ranked[i - 1].TotalAmount == ranked[i].TotalAmount
                    ? ranked[i - 1].Rank
                    : i + 1;
            }
            t.ZoneShares = shares[t.TradeId].ToDictionary(x => x.zoneCode, x => x.share);
            t.Benchmark = bench.GetValueOrDefault(t.CsiCode);
        }
        return trades;
    }

    public static async Task<TradeDto> One(NpgsqlConnection c, NpgsqlTransaction? tx, long tradeId)
    {
        var vid = await c.ExecuteScalarAsync<long>("""
            SELECT VersionId
            FROM Trade
            WHERE TradeId = @tradeId
            """, new { tradeId }, tx);
        return (await LoadTrades(c, tx, vid, tradeId)).FirstOrDefault() ?? throw ApiException.NotFound("Trade");
    }

    /// <summary>Standard reply to a trade edit: the trade as saved plus the confirmed roll-up fingerprint.</summary>
    internal static async Task<object> Reply(Work w, long tradeId, Recalc.SummaryResult s) =>
        new { trade = await One(w.C, w.Tx, tradeId), totalsHash = s.Hash, matched = s.Matched };

    internal static readonly string[] States = [
        "invited",
        "bidding",
        "posted",
        "late",
        "incomplete",
        "notplansspecs",
        "undecided",
        "disqualified",
        "declined",
    ];

    /// <summary>The company a trade belongs to (through its project), for directory lookups.</summary>
    public static Task<long> CompanyOfTrade(Work w, long tradeId) =>
        w.Scalar<long>("""
            SELECT p.CompanyId
            FROM Trade t
            JOIN Project p ON p.ProjectId = t.ProjectId
            WHERE t.TradeId = @tradeId
            """, new { tradeId });

    public static async Task<long> AddBid(Work w, long tradeId, TradeBidIn body, string source)
    {
        var cid = await CompanyOfTrade(w, tradeId);
        var name = body.BidderName?.Trim();
        long? partnerId = body.PartnerId;
        if (partnerId is long pid)
        {
            name ??= await w.One<string>("""
                SELECT CompanyName
                FROM TradePartner
                WHERE PartnerId = @pid AND CompanyId = @cid
                """, new { pid, cid }) ?? throw ApiException.Bad("Unknown trade partner.");
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            throw ApiException.Bad("Give the bidder a name.");
        }
        partnerId ??= await w.Scalar<long?>("""
            SELECT PartnerId
            FROM TradePartner
            WHERE CompanyId = @cid AND lower(CompanyName) = lower(@name)
            """, new { name, cid });
        partnerId ??= await w.Scalar<long>("""
            INSERT INTO TradePartner (CompanyId, CompanyName, AddedByUser)
            VALUES (@cid, @name, true)
            RETURNING PartnerId
            """, new { name, cid });
        long? personId = null;
        if (!string.IsNullOrWhiteSpace(body.Email) || !string.IsNullOrWhiteSpace(body.Contact))
        {
            personId = await w.Scalar<long?>("""
                SELECT PersonId
                FROM PartnerPerson
                WHERE PartnerId = @partnerId AND (Email = @e::citext OR (@e IS NULL AND FullName = @n))
                LIMIT 1
                """,
                new { partnerId, e = body.Email?.Trim(), n = body.Contact?.Trim() });
            personId ??= await w.Scalar<long>("""
                INSERT INTO PartnerPerson (PartnerId, FullName, Email, IsPrimary)
                VALUES (@partnerId, coalesce(@n, @e), @e,
                  NOT EXISTS (SELECT 1 FROM PartnerPerson WHERE PartnerId = @partnerId))
                RETURNING PersonId
                """,
                new { partnerId, e = body.Email?.Trim(), n = body.Contact?.Trim() });
        }
        if (await w.Scalar<bool>("""
            SELECT EXISTS (SELECT 1 FROM Bid WHERE TradeId = @tradeId AND PartnerId = @partnerId AND ArchivedAt IS NULL)
            """, new { tradeId, partnerId }))
        {
            throw new ApiException(409, $"{name} is already bidding on this trade.", "duplicate");
        }
        var state = body.State is null ? (body.BaseAmount is null ? "invited" : "posted") : body.State;
        if (!States.Contains(state))
        {
            throw ApiException.Bad($"Unknown bid status '{state}'.");
        }
        return await w.Scalar<long>(
            """
            INSERT INTO Bid (TradeId, PartnerId, PersonId, BidderName, LaneNo, State, IsPosted, BaseAmount,
              BaseSource,
              ChangedBy)
            VALUES (@tradeId, @partnerId, @personId, @name,
              (SELECT coalesce(max(LaneNo), 0) + 1 FROM Bid WHERE TradeId = @tradeId AND LaneNo > 0),
                    @state::BidState, @posted, @BaseAmount, @source, @u) RETURNING BidId
            """,
            new
            {
                tradeId,
                partnerId,
                personId,
                name,
                state,
                posted = body.BaseAmount is not null && state is not ("invited" or "bidding" or "declined"),
                body.BaseAmount,
                source,
                u = w.User.UserId,
            });
    }

    internal static async Task<(string code, string title, long? codeId)> ResolveCode(
        Work w,
        string? csi,
        string? title,
        long? codeId)
    {
        var code = NormaliseCsi(csi);
        if (codeId is long cid)
        {
            var row = await w.One<(string, string)>("""
                SELECT CsiCode, CodeTitle
                FROM WorkCode
                WHERE CodeId = @cid
                """, new { cid });
            if (row.Item1 is null)
            {
                throw ApiException.Bad("Unknown CSI code.");
            }
            return (row.Item1, string.IsNullOrWhiteSpace(title) ? row.Item2 : title.Trim(), cid);
        }
        if (code is null)
        {
            throw ApiException.Bad("A CSI code like '08 44 00' is required.");
        }
        var match = await w.One<(long id, string t)>("""
            SELECT w.CodeId, w.CodeTitle
            FROM WorkCode w
            JOIN CodeGroup g ON g.GroupId = w.GroupId
            JOIN CodeEdition e ON e.EditionId = g.EditionId
            WHERE w.CsiCode = @code ORDER BY e.IsCurrent DESC LIMIT 1
            """, new { code });
        var name = string.IsNullOrWhiteSpace(title) ? match.t : title.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw ApiException.Bad("Give the trade a name.");
        }
        return (code, name, match.id == 0 ? null : match.id);
    }

    /// <summary>"084400", "08-44-00", "08 44 00" → "08 44 00". Anything else is kept as typed.</summary>
    public static string? NormaliseCsi(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
        {
            return null;
        }
        var digits = new string(s.Where(char.IsDigit).ToArray());
        return digits.Length == 6 ? $"{digits[..2]} {digits[2..4]} {digits[4..]}" : s.Trim();
    }

    public static async Task CheckRev(Work w, string table, string key, long id, int? rowRev)
    {
        if (rowRev is null)
        {
            return;
        }
        // Not every table has ChangedBy (TeamMember, PreconMember, PriceOption, ProvisionalSum, UnitRate don't),
        // so read it through to_jsonb: missing column → null → "Someone".
        var cur = await w.One<(int rev, string? who)>($"""
            SELECT x.RowRev,
              (SELECT u.GivenName || ' ' || u.FamilyName FROM AppUser u WHERE u.UserId = (to_jsonb(x) ->> 'changedby')::bigint)
            FROM {table} x
            WHERE x.{key} = @id FOR UPDATE
            """, new { id });
        if (cur.rev != 0 && cur.rev != rowRev)
        {
            throw ApiException.Clash(cur.who ?? "Someone");
        }
    }
}
