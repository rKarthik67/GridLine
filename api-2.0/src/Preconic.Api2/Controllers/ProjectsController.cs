using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Dapper;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Live;
using Preconic.Models;
using Preconic.Services;

namespace Preconic.Controllers;

[Tags("Portfolio, versions and project profile")]
public sealed class ProjectsController(Db db) : ApiControllerBase
{
    // ------------------------------------------------------------------ portfolio
    [HttpGet("projects")]
    public async Task<IActionResult> GetProjects([FromQuery] string? search, [FromQuery] string? stage)
    {
        var me = HttpContext.Me();
        await using var c = await db.Open();
        return Ok(await c.QueryAsync(
            """
            SELECT s.ProjectId AS "projectId", s.ProjectNo AS "projectNo", s.ProjectName AS "projectName",
              s.Stage::text AS "stage",
                   s.ClientName AS "clientName", s.ProjectType AS "projectType", s.City AS "city",
                     s.StateCode AS "stateCode", s.BidDueOn AS "bidDueOn",
                   s.PrimaryVersionNo AS "primaryVersionNo", coalesce(s.GrossArea, 0) AS "grossArea",
                     s.Trades AS "trades", s.TradesCarried AS "tradesCarried",
                   s.TradesTotal AS "tradesTotal", s.ContractTotal AS "contractTotal",
                   (SELECT u.GivenName || ' ' || u.FamilyName FROM Project p JOIN AppUser u ON u.UserId = p.EstimatorId WHERE p.ProjectId = s.ProjectId) AS "estimator",
                   s.EstimatorId AS "estimatorId",
                     EXISTS (SELECT 1 FROM ProjectMember m WHERE m.ProjectId = s.ProjectId AND m.UserId = @uid) AS "isMember",
                   coalesce(r.IsFavourite, false) AS "isFavourite", r.OpenedAt AS "openedAt",
                   (SELECT count(DISTINCT w.UserId) FROM WhoIsHere w WHERE w.ProjectId = s.ProjectId) AS "peopleHere"
            FROM ProjectSummary s LEFT JOIN RecentProject r ON r.ProjectId = s.ProjectId AND r.UserId = @uid
            WHERE s.CompanyId = @cid
              AND (@admin OR @edit OR EXISTS (SELECT 1 FROM ProjectMember m
                  WHERE m.ProjectId = s.ProjectId AND m.UserId = @uid) OR @view)
              AND (@stage IS NULL OR s.Stage::text = @stage)
              AND (@q IS NULL OR s.ProjectName ILIKE '%' || @q || '%' OR s.ProjectNo ILIKE '%' || @q || '%' OR s.ClientName ILIKE '%' || @q || '%' OR s.City ILIKE '%' || @q || '%')
            ORDER BY coalesce(r.IsFavourite, false) DESC, r.OpenedAt DESC NULLS LAST, s.BidDueOn NULLS LAST,
              s.ProjectNo
            """,
            new
            {
                uid = me.UserId,
                cid = me.CompanyId,
                admin = me.IsAdmin,
                edit = me.Can("project.edit"),
                view = me.Can("project.view"),
                stage = string.IsNullOrEmpty(stage) || stage == "all" ? null : stage,
                q = string.IsNullOrWhiteSpace(search) ? null : search.Trim(),
            }));
    }

    [HttpPut("projects/{id:long}/favourite")]
    public async Task<IActionResult> SetFavourite(long id, [FromBody] FavIn body)
    {
        var me = HttpContext.Me();
        await using var c = await db.Open();
        await Access.Project(c, null, me, id, "viewer");
        await c.ExecuteAsync("""
            INSERT INTO RecentProject (UserId, ProjectId, IsFavourite) VALUES (@u, @p, @f)
            ON CONFLICT (UserId, ProjectId) DO UPDATE SET IsFavourite = EXCLUDED.IsFavourite
            """, new { u = me.UserId, p = id, f = body.IsFavourite });
        return NoContent();
    }

    // ------------------------------------------------------------------ one project (by number, as in the page
    // address)
    [HttpGet("projects/{no}")]
    public async Task<IActionResult> GetProject(string no)
    {
        var me = HttpContext.Me();
        await using var c = await db.Open();
        var id = await c.ExecuteScalarAsync<long?>("""
            SELECT ProjectId
            FROM Project
            WHERE (ProjectNo = @no OR ProjectId::text = @no) AND ArchivedAt IS NULL AND CompanyId = @cid
            """, new { no, cid = me.CompanyId })
                 ?? throw ApiException.NotFound($"Project {no}");
        var s = await Access.Project(c, null, me, id, "viewer");
        return Reply(await ProjectService.Detail(c, id, s.Access));
    }

    [HttpPost("projects")]
    public async Task<IActionResult> CreateProject([FromBody] ProjectIn body)
    {
        HttpContext.Me().Require("project.edit");
        if (string.IsNullOrWhiteSpace(body.ProjectName))
        {
            throw ApiException.Bad("Project name is required.");
        }
        await using var w = await Work.Begin(HttpContext);
        var (pid, vid, no) = await ProjectService.CreateProject(w, body);
        await ProjectService.ApplyDefaultCostKits(w, vid);
        await Recalc.Summary(w, vid, "project.create");
        await w.Log(pid, vid, "project.create", "project", pid, after: new { body.ProjectName });
        await w.Commit();
        return Created($"/api/projects/{no}", new { projectId = pid, projectNo = no, versionNo = 1 });
    }

    [HttpPatch("projects/{id:long}")]
    public async Task<IActionResult> UpdateProject(long id, [FromBody] ProjectIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        await Access.Project(w, id, "editor");
        var cur = await w.One<dynamic>("""
            SELECT RowRev, (SELECT GivenName || ' ' || FamilyName FROM AppUser WHERE UserId = p.ChangedBy) AS who
            FROM Project p
            WHERE ProjectId = @id
            """, new { id });
        if (body.RowRev is int rr && rr != (int)cur!.rowrev)
        {
            throw ApiException.Clash((string?)cur.who ?? "Someone");
        }
        if (body.ProjectName is not null && string.IsNullOrWhiteSpace(body.ProjectName))
        {
            throw ApiException.Bad("Project name can't be empty.");
        }
        await w.Exec(
            """
            UPDATE Project SET
              ProjectName = coalesce(@ProjectName, ProjectName), Stage = coalesce(@Stage::ProjectStage, Stage),
                ClientName = coalesce(@ClientName, ClientName),
              ProjectType = coalesce(@ProjectType, ProjectType),
                ContractType = coalesce(@ContractType, ContractType),
              DivisionId = coalesce(@DivisionId, DivisionId), BranchId = coalesce(@BranchId, BranchId),
                Street = coalesce(@Street, Street),
              City = coalesce(@City, City), StateCode = coalesce(@StateCode, StateCode),
                CountyName = coalesce(@CountyName, CountyName),
              PostalCode = coalesce(@PostalCode, PostalCode), BidDueOn = coalesce(@BidDueOn, BidDueOn),
                CrmRef = coalesce(@CrmRef, CrmRef),
              EstimatorId = coalesce(@EstimatorId, EstimatorId), ManagerId = coalesce(@ManagerId, ManagerId),
                ChangedBy = @uid
            WHERE ProjectId = @id
            """,
            new
            {
                body.ProjectName,
                body.Stage,
                body.ClientName,
                body.ProjectType,
                body.ContractType,
                body.DivisionId,
                body.BranchId,
                body.Street,
                body.City,
                StateCode = body.StateCode?.ToUpperInvariant(),
                body.CountyName,
                body.PostalCode,
                body.BidDueOn,
                body.CrmRef,
                body.EstimatorId,
                body.ManagerId,
                uid = w.User.UserId,
                id,
            });
        await w.Log(id, null, "project.update", "project", id, after: body);
        await w.Commit();
        await using var c = await HttpContext.RequestServices.GetRequiredService<Db>().Open();
        return Reply(await ProjectService.Detail(c, id, "editor"));
    }

    [HttpDelete("projects/{id:long}")]
    public async Task<IActionResult> DeleteProject(long id)
    {
        await using var w = await Work.Begin(HttpContext);
        await Access.Project(w, id, "owner");
        await w.Exec("""
            UPDATE Project
            SET ArchivedAt = now(), ChangedBy = @u
            WHERE ProjectId = @id
            """, new { id, u = w.User.UserId });
        await w.Log(id, null, "project.archive", "project", id);
        await w.Commit();
        return NoContent();
    }

    [HttpPost("projects/{id:long}/copy")]
    public async Task<IActionResult> CopyProject(long id, [FromBody] CopyProjectIn body)
    {
        HttpContext.Me().Require("project.edit");
        await using var w = await Work.Begin(HttpContext);
        var src = await Access.Version(w, body.VersionId, "viewer");
        if (src.ProjectId != id)
        {
            throw ApiException.Bad("That version belongs to another project.");
        }
        var p = await w.One<ProjectIn>("""
            SELECT ProjectName, ClientName, ProjectType, ContractType, DivisionId, BranchId, Street, City, StateCode,
              CountyName, PostalCode, BidDueOn
            FROM Project
            WHERE ProjectId = @id
            """, new { id });
        p!.ProjectName = string.IsNullOrWhiteSpace(body.ProjectName) ? p.ProjectName + " (copy)" : body.ProjectName;
        p.Stage = "lead";
        var (pid, vid, no) = await ProjectService.CreateProject(w, p, withMarkups: false);
        await Versions.CopyContent(w, body.VersionId, vid);
        await Recalc.Version(w, vid, "project.copy");
        await w.Log(
            pid, vid, "project.copy", "project", pid, after: new { fromProject = id, fromVersion = body.VersionId });
        await w.Commit();
        return Created($"/api/projects/{no}", new { projectId = pid, projectNo = no, versionNo = 1 });
    }

    // ------------------------------------------------------------------ versions
    [HttpGet("projects/{id:long}/versions")]
    public async Task<IActionResult> GetVersions(long id)
    {
        await using var c = await db.Open();
        await Access.Project(c, null, HttpContext.Me(), id, "viewer");
        return Ok(await c.QueryAsync<VersionRow>($"""
            SELECT {ProjectService.VersionCols}
            FROM ProjectVersion
            WHERE ProjectId = @id
            ORDER BY VersionNo
            """, new { id }));
    }

    [HttpPost("projects/{id:long}/versions")]
    public async Task<IActionResult> AddVersion(long id, [FromBody] NewVersionIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        await Access.Project(w, id, "editor");
        var from = body.FromVersionId ?? await w.Scalar<long>("""
            SELECT VersionId
            FROM ProjectVersion
            WHERE ProjectId = @id AND IsPrimary
            """, new { id });
        var src = await Access.Version(w, from, "viewer");
        if (src.ProjectId != id)
        {
            throw ApiException.Bad("That version belongs to another project.");
        }
        var no = await w.Scalar<int>("""
            SELECT coalesce(max(VersionNo), 0) + 1
            FROM ProjectVersion
            WHERE ProjectId = @id
            """, new { id });
        var vid = await w.Scalar<long>("""
            INSERT INTO ProjectVersion (ProjectId, VersionNo, VersionLabel, IsPrimary, Status, CopiedFromVersionId,
              EditionId, RequirementSetId, GrossArea, BuildMonths, FeePct, BaselineName, CreatedBy, ChangedBy)
            SELECT ProjectId, @no, coalesce(@label, 'Version ' || @no), false, 'draft', VersionId, EditionId,
              RequirementSetId, GrossArea, BuildMonths, FeePct, BaselineName, @u, @u
            FROM ProjectVersion WHERE VersionId = @from RETURNING VersionId
            """, new { no, label = body.VersionLabel, from, u = w.User.UserId });
        await Versions.CopyContent(w, from, vid);
        await Recalc.Summary(w, vid, "version.create");
        await w.Log(id, vid, "version.create", "version", vid, after: new { versionNo = no, from });
        await w.Commit();
        return Created("", new { versionId = vid, versionNo = no });
    }

    [HttpPatch("versions/{id:long}")]
    public async Task<IActionResult> UpdateVersion(long id, [FromBody] VersionPatch body)
    {
        await using var w = await Work.Begin(HttpContext);
        // unlocking is allowed on a locked version, everything else isn't
        var unlocking = body.Status is not null and not "locked";
        var s = unlocking ? await Access.Version(w, id, "viewer") : await Access.Version(w, id, "editor");
        if (unlocking || body.Status == "locked")
        {
            w.User.Require("version.lock");
            if (s.Access == "viewer")
            {
                throw ApiException.Forbidden();
            }
        }
        if (body.Status is not null and not ("draft" or "active" or "submitted" or "locked"))
        {
            throw ApiException.Bad("Unknown version status.");
        }
        await w.Exec(
            """
            UPDATE ProjectVersion
            SET VersionLabel = coalesce(@VersionLabel, VersionLabel), Status = coalesce(@Status, Status),
              GrossArea = coalesce(@GrossArea, GrossArea),
                ZonesSetArea = CASE WHEN @GrossArea::int IS NOT NULL THEN false ELSE ZonesSetArea END,
                BuildMonths = coalesce(@BuildMonths, BuildMonths), FeePct = coalesce(@FeePct, FeePct),
              BaselineName = CASE WHEN @SetBaseline THEN @BaselineName ELSE BaselineName END, ChangedBy = @u
            WHERE VersionId = @id
            """,
            new
            {
                body.VersionLabel,
                body.Status,
                body.GrossArea,
                body.BuildMonths,
                body.FeePct,
                SetBaseline = body.BaselineName is not null,
                BaselineName = body.BaselineName == "" ? null : body.BaselineName,
                u = w.User.UserId,
                id,
            });
        if (body.BaselineName is not null)
        {
            await Budgets.ApplyBaseline(w, id);
        }
        if (body.GrossArea is not null || body.BaselineName is not null)
        {
            await Recalc.Version(w, id, "version.update");
        }
        await w.Log(
            s.ProjectId,
            id,
            body.Status is not null ? $"version.{body.Status}" : "version.update",
            "version",
            id,
            after: body);
        await w.Commit();
        return Ok(await w.C.QueryFirstAsync<VersionRow>($"""
            SELECT {ProjectService.VersionCols}
            FROM ProjectVersion
            WHERE VersionId = @id
            """, new { id }));
    }

    [HttpPost("versions/{id:long}/primary")]
    public async Task<IActionResult> MakePrimary(long id)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, id, "viewer");
        if (s.Access == "viewer")
        {
            throw ApiException.Forbidden();
        }
        await w.Exec("""
            UPDATE ProjectVersion
            SET IsPrimary = false
            WHERE ProjectId = @p AND IsPrimary
            """, new { p = s.ProjectId });
        await w.Exec("UPDATE ProjectVersion SET IsPrimary = true WHERE VersionId = @id", new { id });
        await w.Log(s.ProjectId, id, "version.primary", "version", id);
        await w.Commit();
        return NoContent();
    }

    [HttpGet("versions/compare")]
    public async Task<IActionResult> CompareVersions([FromQuery, BindRequired] long a, [FromQuery, BindRequired] long b)
    {
        await using var c = await db.Open();
        var sa = await Access.Version(c, HttpContext.Me(), a);
        var sb = await Access.Version(c, HttpContext.Me(), b);
        if (sa.ProjectId != sb.ProjectId)
        {
            throw ApiException.Bad("Both versions must be from the same project.");
        }
        var trades = await c.QueryAsync("""
            WITH x AS (SELECT CsiCode, TradeName, coalesce(CarriedValue, LowestValue) AS v FROM Trade WHERE VersionId = @a AND ArchivedAt IS NULL),
                 y AS (SELECT CsiCode, TradeName,
                   coalesce(CarriedValue, LowestValue) AS v FROM Trade WHERE VersionId = @b AND ArchivedAt IS NULL)
            SELECT coalesce(x.CsiCode, y.CsiCode) AS "csiCode", coalesce(y.TradeName, x.TradeName) AS "tradeName",
              x.v AS "a", y.v AS "b",
                   coalesce(y.v, 0) - coalesce(x.v, 0) AS "delta",
                   CASE WHEN x.CsiCode IS NULL THEN 'added' WHEN y.CsiCode IS NULL THEN 'removed' WHEN x.v IS DISTINCT
                   FROM y.v THEN 'changed' ELSE 'same' END AS "change"
            FROM x FULL JOIN y ON y.CsiCode = x.CsiCode ORDER BY 1
            """, new { a, b });
        var summary = await c.QueryAsync("""
            SELECT coalesce(x.LineName, y.LineName) AS "name", x.Amount AS "a", y.Amount AS "b",
              coalesce(y.Amount, 0) - coalesce(x.Amount, 0) AS "delta"
            FROM (SELECT * FROM RollupLine WHERE VersionId = @a) x
            FULL JOIN (SELECT * FROM RollupLine WHERE VersionId = @b) y ON y.LineName = x.LineName
            ORDER BY coalesce(x.SortOrder, y.SortOrder)
            """, new { a, b });
        return Ok(new { trades, summary });
    }

    // ------------------------------------------------------------------ zones
    [HttpGet("versions/{id:long}/zones")]
    public async Task<IActionResult> GetZones(long id)
    {
        await using var c = await db.Open();
        await Access.Version(c, HttpContext.Me(), id);
        return Ok(await ProjectService.Zones(c, id));
    }

    [HttpPut("versions/{id:long}/zones")]
    public async Task<IActionResult> SetZones(long id, [FromBody] ZonesPut put)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, id);
        var body = put.Zones ?? [];
        var codes = body.Select(z => (z.ZoneCode ?? "").Trim().ToUpperInvariant()).ToList();
        if (codes.Any(string.IsNullOrEmpty) || body.Any(z => string.IsNullOrWhiteSpace(z.ZoneName)))
        {
            throw ApiException.Bad("Every zone needs a code and a name.");
        }
        if (codes.Distinct().Count() != codes.Count)
        {
            throw ApiException.Bad("Zone codes must be unique.");
        }
        if (body.Count(z => z.IsRemainder == true) > 1)
        {
            throw ApiException.Bad("Only one zone can be the remainder of the base bid.");
        }
        if (body.Any(z => z.AreaUnit is not null && !ProjectService.AreaUnits.Contains(z.AreaUnit)))
        {
            throw ApiException.Bad("Unit of area must be SF, RSF, GSF or USF.");
        }
        if (body.Any(z => z.UnitLabel is not null && !ProjectService.UnitLabels.Contains(z.UnitLabel)))
        {
            throw ApiException.Bad("Unit of quantity must be N/A, Units, MW, Keys or Spaces.");
        }
        if (body.Any(z => z.FloorArea < 0 || z.UnitCount < 0))
        {
            throw ApiException.Bad("Zone area and quantity can't be negative.");
        }
        if (body.Any(z => z.ProjectReservePct is < 0 or > 100
            || z.DesignReservePct is < 0 or > 100
            || z.EscalationReservePct is < 0 or > 100))
        {
            throw ApiException.Bad("Reserve % must be between 0 and 100.");
        }
        if (put.PrimaryAreaUnit is not null && !ProjectService.AreaUnits.Contains(put.PrimaryAreaUnit))
        {
            throw ApiException.Bad("Primary unit of area must be SF, RSF, GSF or USF.");
        }
        if (put.PrimaryUnitLabel is not null && !ProjectService.UnitLabels.Contains(put.PrimaryUnitLabel))
        {
            throw ApiException.Bad("Primary unit of quantity must be N/A, Units, MW, Keys or Spaces.");
        }
        var keep = body.Where(z => z.ZoneId is > 0).Select(z => z.ZoneId!.Value).ToArray();
        await w.Exec("DELETE FROM Zone WHERE VersionId = @id AND NOT (ZoneId = ANY(@keep))", new { id, keep });
        // park codes and the remainder flag first so swapping two doesn't trip the unique indexes
        await w.Exec("UPDATE Zone SET ZoneCode = '~' || ZoneId, IsRemainder = false WHERE VersionId = @id", new { id });
        short order = 1;
        foreach (var z in body)
        {
            var args = new
            {
                id,
                zid = z.ZoneId ?? 0,
                code = z.ZoneCode!.Trim().ToUpperInvariant(),
                name = z.ZoneName!.Trim(),
                order = order++,
                area = z.FloorArea ?? 0,
                z.UnitCount,
                unitLabel = z.UnitLabel ?? "N/A",
                share = z.DefaultShare,
                z.Colour,
                areaUnit = z.AreaUnit ?? "SF",
                rem = z.IsRemainder ?? false,
                excl = z.ExcludeFromTotal ?? false,
                pr = z.ProjectReservePct ?? 0,
                dr = z.DesignReservePct ?? 0,
                er = z.EscalationReservePct ?? 0,
            };
            if (z.ZoneId is > 0)
            {
                await w.Exec("""
                    UPDATE Zone
                    SET ZoneCode = @code, ZoneName = @name, SortOrder = @order, FloorArea = @area,
                      UnitCount = @UnitCount, UnitLabel = @unitLabel,
                      DefaultShare = @share, Colour = @Colour, AreaUnit = @areaUnit, IsRemainder = @rem,
                        ExcludeFromTotal = @excl,
                      ProjectReservePct = @pr, DesignReservePct = @dr, EscalationReservePct = @er
                    WHERE ZoneId = @zid AND VersionId = @id
                    """, args);
            }
            else
            {
                var newId = await w.Scalar<long>("""
                    INSERT INTO Zone (VersionId, ZoneCode, ZoneName, SortOrder, FloorArea, UnitCount, UnitLabel,
                      DefaultShare, Colour, AreaUnit, IsRemainder, ExcludeFromTotal,
                                      ProjectReservePct, DesignReservePct, EscalationReservePct)
                    VALUES (@id, @code, @name, @order, @area, @UnitCount, @unitLabel, @share, @Colour, @areaUnit, @rem,
                      @excl, @pr, @dr, @er)
                    RETURNING ZoneId
                    """, args);
                await ScopeSetup.AddZoneLineToTrades(w, id, newId);
            }
        }
        // zone lines in every trade follow the zone's name and order
        await w.Exec("""
            UPDATE ScopeLine l
            SET LineText = z.ZoneName, SortKey = z.SortOrder
            FROM Zone z
            WHERE l.ZoneId = z.ZoneId AND z.VersionId = @id
              AND (l.LineText <> z.ZoneName OR l.SortKey <> z.SortOrder)
            """, new { id });
        await w.Exec(
            """
            UPDATE ProjectVersion
            SET ZonesSetArea = coalesce(@set, ZonesSetArea), PrimaryAreaUnit = coalesce(@pau, PrimaryAreaUnit),
              PrimaryUnitLabel = coalesce(@pul, PrimaryUnitLabel),
                GrossArea = CASE WHEN NOT coalesce(@set, ZonesSetArea)
                AND @ga::int IS NOT NULL THEN @ga ELSE GrossArea END, ChangedBy = @u
            WHERE VersionId = @id
            """,
            new
            {
                id,
                set = put.ZonesSetArea,
                pau = put.PrimaryAreaUnit,
                pul = put.PrimaryUnitLabel,
                ga = put.GrossArea,
                u = w.User.UserId,
            });
        await ProjectService.SyncZoneTotals(w, id);
        await Recalc.Version(w, id, "zones.update");
        await w.Log(s.ProjectId, id, "zones.update", "version", id, after: put);
        await w.Commit();
        return Ok(await ProjectService.Zones(w.C, id));
    }

    // ------------------------------------------------------------------ markup rates
    [HttpGet("versions/{id:long}/markups")]
    public async Task<IActionResult> GetMarkups(long id)
    {
        await using var c = await db.Open();
        await Access.Version(c, HttpContext.Me(), id);
        return Ok(new
        {
            markups = await ProjectService.Markups(c, id),
            costs = await ProjectService.CostSwitches(c, id),
        });
    }

    [HttpPut("versions/{id:long}/markups")]
    public async Task<IActionResult> SetMarkups(long id, [FromBody] List<MarkupPut> body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, id);
        foreach (var m in body)
        {
            if (!await w.Scalar<bool>("""
                SELECT EXISTS (SELECT 1 FROM MarkupType WHERE MarkupCode = @c)
                """, new { c = m.Code }))
            {
                throw ApiException.Bad($"Unknown rate '{m.Code}'.");
            }
            if (m.RatePct is < 0 or > 100)
            {
                throw ApiException.Bad($"Rate for {m.Code} must be between 0 and 100%.");
            }
            await w.Exec(
                """
                INSERT INTO VersionMarkup (VersionId, MarkupCode, RatePct, FixedAmount, BudgetAmount, IsOff)
                VALUES (@id, @Code,
                  coalesce(@RatePct, (SELECT CASE WHEN t.MarkupCode = 'salestax' THEN coalesce((SELECT s.SalesTaxRate FROM ProjectVersion v JOIN Project p ON p.ProjectId = v.ProjectId JOIN UsState s ON s.StateCode = p.StateCode WHERE v.VersionId = @id), 0) ELSE t.DefaultRatePct END * 100 FROM MarkupType t WHERE t.MarkupCode = @Code), 0),
                  @FixedAmount, @BudgetAmount, coalesce(@IsOff, false))
                ON CONFLICT (VersionId, MarkupCode) DO UPDATE SET RatePct = coalesce(@RatePct, VersionMarkup.RatePct),
                  IsOff = coalesce(@IsOff, VersionMarkup.IsOff),
                  FixedAmount = CASE WHEN @ClearFixed THEN NULL ELSE coalesce(@FixedAmount, VersionMarkup.FixedAmount) END,
                  BudgetAmount = coalesce(@BudgetAmount, VersionMarkup.BudgetAmount)
                """,
                new
                {
                    id,
                    m.Code,
                    m.RatePct,
                    m.FixedAmount,
                    m.BudgetAmount,
                    ClearFixed = m.ClearFixed ?? false,
                    m.IsOff,
                });
            if (m.Code == "fee" && m.RatePct is decimal fee)
            {
                await w.Exec("UPDATE ProjectVersion SET FeePct = @fee WHERE VersionId = @id", new { fee, id });
            }
        }
        var r = await Recalc.Summary(w, id, "markups.update");
        await w.Log(s.ProjectId, id, "markups.update", "version", id, after: body);
        await w.Commit();
        return Ok(new
        {
            markups = await ProjectService.Markups(w.C, id),
            costs = await ProjectService.CostSwitches(w.C, id),
            hash = r.Hash,
        });
    }

    // ------------------------------------------------------------------ members
    [HttpGet("projects/{id:long}/members")]
    public async Task<IActionResult> GetMembers(long id)
    {
        await using var c = await db.Open();
        await Access.Project(c, null, HttpContext.Me(), id, "viewer");
        return Ok(await ProjectService.Members(c, id));
    }

    [HttpPut("projects/{id:long}/members")]
    public async Task<IActionResult> SetMembers(long id, [FromBody] List<ProjectMemberIn> body)
    {
        await using var w = await Work.Begin(HttpContext);
        await Access.Project(w, id, "owner");
        if (!body.Any(m => m.Access == "owner"))
        {
            throw ApiException.Bad("A project needs at least one owner.");
        }
        if (body.Any(m => m.Access is not ("viewer" or "editor" or "owner")))
        {
            throw ApiException.Bad("Access must be viewer, editor or owner.");
        }
        var ids = body.Select(m => m.UserId).Distinct().ToArray();
        if (await w.Scalar<int>("""
            SELECT count(*)
            FROM AppUser
            WHERE UserId = ANY(@ids) AND CompanyId = @cid
            """, new { ids, cid = w.User.CompanyId }) != ids.Length)
        {
            throw ApiException.Bad("Only people in your company can be members of a project.");
        }
        await w.Exec("DELETE FROM ProjectMember WHERE ProjectId = @id AND NOT (UserId = ANY(@ids))", new { id, ids });
        foreach (ProjectMemberIn m in body)
        {
            await w.Exec("""
                INSERT INTO ProjectMember (ProjectId, UserId, Access)
                VALUES (@id, @UserId, @Access::AccessLevel)
                ON CONFLICT (ProjectId, UserId) DO UPDATE SET Access = EXCLUDED.Access
                """,
                new { id, m.UserId, m.Access });
        }
        await w.Log(id, null, "members.update", "project", id, after: body);
        await w.Commit();
        return Ok(await ProjectService.Members(w.C, id));
    }

    // ------------------------------------------------------------------ activity feed
    [HttpGet("projects/{id:long}/activity")]
    public async Task<IActionResult> GetActivity(long id, [FromQuery] long? before)
    {
        await using var c = await db.Open();
        await Access.Project(c, null, HttpContext.Me(), id, "viewer");
        return Ok(await c.QueryAsync("""
            SELECT e.EventId AS "eventId", e.HappenedAt AS "happenedAt", e.Verb AS "verb",
              e.SubjectType AS "subjectType", e.SubjectKey AS "subjectKey",
                   e.VersionId AS "versionId", u.GivenName || ' ' || u.FamilyName AS "personName",
                     u.Initials AS "initials", u.Colour AS "colour"
            FROM ActivityEvent e LEFT JOIN AppUser u ON u.UserId = e.UserId
            WHERE e.ProjectId = @id AND (@before IS NULL OR e.EventId < @before) ORDER BY e.EventId DESC LIMIT 60
            """, new { id, before }));
    }

    [HttpGet("projects/{id:long}/presence")]
    public async Task<IActionResult> GetPresence(long id)
    {
        await using var c = await db.Open();
        await Access.Project(c, null, HttpContext.Me(), id, "viewer");
        return Ok(await ProjectHub.Rows(c, id));
    }
}
