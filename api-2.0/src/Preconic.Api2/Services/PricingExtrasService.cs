using Dapper;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Models;

namespace Preconic.Services;

/// <summary>Queries and helpers shared by the pricing extras endpoints and other parts of the API.</summary>
public static class PricingExtrasService
{
    internal static readonly string[] Statuses = ["proposed", "accepted", "rejected"];

    internal static string? Status(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "proposed" => "proposed",
        "accepted" or "approved" => "accepted",
        "rejected" => "rejected",
        _ => null,
    };

    internal static void CheckPct(decimal? q) { if (q is < 0 or > 1000)
    {
        throw ApiException.Bad("Quoted % must be between 0 and 1000.");
    } }

    internal static async Task CheckRev(Work w, string table, string key, long id, int? rowRev)
    {
        if (rowRev is not int rr)
        {
            return;
        }
        var cur = await w.One<(int rev, string? who)>($"""
            SELECT x.RowRev, (SELECT u.GivenName || ' ' || u.FamilyName FROM AppUser u WHERE u.UserId = x.ChangedBy)
            FROM {table} x
            WHERE x.{key} = @id
            """, new { id });
        if (cur.rev != rr)
        {
            throw ApiException.Clash(cur.who ?? "Someone");
        }
    }
}
