using Dapper;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Live;
using Preconic.Models;

namespace Preconic.Services;

/// <summary>Queries and helpers shared by the projects endpoints and other parts of the API.</summary>
public static class ProjectService
{
    public const string VersionCols = "VersionId, VersionNo, VersionLabel, IsPrimary, Status, GrossArea, "
        + "BuildMonths, FeePct, BaselineName, CopiedFromVersionId, CreatedAt, RowRev, "
        + "ZonesSetArea, PrimaryAreaUnit, PrimaryUnitLabel, TotalUnits";

    public static readonly string[] AreaUnits = ["SF", "RSF", "GSF", "USF"];

    public static readonly string[] UnitLabels = ["N/A", "Unit", "MW", "Key", "Space"];

    /// <summary>Gross area = the zones' SF (minus zones marked "exclude SF") when "zones equal total project area" is
    /// on;
    /// total units = the units of zones that use the primary unit of quantity.</summary>
    public static Task SyncZoneTotals(Work w, long versionId) => w.Exec("""
        UPDATE ProjectVersion v SET
          GrossArea = CASE WHEN v.ZonesSetArea AND EXISTS (SELECT 1 FROM Zone z WHERE z.VersionId = v.VersionId)
                           THEN (SELECT coalesce(sum(z.FloorArea) FILTER (WHERE NOT z.ExcludeFromTotal), 0) FROM Zone z WHERE z.VersionId = v.VersionId) ELSE v.GrossArea END,
          TotalUnits = (SELECT coalesce(sum(z.UnitCount),
            0) FROM Zone z WHERE z.VersionId = v.VersionId AND z.UnitLabel = v.PrimaryUnitLabel AND v.PrimaryUnitLabel <> 'N/A')
        WHERE v.VersionId = @versionId
        """, new { versionId });

    public static async Task<object> Detail(Npgsql.NpgsqlConnection c, long id, string access)
    {
        var p = await c.QueryFirstAsync("""
            SELECT ProjectId AS "projectId", ProjectNo AS "projectNo", ProjectName AS "projectName",
              Stage::text AS "stage", ClientName AS "clientName",
                   ProjectType AS "projectType", ContractType AS "contractType", DivisionId AS "divisionId",
                     BranchId AS "branchId", Street AS "street",
                   City AS "city", StateCode AS "stateCode", CountyName AS "countyName", PostalCode AS "postalCode",
                     BidDueOn AS "bidDueOn", CrmRef AS "crmRef",
                   EstimatorId AS "estimatorId", ManagerId AS "managerId", RowRev AS "rowRev",
                     CreatedAt AS "createdAt", ChangedAt AS "changedAt",
                   to_char(PreconStartOn, 'YYYY-MM-DD') AS "preconStartOn",
                     to_char(PreconEndOn, 'YYYY-MM-DD') AS "preconEndOn",
                     to_char(BuildStartOn, 'YYYY-MM-DD') AS "buildStartOn",
                     to_char(BuildEndOn, 'YYYY-MM-DD') AS "buildEndOn",
                     to_char(CloseoutOn, 'YYYY-MM-DD') AS "closeoutOn",
                   SalaryEscalationPct AS "salaryEscalationPct"
            FROM Project WHERE ProjectId = @id
            """, new { id });
        var d = (IDictionary<string, object?>)p;
        d["versions"] = await c.QueryAsync<VersionRow>($"""
            SELECT {VersionCols}
            FROM ProjectVersion
            WHERE ProjectId = @id
            ORDER BY VersionNo
            """, new { id });
        d["access"] = access;
        return d;
    }

    public static Task<IEnumerable<dynamic>> Zones(Npgsql.NpgsqlConnection c, long versionId) => c.QueryAsync("""
        SELECT ZoneId AS "zoneId", ZoneCode AS "zoneCode", ZoneName AS "zoneName", SortOrder AS "sortOrder",
          FloorArea AS "floorArea",
               UnitCount AS "unitCount", UnitLabel AS "unitLabel", DefaultShare AS "defaultShare", Colour AS "colour",
               AreaUnit AS "areaUnit", IsRemainder AS "isRemainder", ExcludeFromTotal AS "excludeFromTotal",
               ProjectReservePct AS "projectReservePct", DesignReservePct AS "designReservePct",
                 EscalationReservePct AS "escalationReservePct"
        FROM Zone WHERE VersionId = @versionId ORDER BY SortOrder
        """, new { versionId });

    public static Task<IEnumerable<dynamic>> Markups(Npgsql.NpgsqlConnection c, long versionId) => c.QueryAsync("""
        SELECT t.MarkupCode AS "code", t.MarkupName AS "name", t.AppliesTo AS "appliesTo", t.SortOrder AS "sortOrder",
               coalesce(m.RatePct, CASE WHEN t.MarkupCode = 'salestax' THEN coalesce(s.SalesTaxRate, 0) ELSE t.DefaultRatePct END * 100) AS "ratePct",
               m.FixedAmount AS "fixedAmount", m.BudgetAmount AS "budgetAmount",
                 (CASE WHEN t.MarkupCode = 'salestax' THEN s.SalesTaxRate * 100 ELSE t.DefaultRatePct * 100 END) AS "defaultRatePct",
               coalesce(m.IsOff, false) AS "isOff"
        FROM MarkupType t
        JOIN ProjectVersion v ON v.VersionId = @versionId
        JOIN Project p ON p.ProjectId = v.ProjectId
        LEFT JOIN UsState s ON s.StateCode = p.StateCode
        LEFT JOIN VersionMarkup m ON m.VersionId = v.VersionId AND m.MarkupCode = t.MarkupCode
        WHERE t.MarkupCode NOT IN ('precon','genreq','genconds') ORDER BY t.SortOrder
        """, new { versionId });

    /// <summary>On/off switches for the two cost totals (Project overheads, Precon services) shown on the Rates
    /// page.</summary>
    public static Task<IEnumerable<dynamic>> CostSwitches(Npgsql.NpgsqlConnection c, long versionId) => c.QueryAsync("""
        SELECT t.MarkupCode AS "code", t.MarkupName AS "name", coalesce(m.IsOff, false) AS "isOff"
        FROM MarkupType t LEFT JOIN VersionMarkup m ON m.VersionId = @versionId AND m.MarkupCode = t.MarkupCode
        WHERE t.MarkupCode IN ('genreq','precon','genconds') ORDER BY t.SortOrder
        """, new { versionId });

    internal static Task<IEnumerable<dynamic>> Members(Npgsql.NpgsqlConnection c, long id) => c.QueryAsync("""
        SELECT m.UserId AS "userId", u.GivenName || ' ' || u.FamilyName AS "name", u.Initials AS "initials",
          u.Colour AS "colour", u.LoginEmail::text AS "email", m.Access::text AS "access", m.AddedAt AS "addedAt"
        FROM ProjectMember m
        JOIN AppUser u ON u.UserId = m.UserId
        WHERE m.ProjectId = @id
        ORDER BY m.Access DESC, u.GivenName
        """, new { id });

    /// <summary>Creates Project + Version 1 (primary) + default rates + the creator as owner.</summary>
    public static async Task<(long projectId, long versionId, string projectNo)> CreateProject(
        Work w,
        ProjectIn p,
        bool withMarkups = true)
    {
        var cid = w.User.CompanyId;
        if (cid == 0)
        {
            throw ApiException.Forbidden("Projects are created by a signed-in person of a company.");
        }
        var no = string.IsNullOrWhiteSpace(p.ProjectNo)
            ? await w.Scalar<string>("""
                UPDATE Company
                SET NextProjectNo = NextProjectNo + 1
                WHERE CompanyId = @cid
                RETURNING ProjectNoPrefix || (NextProjectNo - 1)
                """, new { cid })
            : p.ProjectNo.Trim();
        if (await w.Scalar<bool>("""
            SELECT EXISTS (SELECT 1 FROM Project WHERE ProjectNo = @no AND CompanyId = @cid)
            """, new { no, cid }))
        {
            throw new ApiException(409, $"Project number {no} is already used.", "duplicate");
        }
        // estimator / manager must be people of this company; anyone else is simply not set
        if (p.EstimatorId is long e0 && !await w.Scalar<bool>("""
            SELECT EXISTS (SELECT 1 FROM AppUser WHERE UserId = @e0 AND CompanyId = @cid)
            """, new { e0, cid }))
        {
            p.EstimatorId = null;
        }
        if (p.ManagerId is long m0 && !await w.Scalar<bool>("""
            SELECT EXISTS (SELECT 1 FROM AppUser WHERE UserId = @m0 AND CompanyId = @cid)
            """, new { m0, cid }))
        {
            p.ManagerId = null;
        }
        var state = string.IsNullOrWhiteSpace(p.StateCode) ? null : p.StateCode.Trim().ToUpperInvariant();
        if (state is not null && !await w.Scalar<bool>("""
            SELECT EXISTS (SELECT 1 FROM UsState WHERE StateCode = @state)
            """, new { state }))
        {
            throw ApiException.Bad($"'{state}' is not a US state code.");
        }
        var pid = await w.Scalar<long>(
            """
            INSERT INTO Project (CompanyId, ProjectNo, ProjectName, Stage, ClientName, ProjectType, ContractType,
              DivisionId, BranchId, Street, City, StateCode, CountyName, PostalCode,
                                 BidDueOn, CrmRef, EstimatorId, ManagerId, CreatedBy, ChangedBy)
            VALUES (@cid, @no, @ProjectName, coalesce(@Stage, 'lead')::ProjectStage, @ClientName, @ProjectType,
              @ContractType,
                    (SELECT DivisionId FROM Division WHERE DivisionId = @DivisionId AND CompanyId = @cid),
                      (SELECT BranchId FROM Branch WHERE BranchId = @BranchId AND CompanyId = @cid),
                    @Street, @City, @state, @CountyName, @PostalCode, @BidDueOn, @CrmRef,
                      coalesce(@EstimatorId, @u),
                      @ManagerId, @u, @u) RETURNING ProjectId
            """,
            new
            {
                cid,
                no,
                p.ProjectName,
                Stage = string.IsNullOrWhiteSpace(p.Stage) ? null : p.Stage.Trim().ToLowerInvariant(),
                p.ClientName,
                p.ProjectType,
                p.ContractType,
                p.DivisionId,
                p.BranchId,
                p.Street,
                p.City,
                state,
                p.CountyName,
                p.PostalCode,
                p.BidDueOn,
                p.CrmRef,
                p.EstimatorId,
                p.ManagerId,
                u = w.User.UserId,
            });
        var vid = await w.Scalar<long>("""
            INSERT INTO ProjectVersion (ProjectId, VersionNo, VersionLabel, IsPrimary, Status, EditionId,
              RequirementSetId, GrossArea, CreatedBy, ChangedBy)
            VALUES (@pid, 1, 'Version 1', true, 'active', (SELECT EditionId FROM CodeEdition WHERE IsCurrent LIMIT 1),
                    (SELECT RequirementSetId FROM RequirementSet WHERE IsTemplate AND CompanyId = @cid ORDER BY IsDefault DESC, RequirementSetId LIMIT 1),
                      @area, @u, @u) RETURNING VersionId
            """, new { pid, cid, area = p.GrossArea ?? 0, u = w.User.UserId });
        if (withMarkups)
        {
            await w.Exec("""
                INSERT INTO VersionMarkup (VersionId, MarkupCode, RatePct)
                SELECT @vid, t.MarkupCode,
                  CASE WHEN t.MarkupCode = 'salestax' THEN coalesce(s.SalesTaxRate, 0) ELSE t.DefaultRatePct END * 100
                FROM MarkupType t
                LEFT JOIN UsState s ON s.StateCode = @state
                WHERE t.MarkupCode NOT IN ('precon','genreq','genconds')
                """, new { vid, state });
        }
        await PreconSetup.DefaultTasks(w, vid);
        await w.Exec("""
            UPDATE ProjectVersion
            SET FeePct = coalesce((SELECT RatePct FROM VersionMarkup WHERE VersionId = @vid AND MarkupCode = 'fee'), 0)
            WHERE VersionId = @vid
            """, new { vid });
        await w.Exec("""
            INSERT INTO ProjectMember (ProjectId, UserId, Access)
            VALUES (@pid, @u, 'owner')
            ON CONFLICT DO NOTHING
            """, new { pid, u = w.User.UserId });
        if (p.EstimatorId is long est && est != w.User.UserId)
        {
            await w.Exec("""
                INSERT INTO ProjectMember (ProjectId, UserId, Access)
                VALUES (@pid, @est, 'editor')
                ON CONFLICT DO NOTHING
                """, new { pid, est });
        }
        if (p.ManagerId is long mgr && mgr != w.User.UserId)
        {
            await w.Exec("""
                INSERT INTO ProjectMember (ProjectId, UserId, Access)
                VALUES (@pid, @mgr, 'editor')
                ON CONFLICT DO NOTHING
                """, new { pid, mgr });
        }
        await w.Exec("""
            INSERT INTO RecentProject (UserId, ProjectId)
            VALUES (@u, @pid)
            ON CONFLICT DO NOTHING
            """, new { pid, u = w.User.UserId });
        return (pid, vid, no);
    }

    public static async Task ApplyDefaultCostKits(Work w, long versionId)
    {
        await w.Exec("""
            INSERT INTO CostLine (VersionId, Area, CategoryName, ItemName, SortKey, Qty, UomCode, Rate, CsiCode,
              IsBillable, ChangedBy)
            SELECT @versionId, k.Area, i.CategoryName, i.ItemName,
              row_number() OVER (PARTITION BY k.Area ORDER BY i.SortOrder, i.CostKitItemId),
                   coalesce(i.DefaultQty, 0), i.UomCode, coalesce(i.DefaultRate, 0), i.CsiCode, i.IsBillable, @u
            FROM CostKit k JOIN CostKitItem i ON i.CostKitId = k.CostKitId
            WHERE k.IsDefault
            AND k.CompanyId = (SELECT p.CompanyId FROM ProjectVersion v JOIN Project p ON p.ProjectId = v.ProjectId
                WHERE v.VersionId = @versionId)
            """, new { versionId, u = w.User.UserId });
    }
}
