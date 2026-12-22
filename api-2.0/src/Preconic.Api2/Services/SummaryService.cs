using Dapper;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Models;

namespace Preconic.Services;

/// <summary>Queries and helpers shared by the summary endpoints and other parts of the API.</summary>
public static class SummaryService
{
    internal static readonly string[] FeeParts = ["genreq", "precon", "genconds", "reserves", "bond", "cover"];

    internal static readonly string[] Reserves = ["reserveproject", "reservedesign", "reserveescalation"];

    public static Task<dynamic> CarveOuts(Work w, long versionId) => w.C.QueryFirstAsync("""
        SELECT v.ApplyFeeExcludes AS "applyFeeExcludes", v.FeeExcludes AS "feeExcludes",
          v.ExcludeGenreqFromDirect AS "excludeGenreqFromDirect",
               v.ReservePrecon AS "reservePrecon", v.ReserveGenconds AS "reserveGenconds",
               coalesce((SELECT m.RatePct FROM VersionMarkup m WHERE m.VersionId = v.VersionId AND m.MarkupCode = 'fee'), (SELECT t.DefaultRatePct * 100 FROM MarkupType t WHERE t.MarkupCode = 'fee')) AS "feePct",
               coalesce((SELECT m.IsOff FROM VersionMarkup m WHERE m.VersionId = v.VersionId AND m.MarkupCode = 'fee'),
                 false) AS "feeOff"
        FROM ProjectVersion v WHERE v.VersionId = @versionId
        """, new { versionId });

    /// <summary>The executive summary as the page shows it, plus the inputs so the browser can recalculate as you
    /// type.</summary>
    public static async Task<object> Build(Work w, long versionId)
    {
        var (input, zones, budgets) = await Recalc.SummaryInput(w, versionId);
        var lines = Rules.Summary(input);
        var hash = Rules.TotalsHash(lines.Select(l => (decimal?)l.Amount));
        var zoneInfo = await ProjectService.Zones(w.C, versionId);
        var indirect = await w.Query("""
            SELECT IndirectId AS "indirectId", ItemName AS "itemName", Amount AS "amount", OutsideFee AS "outsideFee",
              SortOrder AS "sortOrder", Description AS "description", IsOff AS "isOff"
            FROM IndirectItem
            WHERE VersionId = @versionId
            ORDER BY SortOrder, IndirectId
            """, new { versionId });
        var offCodes = (await w.Query<string>("""
            SELECT MarkupCode
            FROM VersionMarkup
            WHERE VersionId = @versionId AND IsOff
            """, new { versionId })).ToHashSet();
        var area = input.GrossArea;
        return new
        {
            versionId, totalsHash = hash, grossArea = area,
            lines = lines.Select(l => new
            {
                l.Name, l.Kind, l.Code, l.RatePct, l.Amount, l.PerArea, l.PctOfContract, l.Zones,
                isOff = l.Code is not null && offCodes.Contains(l.Code),
                budgetAmount = l.Code is null ? null : budgets.GetValueOrDefault(l.Code),
                editable = l.Kind is "markup" or "tax" or "custom",
            }),
            input, zones = zoneInfo, indirect,
            markups = await ProjectService.Markups(w.C, versionId),
            zoneReserves = await Recalc.ZoneReserveCodes(w, versionId),
            carveOuts = await CarveOuts(w, versionId),
            // Potential buyout savings (was: HPM Summary "Potential Buyout Savings"): the picked bids' anticipated buy
            // savings.
            buyout = await w.One<BuyoutTotals>("""
                SELECT coalesce(sum(BuyoutSavings), 0) AS Savings,
                  count(*) FILTER (WHERE coalesce(BuyoutSavings, 0) <> 0)::int AS Trades
                FROM Trade WHERE VersionId = @versionId AND ArchivedAt IS NULL
                """, new { versionId }),
        };
    }
}
