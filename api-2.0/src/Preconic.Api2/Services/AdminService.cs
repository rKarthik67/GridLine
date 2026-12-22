using Dapper;
using Preconic.Infrastructure;
using Preconic.Models;

namespace Preconic.Services;

/// <summary>Queries and helpers shared by the admin endpoints and other parts of the API.</summary>
public static class AdminService
{
    internal static readonly string[] Roles = ["admin", "manager", "estimator", "viewer"];

    internal static readonly string[] Groups = ["operations", "siteops", "corporate"];

    internal static Task<dynamic> Company(Npgsql.NpgsqlConnection c, long cid) => c.QueryFirstAsync("""
        SELECT CompanyId AS "companyId", Slug AS "slug", DisplayName AS "displayName", LegalName AS "legalName",
          TimeZone AS "timeZone", Currency AS "currency",
               BrandPrimary AS "brandPrimary", BrandAccent AS "brandAccent", HelpEmail::text AS "helpEmail",
                 ProjectNoPrefix AS "projectNoPrefix", NextProjectNo AS "nextProjectNo",
               Plan AS "plan", Status AS "status", TrialEndsOn AS "trialEndsOn", CreatedAt AS "createdAt",
               (SELECT count(*) FROM AppUser u WHERE u.CompanyId = co.CompanyId AND u.IsActive) AS "users",
               (SELECT count(*) FROM Project p WHERE p.CompanyId = co.CompanyId AND p.ArchivedAt IS NULL) AS "projects",
               (SELECT count(*) FROM TradePartner p WHERE p.CompanyId = co.CompanyId) AS "partners"
        FROM Company co WHERE CompanyId = @cid
        """, new { cid });

    internal static async Task SavePartnerDetails(
        Npgsql.NpgsqlConnection c,
        Npgsql.NpgsqlTransaction t,
        long id,
        PartnerIn body)
    {
        if (body.ContactName is not null || body.ContactEmail is not null || body.ContactPhone is not null)
        {
            var pid = await c.ExecuteScalarAsync<long?>("""
                SELECT PersonId
                FROM PartnerPerson
                WHERE PartnerId = @id
                ORDER BY IsPrimary DESC, PersonId
                LIMIT 1
                """, new { id }, t);
            if (pid is null && (body.ContactName is { Length: > 0 } || body.ContactEmail is { Length: > 0 }))
            {
                await c.ExecuteAsync("""
                    INSERT INTO PartnerPerson (PartnerId, FullName, Email, Phone, IsPrimary)
                    VALUES (@id, coalesce(nullif(trim(@n), ''), @e), nullif(trim(@e), '')::citext, @p, true)
                    """, new { id, n = body.ContactName, e = body.ContactEmail, p = body.ContactPhone }, t);
            }
            else if (pid is long x)
            {
                await c.ExecuteAsync("""
                    UPDATE PartnerPerson
                    SET FullName = coalesce(nullif(trim(@n), ''), FullName),
                      Email = CASE WHEN @e IS NULL THEN Email ELSE nullif(trim(@e), '')::citext END,
                      Phone = coalesce(@p, Phone)
                    WHERE PersonId = @x
                    """, new { x, n = body.ContactName, e = body.ContactEmail, p = body.ContactPhone }, t);
            }
        }
        if (body.City is not null || body.StateCode is not null)
        {
            var bid = await c.ExecuteScalarAsync<long?>("""
                SELECT PartnerBranchId
                FROM PartnerBranch
                WHERE PartnerId = @id
                ORDER BY IsHeadOffice DESC, PartnerBranchId
                LIMIT 1
                """, new { id }, t);
            if (bid is null)
            {
                await c.ExecuteAsync("""
                    INSERT INTO PartnerBranch (PartnerId, City, StateCode, IsHeadOffice)
                    VALUES (@id, @c, upper(@s), true)
                    """, new { id, c = body.City, s = body.StateCode }, t);
            }
            else
            {
                await c.ExecuteAsync("""
                    UPDATE PartnerBranch
                    SET City = coalesce(@c, City), StateCode = coalesce(upper(@s), StateCode)
                    WHERE PartnerBranchId = @b
                    """, new { b = bid, c = body.City, s = body.StateCode }, t);
            }
        }
        if (body.CsiCodes is not null)
        {
            await c.ExecuteAsync("DELETE FROM PartnerCode WHERE PartnerId = @id", new { id }, t);
            await c.ExecuteAsync("""
                INSERT INTO PartnerCode (PartnerId, CodeId) SELECT DISTINCT @id, w.CodeId
                FROM WorkCode w
                JOIN CodeGroup g ON g.GroupId = w.GroupId
                JOIN CodeEdition e ON e.EditionId = g.EditionId AND e.IsCurrent
                WHERE w.CsiCode = ANY(@codes)
                ON CONFLICT DO NOTHING
                """, new { id, codes = body.CsiCodes }, t);
        }
    }

    internal static Task Audit(
        Npgsql.NpgsqlConnection c,
        CurrentUser me,
        string verb,
        string subjectType,
        object key,
        object? after = null,
        Npgsql.NpgsqlTransaction? t = null) =>
        c.ExecuteAsync("""
            INSERT INTO ActivityEvent (UserId, Verb, SubjectType, SubjectKey, AfterState)
            VALUES (@u, @verb, @st, @sk, @a::jsonb)
            """,
            new
            {
                u = me.UserId,
                verb,
                st = subjectType,
                sk = key.ToString(),
                a = after is null ? null : Jsonb.Text(after),
            }, t);
}
