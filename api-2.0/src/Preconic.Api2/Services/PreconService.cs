using Dapper;
using Npgsql;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Models;

namespace Preconic.Services;

/// <summary>Queries and helpers shared by the precon endpoints and other parts of the API.</summary>
public static class PreconService
{
    internal static readonly string[] Groups = ["operations", "siteops", "corporate"];

    public static async Task<object> Load(NpgsqlConnection c, NpgsqlTransaction? t, long versionId)
    {
        var tasks = (await c.QueryAsync("""
            SELECT a.ActivityId AS "activityId", a.ActivityName AS "taskName", a.ProjectId IS NOT NULL AS "isAdhoc"
            FROM VersionTask vt
            JOIN Activity a ON a.ActivityId = vt.ActivityId
            WHERE vt.VersionId = @versionId
            ORDER BY vt.SortOrder, a.ActivityId
            """, new { versionId }, t)).ToList();
        var members = (await c.QueryAsync<Row>("""
            SELECT p.PreconMemberId, p.StaffId, s.FullName AS StaffName, p.StaffRoleId, r.RoleName, p.RoleLabel,
              p.TeamGroup, p.SortKey, p.PostingRate,
                   coalesce(p.QuotedRate, r.DefaultRate) AS QuotedRate, p.RowRev
            FROM PreconMember p
            LEFT JOIN Staff s ON s.StaffId = p.StaffId
            LEFT JOIN StaffRole r ON r.StaffRoleId = p.StaffRoleId
            WHERE p.VersionId = @versionId
            ORDER BY CASE p.TeamGroup WHEN 'operations' THEN 1 WHEN 'siteops' THEN 2 ELSE 3 END, p.SortKey,
              p.PreconMemberId
            """, new { versionId }, t)).ToList();
        var hours = (await c.QueryAsync<(long mid, long aid, decimal h)>("""
            SELECT t.PreconMemberId, t.ActivityId, t.Hours
            FROM PreconMemberTask t
            JOIN PreconMember p ON p.PreconMemberId = t.PreconMemberId
            JOIN VersionTask vt ON vt.VersionId = p.VersionId AND vt.ActivityId = t.ActivityId
            WHERE p.VersionId = @versionId AND t.Hours > 0
            """, new { versionId }, t)).ToLookup(x => x.mid);
        foreach (var m in members)
        {
            m.Hours = hours[m.PreconMemberId].ToDictionary(x => x.aid, x => x.h);
            m.TotalHours = m.Hours.Values.Sum();
            m.Labour = m.Hours.Values.Sum(h => Rules.R2(h * m.PostingRate));
        }
        return new
        {
            versionId,
            tasks,
            members,
            totals = new { hours = members.Sum(m => m.TotalHours), labour = members.Sum(m => m.Labour) },
        };
    }

    internal static async Task<IResult> Done(
        Work w,
        long versionId,
        long projectId,
        string verb,
        object key,
        object? after = null)
    {
        var sum = await Recalc.Summary(w, versionId, verb);
        await w.Log(projectId, versionId, verb, "precon", key, after: after);
        await w.Commit();
        return Results.Ok(new { team = await Load(w.C, null, versionId), totalsHash = sum.Hash });
    }
}
