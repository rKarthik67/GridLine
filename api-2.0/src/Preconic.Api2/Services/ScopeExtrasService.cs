using Dapper;
using Preconic.Infrastructure;
using Preconic.Models;

namespace Preconic.Services;

/// <summary>Queries and helpers shared by the scope extras endpoints and other parts of the API.</summary>
public static class ScopeExtrasService
{
    internal static async Task<object> Quals(Npgsql.NpgsqlConnection c, long versionId, long tradeId) => new
    {
        trade = await c.QueryAsync(QSql + " AND q.TradeId = @tradeId ORDER BY q.SortKey", new { versionId, tradeId }),
        project = await c.QueryAsync(QSql + " AND q.TradeId IS NULL ORDER BY q.SortKey", new { versionId }),
    };

    internal const string QSql = """
        SELECT q.QualificationId AS "qualificationId", q.TradeId AS "tradeId", q.Kind AS "kind",
          q.QualText AS "qualText", q.ShowToClient AS "showToClient",
               q.ChangedAt AS "changedAt",
                 (SELECT u.GivenName || ' ' || u.FamilyName FROM AppUser u WHERE u.UserId = q.ChangedBy) AS "changedByName"
        FROM Qualification q WHERE q.VersionId = @versionId
        """;

    internal static async Task<object> Requirements(
        Npgsql.NpgsqlConnection c,
        Npgsql.NpgsqlTransaction? t,
        long versionId)
    {
        var set = await c.QueryFirstOrDefaultAsync("""
            SELECT r.RequirementSetId AS "setId", r.SetName AS "setName", r.IsTemplate AS "isTemplate"
            FROM ProjectVersion v
            JOIN RequirementSet r ON r.RequirementSetId = v.RequirementSetId
            WHERE v.VersionId = @versionId
            """, new { versionId }, t);
        var lines = await c.QueryAsync("""
            SELECT r.RequirementLineId AS "requirementLineId", r.SortKey AS "sortKey", r.SectionName AS "sectionName",
              r.IsHeading AS "isHeading", r.LineText AS "lineText", r.Desired::text AS "desired",
                   (SELECT count(*) FROM ScopeLine l JOIN Trade tr ON tr.TradeId = l.TradeId AND tr.VersionId = @versionId WHERE l.RequirementLineId = r.RequirementLineId AND l.ArchivedAt IS NULL) AS "trades"
            FROM ProjectVersion v
            JOIN RequirementLine r ON r.RequirementSetId = v.RequirementSetId
            WHERE v.VersionId = @versionId
            ORDER BY r.SortKey, r.RequirementLineId
            """, new { versionId }, t);
        var templates = await c.QueryAsync("""
            SELECT RequirementSetId AS "setId", SetName AS "setName",
              (SELECT count(*) FROM RequirementLine l WHERE l.RequirementSetId = s.RequirementSetId) AS "lines"
            FROM RequirementSet s
            WHERE s.IsTemplate
            AND s.CompanyId = (SELECT p.CompanyId FROM ProjectVersion v JOIN Project p ON p.ProjectId = v.ProjectId
                WHERE v.VersionId = @versionId)
            ORDER BY SetName
            """, new { versionId }, t);
        return new { set, lines, templates };
    }

    /// <summary>
    /// Copy-on-write: the version gets its own checklist the first time it's edited, so the company template and
    /// other versions are never changed. Its trades' base requirement lines are pointed at the copy.
    /// </summary>
    internal static async Task<long> OwnSet(Work w, long versionId)
    {
        var cur = await w.One<(long? set, bool tpl, string? name, int users)>("""
            SELECT v.RequirementSetId, coalesce(r.IsTemplate, false), r.SetName,
                   (SELECT count(*)::int FROM ProjectVersion x WHERE x.RequirementSetId = v.RequirementSetId)
            FROM ProjectVersion v
            LEFT JOIN RequirementSet r ON r.RequirementSetId = v.RequirementSetId
            WHERE v.VersionId = @versionId
            """, new { versionId });
        if (cur.set is long s0 && !cur.tpl && cur.users == 1)
        {
            return s0;
        }
        var pname = await w.Scalar<string>("""
            SELECT p.ProjectName || ' v' || v.VersionNo
            FROM ProjectVersion v
            JOIN Project p ON p.ProjectId = v.ProjectId
            WHERE v.VersionId = @versionId
            """, new { versionId });
        var set = await w.Scalar<long>("""
            INSERT INTO RequirementSet (CompanyId, SetName, IsTemplate)
            SELECT p.CompanyId, @n, false
            FROM ProjectVersion v
            JOIN Project p ON p.ProjectId = v.ProjectId
            WHERE v.VersionId = @versionId
            RETURNING RequirementSetId
            """, new { n = $"{pname} – base requirements", versionId });
        if (cur.set is long old)
        {
            await w.Exec("""
                DROP TABLE IF EXISTS mreq;
                CREATE TEMP TABLE mreq ON COMMIT DROP AS SELECT RequirementLineId AS old, nextval(pg_get_serial_sequence('preconicai.requirementline','requirementlineid')) AS new FROM RequirementLine WHERE RequirementSetId = @old;
                INSERT INTO RequirementLine (RequirementLineId, RequirementSetId, SortKey, SectionName, IsHeading, LineText, Desired, SkipInAdjustments, Indent) OVERRIDING SYSTEM VALUE
                SELECT m.new, @set, r.SortKey, r.SectionName, r.IsHeading, r.LineText, r.Desired, r.SkipInAdjustments, r.Indent FROM RequirementLine r JOIN mreq m ON m.old = r.RequirementLineId;
                UPDATE ScopeLine l SET RequirementLineId = m.new FROM mreq m, Trade t WHERE l.RequirementLineId = m.old AND t.TradeId = l.TradeId AND t.VersionId = @versionId;
                """, new { old, set, versionId });
        }
        await w.Exec("""
            UPDATE ProjectVersion
            SET RequirementSetId = @set
            WHERE VersionId = @versionId
            """, new { set, versionId });
        return set;
    }

    /// <summary>After a copy-on-write the client may still send the template's line id; find the copy by text and
    /// position.</summary>
    internal static async Task<long> MapLine(Work w, long set, long rid) =>
        await w.Scalar<long?>("""
            SELECT RequirementLineId
            FROM RequirementLine
            WHERE RequirementLineId = @rid AND RequirementSetId = @set
            """, new { rid, set })
        ?? await w.Scalar<long?>("""
            SELECT c.RequirementLineId
            FROM RequirementLine o
            JOIN RequirementLine c ON c.RequirementSetId = @set AND c.SortKey = o.SortKey
              AND c.LineText = o.LineText
            WHERE o.RequirementLineId = @rid LIMIT 1
            """, new { rid, set }) ?? throw ApiException.NotFound("Requirement line");

    internal static Task Renumber(Work w, long set) => w.Exec("""
        UPDATE RequirementLine r
        SET SortKey = x.n * 10
        FROM (SELECT RequirementLineId,
          row_number() OVER (ORDER BY SortKey, RequirementLineId) AS n
          FROM RequirementLine
          WHERE RequirementSetId = @set) x
        WHERE r.RequirementLineId = x.RequirementLineId
        """, new { set });
}
