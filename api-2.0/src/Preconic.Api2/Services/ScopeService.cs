using System.Text.Json;
using Dapper;
using Npgsql;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Models;

namespace Preconic.Services;

/// <summary>Queries and helpers shared by the scope endpoints and other parts of the API.</summary>
public static class ScopeService
{
    internal const string LineCols = "LineId, Section::text AS Section, SortKey, IsHeading, LineText, Desired::text "
        + "AS Desired, SkipInAdjustments, Indent, LineNote, ZoneId, RequirementLineId, "
        + "SumId, RowRev";

    internal const string AnswerCols = """
        a.LineId, a.BidId, a.Kind::text AS Kind, a.Amount, a.AnswerText, a.Formula, a.CellColour, a.Note, a.Source, a.RowRev, a.ChangedAt,
        (SELECT u.GivenName || ' ' || u.FamilyName FROM AppUser u WHERE u.UserId = a.ChangedBy) AS ChangedByName
        """;

    public static async Task<object> Load(NpgsqlConnection c, NpgsqlTransaction? tx, long tradeId) => new
    {
        tradeId,
        trade = await TradeService.One(c, tx, tradeId),
        lines = await c.QueryAsync<LineDto>($"""
            SELECT {LineCols}
            FROM ScopeLine
            WHERE TradeId = @tradeId AND ArchivedAt IS NULL
            ORDER BY CASE Section WHEN 'baserequirement' THEN 1 WHEN 'tradeitem' THEN 2 ELSE 3 END, SortKey, LineId
            """, new { tradeId }, tx),
        answers = await c.QueryAsync<AnswerDto>($"""
            SELECT {AnswerCols}
            FROM ScopeAnswer a
            JOIN Bid b ON b.BidId = a.BidId
            WHERE b.TradeId = @tradeId AND b.ArchivedAt IS NULL
            """, new { tradeId }, tx),
        zones = await c.QueryAsync("""
            SELECT z.ZoneId AS "zoneId", z.ZoneCode AS "zoneCode", z.ZoneName AS "zoneName",
              z.FloorArea AS "floorArea", z.AreaUnit AS "areaUnit",
                   z.UnitCount AS "unitCount", z.UnitLabel AS "unitLabel", z.IsRemainder AS "isRemainder",
                     z.Colour AS "colour"
            FROM Zone z JOIN Trade t ON t.VersionId = z.VersionId WHERE t.TradeId = @tradeId ORDER BY z.SortOrder
            """, new { tradeId }, tx),
        invites = await c.QueryAsync("""
            SELECT i.InviteId AS "inviteId", i.BidId AS "bidId", i.PartnerId AS "partnerId",
              tp.CompanyName AS "companyName", i.SentToEmail::text AS "email",
                   i.Status::text AS "status", i.SentAt AS "sentAt", i.OpenedAt AS "openedAt",
                     i.SubmittedAt AS "submittedAt", i.ExpiresAt AS "expiresAt",
                   (SELECT s.SubmissionId FROM BidSubmission s WHERE s.InviteId = i.InviteId AND s.Decision = 'pending' ORDER BY s.SubmissionId DESC LIMIT 1) AS "pendingSubmissionId"
            FROM BidInvite i
            JOIN TradePartner tp ON tp.PartnerId = i.PartnerId
            WHERE i.TradeId = @tradeId
            ORDER BY i.InviteId
            """, new { tradeId }, tx),
        readings = await c.QueryAsync("""
            SELECT r.ReadingId AS "readingId", r.BidId AS "bidId", r.Status::text AS "status",
              r.FinishedAt AS "finishedAt",
                   (SELECT count(*) FROM ProposalSuggestion s WHERE s.ReadingId = r.ReadingId AND s.Decision = 'pending') AS "pending"
            FROM ProposalReading r JOIN Bid b ON b.BidId = r.BidId WHERE b.TradeId = @tradeId ORDER BY r.ReadingId DESC
            """, new { tradeId }, tx),
    };

    internal static async Task<object> Estimate(NpgsqlConnection c, NpgsqlTransaction? t, long id)
    {
        var rows = (await c.QueryAsync("""
            SELECT EstimateLineId AS "estimateLineId", LineText AS "lineText", Qty AS "qty", UomCode AS "uomCode",
              UnitCost AS "unitCost", LineTotal AS "lineTotal"
            FROM EstimateLine
            WHERE TradeId = @id
            ORDER BY SortKey
            """, new { id }, t)).ToList();
        var total = await c.ExecuteScalarAsync<decimal?>("""
            SELECT sum(LineTotal)
            FROM EstimateLine
            WHERE TradeId = @id
            """, new { id }, t) ?? 0;
        return new { rows, total };
    }

    /// <summary>Adds a scope kit's lines to the end of the trade items (skips lines whose text is already
    /// there).</summary>
    public static async Task<int> ApplyKit(Work w, long tradeId, long kitId)
    {
        await Access.ScopeKit(w, kitId);   // the kit must belong to the caller's company
        var start = await w.Scalar<decimal?>("""
            SELECT max(SortKey)
            FROM ScopeLine
            WHERE TradeId = @tradeId AND Section = 'tradeitem'
            """, new { tradeId }) ?? 0;
        return await w.Exec("""
            INSERT INTO ScopeLine (TradeId, Section, SortKey, IsHeading, LineText, Desired, SkipInAdjustments, Indent,
              ChangedBy)
            SELECT @tradeId, 'tradeitem', @start + row_number() OVER (ORDER BY k.SortKey, k.KitLineId), k.IsHeading,
              k.LineText, k.Desired, k.SkipInAdjustments, k.Indent, @u
            FROM ScopeKitLine k WHERE k.KitId = @kitId
              AND NOT EXISTS (SELECT 1 FROM ScopeLine l
                  WHERE l.TradeId = @tradeId AND l.ArchivedAt IS NULL AND lower(l.LineText) = lower(k.LineText))
            """, new { tradeId, kitId, start, u = w.User.UserId });
    }

    /// <summary>
    /// n sort keys between two neighbouring trade item lines (fractional, so inserting never renumbers;
    /// only when the gap is used up the section is renumbered 10, 20, 30 … and the keys worked out again).
    /// </summary>
    internal static async Task<List<decimal>> KeysFor(
        Work w,
        long tradeId,
        long? beforeLineId,
        long? afterLineId,
        int n,
        bool atStart = false)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            decimal lo, hi;
            async Task<decimal> KeyOf(long lid) => await w.Scalar<decimal?>("""
                SELECT SortKey
                FROM ScopeLine
                WHERE LineId = @lid AND TradeId = @tradeId AND Section = 'tradeitem' AND ArchivedAt IS NULL
                """, new { lid, tradeId })
                                                  ?? throw ApiException.Bad("That row is not a trade item on this "
                                                      + "trade.");
            var min = await w.Scalar<decimal?>("""
                SELECT min(SortKey)
                FROM ScopeLine
                WHERE TradeId = @tradeId AND Section = 'tradeitem' AND ArchivedAt IS NULL AND SortKey >= 0
                """, new { tradeId });
            var max = await w.Scalar<decimal?>("""
                SELECT max(SortKey)
                FROM ScopeLine
                WHERE TradeId = @tradeId AND Section = 'tradeitem' AND ArchivedAt IS NULL
                """, new { tradeId });
            if (beforeLineId is long b)
            {
                hi = await KeyOf(b);
                lo = await w.Scalar<decimal?>("""
                    SELECT max(SortKey)
                    FROM ScopeLine
                    WHERE TradeId = @tradeId AND Section = 'tradeitem' AND ArchivedAt IS NULL AND SortKey < @hi
                      AND SortKey >= 0
                    """, new { tradeId, hi }) ?? hi - n - 1;
            }
            else if (afterLineId is long a)
            {
                lo = await KeyOf(a);
                hi = await w.Scalar<decimal?>("""
                    SELECT min(SortKey)
                    FROM ScopeLine
                    WHERE TradeId = @tradeId AND Section = 'tradeitem' AND ArchivedAt IS NULL AND SortKey > @lo
                    """, new { tradeId, lo }) ?? lo + n + 1;
            }
            else if (atStart) { hi = min ?? n + 1;
            lo = hi - n - 1; }
            else { lo = max ?? 0;
            hi = lo + n + 1; }
            var step = Math.Round((hi - lo) / (n + 1), 4);
            if (step >= 0.0005m)
            {
                return Enumerable.Range(1, n).Select(i => Math.Round(lo + step * i, 4)).ToList();
            }
            await w.Exec("""
                UPDATE ScopeLine l
                SET SortKey = x.n * 10
                FROM (SELECT LineId, row_number() OVER (ORDER BY SortKey, LineId) AS n FROM ScopeLine
                  WHERE TradeId = @tradeId AND Section = 'tradeitem' AND SortKey >= 0) x WHERE l.LineId = x.LineId
                """, new { tradeId });
        }
        throw new ApiException(500, "Could not place the rows.");
    }
}
