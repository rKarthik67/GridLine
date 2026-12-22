using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Dapper;
using Npgsql;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Models;
using Preconic.Services;

namespace Preconic.Controllers;

/// <summary>
/// Crew plan (was: Project team) — Team members and Resource loader — the project's schedule dates, and the expense
/// pages: Precon services expenses and Project overheads (was: Preconstruction / General requirements).
/// </summary>
[Tags("Crew plan, precon services, project overheads")]
public sealed class TeamController(Db db) : ApiControllerBase
{
    [HttpGet("projects/{id:long}/crew")]
    public async Task<IActionResult> GetCrew(long id)
    {
        await using var c = await db.Open();
        await Access.Project(c, null, HttpContext.Me(), id, "viewer");
        return Reply(await TeamService.LoadTeam(c, null, id, HttpContext.Me().UserId));
    }

    // Weeks from a start date and counts (the crew plan's Schedule button): sets the project dates, then rebuilds the
    // weeks
    [HttpPut("projects/{id:long}/schedule")]
    public async Task<IActionResult> SetSchedule(long id, [FromBody] ScheduleIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        await Access.Project(w, id);
        if (body.PreconWeeks < 0
            || body.BuildWeeks < 1
            || body.CloseoutWeeks < 0
            || body.PreconWeeks + body.BuildWeeks + body.CloseoutWeeks > 520)
        {
            throw ApiException.Bad("The schedule needs at least 1 construction week and at most 520 weeks.");
        }
        var start = TeamService.Monday(body.StartsOn);
        var bs = start.AddDays(7 * body.PreconWeeks);
        var be = bs.AddDays(7 * body.BuildWeeks - 1);
        await w.Exec(
            """
            UPDATE Project
            SET PreconStartOn = CASE WHEN @pw > 0 THEN @start END, PreconEndOn = CASE WHEN @pw > 0 THEN @pe END,
              BuildStartOn = @bs, BuildEndOn = @be, CloseoutOn = @co, ChangedBy = @u WHERE ProjectId = @id
            """,
            new
            {
                id,
                pw = body.PreconWeeks,
                start,
                pe = bs.AddDays(-1),
                bs,
                be,
                co = be.AddDays(7 * body.CloseoutWeeks),
                u = w.User.UserId,
            });
        await TeamService.RebuildWeeks(w, id, true);
        return Reply(await TeamService.Done(w, id, "team.schedule", id, body));
    }

    // Project profile dates (was: Preconstruction start/end, Est construction start, Substantial completion, Closeout
    // date)
    [HttpPut("projects/{id:long}/dates")]
    public async Task<IActionResult> SetDates(long id, [FromBody] DatesIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        await Access.Project(w, id);
        if (body.PreconStartOn is DateOnly ps && body.PreconEndOn is DateOnly pe && pe < ps)
        {
            throw ApiException.Bad("Preconstruction end must be after its start date.");
        }
        if ((body.PreconStartOn is null) != (body.PreconEndOn is null))
        {
            throw ApiException.Bad("Give both preconstruction dates, or neither.");
        }
        if (body.BuildStartOn is DateOnly bs && body.BuildEndOn is DateOnly be && be < bs)
        {
            throw ApiException.Bad("Substantial completion must be after the construction start date.");
        }
        if ((body.BuildStartOn is null) != (body.BuildEndOn is null))
        {
            throw ApiException.Bad("Give both the construction start and substantial completion dates.");
        }
        if (body.CloseoutOn is not null && body.BuildEndOn is null)
        {
            throw ApiException.Bad("Set substantial completion before the closeout date.");
        }
        if (body.BuildEndOn is DateOnly be2 && body.CloseoutOn is DateOnly co && co < be2)
        {
            throw ApiException.Bad("The closeout date must be after substantial completion.");
        }
        var s1 = body.PreconStartOn ?? body.BuildStartOn;
        var s2 = body.CloseoutOn ?? body.BuildEndOn;
        if (s1 is DateOnly a && s2 is DateOnly b && b.DayNumber - a.DayNumber > 3650)
        {
            throw ApiException.Bad("The schedule can be at most 10 years.");
        }
        if (body.SalaryEscalationPct is < 0 or > 25)
        {
            throw ApiException.Bad("Salary escalation must be between 0 and 25% a year.");
        }
        await w.Exec(
            """
            UPDATE Project
            SET PreconStartOn = @PreconStartOn, PreconEndOn = @PreconEndOn, BuildStartOn = @BuildStartOn,
              BuildEndOn = @BuildEndOn, CloseoutOn = @CloseoutOn,
              SalaryEscalationPct = coalesce(@SalaryEscalationPct, SalaryEscalationPct), ChangedBy = @u
            WHERE ProjectId = @id
            """,
            new
            {
                id,
                body.PreconStartOn,
                body.PreconEndOn,
                body.BuildStartOn,
                body.BuildEndOn,
                body.CloseoutOn,
                body.SalaryEscalationPct,
                u = w.User.UserId,
            });
        var changes = await TeamService.RebuildWeeks(w, id, body.Preview != true);
        if (body.Preview == true)
        {
            return Ok(new { changes });
        }   // never committed: nothing is saved
        await TeamService.RecalcProject(w, id, "project.dates");
        await w.Log(id, null, "project.dates", "project", id, after: body);
        await w.Commit();
        return Ok(new { changes });
    }

    [HttpPatch("projects/{id:long}/crew-settings")]
    public async Task<IActionResult> UpdateCrewSettings(long id, [FromBody] CrewSettingsIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        await Access.Project(w, id);
        if (body.SalaryEscalationPct is < 0 or > 25)
        {
            throw ApiException.Bad("Salary escalation must be between 0 and 25% a year.");
        }
        await w.Exec("""
            UPDATE Project
            SET SalaryEscalationPct = coalesce(@e, SalaryEscalationPct)
            WHERE ProjectId = @id
            """, new { id, e = body.SalaryEscalationPct });
        return Reply(await TeamService.Done(w, id, "team.settings", id, body));
    }

    // Add team member (was: Add Team Member to project): team, role, person or TBA, posting rate, % quoted, default
    // hours
    [HttpPost("projects/{id:long}/crew")]
    public async Task<IActionResult> AddCrewMember(long id, [FromBody] TeamMemberIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        await Access.Project(w, id);
        var group = body.TeamGroup ?? "operations";
        if (!TeamService.Groups.Contains(group))
        {
            throw ApiException.Bad("Team must be operations, siteops or corporate.");
        }
        if (body.QuotedPct is < 0 or > 1000)
        {
            throw ApiException.Bad("% quoted must be between 0 and 1000.");
        }
        if (body.HourlyCost is < 0)
        {
            throw ApiException.Bad("The posting rate can't be negative.");
        }
        var role = body.RoleLabel?.Trim();
        decimal? cost = body.HourlyCost;
        long? roleId = body.StaffRoleId;
        if (body.StaffId is long sid)
        {
            var st = await w.One<(string name, long? roleId, decimal? cost, string? roleName)>("""
                SELECT s.FullName, s.StaffRoleId, s.HourlyCost, r.RoleName
                FROM Staff s
                LEFT JOIN StaffRole r ON r.StaffRoleId = s.StaffRoleId
                WHERE s.StaffId = @sid AND s.CompanyId = @cid
                """, new { sid, cid = w.User.CompanyId });
            if (st.name is null)
            {
                throw ApiException.Bad("Unknown staff member.");
            }
            role ??= st.roleName;
            cost ??= st.cost;
            roleId ??= st.roleId;
        }
        if (roleId is long rid)
        {
            var r = await w.One<(string name, decimal? rate)>("""
                SELECT RoleName, DefaultRate
                FROM StaffRole
                WHERE StaffRoleId = @rid AND CompanyId = @cid
                """, new { rid, cid = w.User.CompanyId });
            if (r.name is null)
            {
                throw ApiException.Bad("Unknown employee role.");
            }
            role ??= r.name;
            cost ??= r.rate;
        }
        if (string.IsNullOrWhiteSpace(role))
        {
            throw ApiException.Bad("Pick a role for the team member.");
        }
        var key = (await w.Scalar<decimal?>("""
            SELECT max(SortKey)
            FROM TeamMember
            WHERE ProjectId = @id
            """, new { id }) ?? 0) + 1;
        var mid = await w.Scalar<long>(
            """
            INSERT INTO TeamMember (ProjectId, StaffId, StaffRoleId, RoleLabel, TeamGroup, SortKey, HourlyCost,
              BillRate, QuotedPct, RelocationCost, Note)
            VALUES (@id, @StaffId, @roleId, @role, @group, @key, @cost, @cost, coalesce(@QuotedPct, 100),
              coalesce(@RelocationCost, 0), @Note)
            RETURNING TeamMemberId
            """,
            new { id, body.StaffId, roleId, role, group, key, cost, body.QuotedPct, body.RelocationCost, body.Note });
        if (body.BuildHours is > 0)
        {
            await TeamService.SetPhaseHours(w, mid, id, "build", body.BuildHours.Value, null);
        }
        if (body.CloseoutHours is > 0)
        {
            await TeamService.SetPhaseHours(w, mid, id, "closeout", body.CloseoutHours.Value, null);
        }
        return Reply(await TeamService.Done(w, id, "team.create", mid, new { role, body.StaffId, group }));
    }

    // Edit a member: change employee, rate, % quoted, relocation, note, team, move (drag)
    [HttpPatch("crew/{id:long}")]
    public async Task<IActionResult> UpdateCrewMember(long id, [FromBody] TeamMemberIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.TeamMember(w, id);
        await TradeService.CheckRev(w, "TeamMember", "TeamMemberId", id, body.RowRev);
        if (body.TeamGroup is not null && !TeamService.Groups.Contains(body.TeamGroup))
        {
            throw ApiException.Bad("Team must be operations, siteops or corporate.");
        }
        if (body.QuotedPct is < 0 or > 1000)
        {
            throw ApiException.Bad("% quoted must be between 0 and 1000.");
        }
        if (body.HourlyCost is < 0 || body.RelocationCost is < 0)
        {
            throw ApiException.Bad("Rates and costs can't be negative.");
        }
        if (body.RoleLabel is not null && string.IsNullOrWhiteSpace(body.RoleLabel))
        {
            throw ApiException.Bad("The role can't be empty.");
        }
        decimal? key = null;
        if (body.MoveAfterId is long after)
        {
            var a = after == 0 ? (decimal?)null : await w.Scalar<decimal?>("""
                SELECT SortKey
                FROM TeamMember
                WHERE TeamMemberId = @after
                """, new { after });
            var b = await w.Scalar<decimal?>("""
                SELECT min(SortKey)
                FROM TeamMember
                WHERE ProjectId = @p AND SortKey > coalesce(@a, -1e9) AND TeamMemberId <> @id
                """, new { p = s.ProjectId, a, id });
            key = a is null ? (b ?? 1) - 1 : b is null ? a + 1 : Math.Round((a.Value + b.Value) / 2, 4);
        }
        decimal? cost = body.HourlyCost;
        long? roleId = body.StaffRoleId;
        string? role = body.RoleLabel;
        if (body.StaffId is long sid && body.HourlyCost is null)
        {   // Change employee: take the person's posting rate and role (was: cmdSelectEmployee)
            var st = await w.One<(decimal? cost, long? roleId, string? roleName)>("""
                SELECT s.HourlyCost, s.StaffRoleId, r.RoleName
                FROM Staff s
                LEFT JOIN StaffRole r ON r.StaffRoleId = s.StaffRoleId
                WHERE s.StaffId = @sid AND s.CompanyId = @cid
                """, new { sid, cid = w.User.CompanyId });
            if (st.cost is null && st.roleId is null && st.roleName is null)
            {
                throw ApiException.Bad("Unknown staff member.");
            }
            cost = st.cost;
            roleId ??= st.roleId;
            role ??= st.roleName;
        }
        await w.Exec(
            """
            UPDATE TeamMember
            SET StaffId = CASE WHEN @ClearStaff THEN NULL ELSE coalesce(@StaffId, StaffId) END,
              StaffRoleId = coalesce(@roleId, StaffRoleId),
              RoleLabel = coalesce(trim(@role), RoleLabel), TeamGroup = coalesce(@TeamGroup, TeamGroup),
                HourlyCost = coalesce(@cost, HourlyCost),
              QuotedPct = coalesce(@QuotedPct, QuotedPct),
                RelocationCost = coalesce(@RelocationCost, RelocationCost),
              Note = CASE WHEN @Note IS NULL THEN Note ELSE nullif(@Note, '') END,
                SortKey = coalesce(@key, SortKey),
                ChangedAt = now(), RowRev = RowRev + 1
            WHERE TeamMemberId = @id
            """,
            new
            {
                ClearStaff = body.ClearStaff ?? false,
                body.StaffId,
                roleId,
                role,
                body.TeamGroup,
                cost,
                body.QuotedPct,
                body.RelocationCost,
                body.Note,
                key,
                id,
            });
        return Reply(await TeamService.Done(w, s.ProjectId, "team.update", id, body));
    }

    [HttpDelete("crew/{id:long}")]
    public async Task<IActionResult> DeleteCrewMember(long id)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.TeamMember(w, id);
        await w.Exec("DELETE FROM TeamMember WHERE TeamMemberId = @id", new { id });
        return Reply(await TeamService.Done(w, s.ProjectId, "team.delete", id));
    }

    // Update posting rates (was: Update Posting Rates): every member back to the person's (or role's) current rate
    [HttpPost("projects/{id:long}/crew/reset-rates")]
    public async Task<IActionResult> ResetCrewRates(long id)
    {
        await using var w = await Work.Begin(HttpContext);
        await Access.Project(w, id);
        var n = await w.Exec("""
            UPDATE TeamMember m
            SET HourlyCost = coalesce(s.HourlyCost, r.DefaultRate, m.HourlyCost), RowRev = m.RowRev + 1
            FROM TeamMember x
            LEFT JOIN Staff s ON s.StaffId = x.StaffId
            LEFT JOIN StaffRole r ON r.StaffRoleId = x.StaffRoleId
            WHERE x.TeamMemberId = m.TeamMemberId AND m.ProjectId = @id AND m.HourlyCost IS DISTINCT
            FROM coalesce(s.HourlyCost, r.DefaultRate, m.HourlyCost)
            """, new { id });
        return Reply(await TeamService.Done(w, id, "team.rates", id, new { updated = n }));
    }

    // Week cells (resource loader by week): fill a range, paste, clear
    [HttpPut("crew/{id:long}/hours")]
    public async Task<IActionResult> SetHours(long id, [FromBody] HoursIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.TeamMember(w, id);
        if (body.Cells is null || body.Cells.Count == 0)
        {
            throw ApiException.Bad("Nothing to save.");
        }
        if (body.Cells.Any(c => c.Hours is < 0 or > 80))
        {
            throw ApiException.Bad("Hours per week must be between 0 and 80.");
        }
        var weekIds = body.Cells.Select(c => c.WeekId).ToArray();
        var valid = await w.Scalar<int>("""
            SELECT count(*)
            FROM ProjectWeek
            WHERE ProjectId = @p AND WeekId = ANY(@weekIds)
            """, new { p = s.ProjectId, weekIds });
        if (valid != weekIds.Distinct().Count())
        {
            throw ApiException.Bad("Some weeks are not on this project's schedule.");
        }
        foreach (var c in body.Cells)
        {
            if (c.Hours == 0)
            {
                await w.Exec("""
                    DELETE
                    FROM TeamMemberWeek
                    WHERE TeamMemberId = @id AND WeekId = @wk
                    """, new { id, wk = c.WeekId });
            }
            else
            {
                await w.Exec("""
                    INSERT INTO TeamMemberWeek (TeamMemberId, WeekId, Hours)
                    VALUES (@id, @wk, @h)
                    ON CONFLICT (TeamMemberId, WeekId) DO UPDATE SET Hours = EXCLUDED.Hours
                    """, new { id, wk = c.WeekId, h = c.Hours });
            }
        }
        await w.Exec("UPDATE TeamMember SET ChangedAt = now() WHERE TeamMemberId = @id", new { id });
        return Reply(await TeamService.Done(w, s.ProjectId, "team.hours", id, new { cells = body.Cells.Count }));
    }

    // Month cells (resource loader by month): the month's hours are spread evenly over its weeks
    [HttpPut("crew/{id:long}/month-hours")]
    public async Task<IActionResult> SetMonthHours(long id, [FromBody] MonthIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.TeamMember(w, id);
        var weeks = (await w.Query<long>("""
            SELECT WeekId
            FROM ProjectWeek
            WHERE ProjectId = @p AND MonthNo = @m AND Phase <> 'precon'
            ORDER BY WeekNo
            """, new { p = s.ProjectId, m = body.MonthNo })).ToList();
        if (weeks.Count == 0)
        {
            throw ApiException.Bad("That month is not on the construction or closeout schedule.");
        }
        if (body.Hours < 0 || body.Hours > 80 * weeks.Count)
        {
            throw ApiException.Bad($"A month here can take 0 to {80 * weeks.Count} hours.");
        }
        var each = Math.Round(body.Hours / weeks.Count, 2);
        for (var i = 0; i < weeks.Count; i++)
        {
            // the last week takes the rounding
            var h = i == weeks.Count - 1 ? body.Hours - each * (weeks.Count - 1) : each;
            if (h <= 0)
            {
                await w.Exec("""
                    DELETE
                    FROM TeamMemberWeek
                    WHERE TeamMemberId = @id AND WeekId = @wk
                    """, new { id, wk = weeks[i] });
            }
            else
            {
                await w.Exec("""
                    INSERT INTO TeamMemberWeek (TeamMemberId, WeekId, Hours)
                    VALUES (@id, @wk, @h)
                    ON CONFLICT (TeamMemberId, WeekId) DO UPDATE SET Hours = EXCLUDED.Hours
                    """, new { id, wk = weeks[i], h });
            }
        }
        return Reply(await TeamService.Done(w, s.ProjectId, "team.hours", id, body));
    }

    // Set hours/budget (was: Set Team Member Budget): weekly hours for a phase (the browser turns a budget into hours)
    [HttpPut("crew/{id:long}/phase-hours")]
    public async Task<IActionResult> SetPhaseHours(long id, [FromBody] List<PhaseHoursIn> body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.TeamMember(w, id);
        if (body is null || body.Count == 0)
        {
            throw ApiException.Bad("Nothing to save.");
        }
        foreach (var p in body)
        {
            await TeamService.SetPhaseHours(w, id, s.ProjectId, p.Phase, p.Hours, p.Weeks);
        }
        return Reply(await TeamService.Done(w, s.ProjectId, "team.hours", id, body));
    }

    // Set per diem (was: Set Per Diem)
    [HttpPut("crew/{id:long}/per-diem")]
    public async Task<IActionResult> SetPerDiem(long id, [FromBody] PerDiemIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.TeamMember(w, id);
        if (body.Clear == true)
        {
            await w.Exec("""
                UPDATE TeamMember
                SET PerDiemPlaceId = NULL, PerDiemStart = NULL, PerDiemEnd = NULL, PerDiemDaysCount = 0,
                  PerDiemCost = 0, RowRev = RowRev + 1
                WHERE TeamMemberId = @id
                """, new { id });
            return Reply(await TeamService.Done(w, s.ProjectId, "team.perdiem", id, body));
        }
        var days = body.Days ?? "weekdays";
        var kind = body.Kind ?? "both";
        if (days is not ("weekdays" or "alldays"))
        {
            throw ApiException.Bad("Per diem days must be week days or all days.");
        }
        if (kind is not ("hotel" or "meals" or "both"))
        {
            throw ApiException.Bad("Expense type must be hotel, meals or both.");
        }
        if (body.PlaceId is null || body.Start is null || body.End is null)
        {
            throw ApiException.Bad("Pick a destination and the travel dates.");
        }
        if (body.End < body.Start)
        {
            throw ApiException.Bad("The travel end date is before the start date.");
        }
        if (body.End.Value.DayNumber - body.Start.Value.DayNumber > 3660)
        {
            throw ApiException.Bad("Travel can be at most 10 years.");
        }
        var place = await w.One<(int[]? lodging, int meals)>("""
            SELECT Lodging, Meals
            FROM PerDiemPlace
            WHERE PlaceId = @p
            """, new { p = body.PlaceId });
        if (place.lodging is null)
        {
            throw ApiException.Bad("Unknown per diem destination.");
        }
        var (n, cost) = Crew.PerDiem(
            body.Start.Value, body.End.Value, days == "alldays", kind, place.lodging, place.meals);
        await w.Exec("""
            UPDATE TeamMember
            SET PerDiemPlaceId = @p, PerDiemStart = @st, PerDiemEnd = @en, PerDiemDays = @days, PerDiemKind = @kind,
              PerDiemDaysCount = @n, PerDiemCost = @cost, RowRev = RowRev + 1
            WHERE TeamMemberId = @id
            """, new { id, p = body.PlaceId, st = body.Start, en = body.End, days, kind, n, cost });
        return Reply(await TeamService.Done(
            w, s.ProjectId, "team.perdiem", id, new { body.PlaceId, body.Start, body.End, days, kind, n, cost }));
    }

    // Per diem destinations: city / county / zip / state search (was: Matching Rates)
    [HttpGet("per-diem/places")]
    public async Task<IActionResult> GetPerDiemPlaces(
        [FromQuery] string? q,
        [FromQuery] string? state,
        [FromQuery] string? zip)
    {
        HttpContext.Me();
        await using var c = await db.Open();
        var year = await c.ExecuteScalarAsync<int?>("SELECT max(FiscalYear) FROM PerDiemPlace") ?? DateTime.Today.Year;
        return Ok(await c.QueryAsync(
            """
            SELECT p.PlaceId AS "placeId", p.City AS "city", p.County AS "county", p.StateCode AS "stateCode",
              p.LocationDefined AS "locationDefined",
                   p.Lodging AS "lodging", p.Meals AS "meals", p.FiscalYear AS "fiscalYear"
            FROM PerDiemPlace p
            WHERE p.FiscalYear = @year
              AND (@state::text IS NULL OR p.StateCode = upper(@state) OR p.StateCode IS NULL)
              AND (@zip::text IS NULL OR p.PlaceId IN (SELECT z.PlaceId FROM PerDiemZip z WHERE z.Zip = @zip))
              AND (@q::text IS NULL OR p.City ILIKE '%' || @q || '%' OR p.County ILIKE '%' || @q || '%' OR p.LocationDefined ILIKE '%' || @q || '%' OR p.City = 'Standard Rate')
            ORDER BY (p.City = 'Standard Rate'), p.StateCode NULLS FIRST, p.City LIMIT 60
            """,
            new
            {
                year,
                q = string.IsNullOrWhiteSpace(q) ? null : q.Trim(),
                state = string.IsNullOrWhiteSpace(state) ? null : state.Trim(),
                zip = string.IsNullOrWhiteSpace(zip) ? null : zip.Trim(),
            }));
    }

    // Columns (was: Add Columns / display options): per person, for this project or every project
    [HttpPut("columns/{grid}")]
    public async Task<IActionResult> SaveColumns(string grid, [FromBody] ColumnsIn body)
    {
        var me = HttpContext.Me();
        if (grid is not "crew")
        {
            throw ApiException.Bad("Unknown grid.");
        }
        if (body.Columns is null || body.Columns.Count > 40 || body.Columns.Any(x => x.Length > 40))
        {
            throw ApiException.Bad("Too many columns.");
        }
        await using var c = await db.Open();
        var pid = body.AllProjects == true ? 0 : body.ProjectId ?? 0;
        if (body.AllProjects == true)
        {
            await c.ExecuteAsync("""
                DELETE
                FROM ColumnChoice
                WHERE UserId = @u AND GridKey = @grid
                """, new { u = me.UserId, grid });
        }
        await c.ExecuteAsync("""
            INSERT INTO ColumnChoice (UserId, GridKey, ProjectId, Columns) VALUES (@u, @grid, @pid, @cols)
            ON CONFLICT (UserId, GridKey, ProjectId) DO UPDATE SET Columns = EXCLUDED.Columns
            """, new { u = me.UserId, grid, pid, cols = body.Columns.Distinct().ToArray() });
        return Ok(new { columns = body.Columns });
    }

    // ------------------------------------------------------------------ precon services expenses / project overheads
    [HttpGet("versions/{id:long}/costs")]
    public async Task<IActionResult> GetCosts(long id, [FromQuery, BindRequired] string area)
    {
        TeamService.CheckArea(area);
        await using var c = await db.Open();
        await Access.Version(c, HttpContext.Me(), id);
        return Reply(await TeamService.LoadCosts(c, null, id, area));
    }

    [HttpPost("versions/{id:long}/costs")]
    public async Task<IActionResult> AddCost(long id, [FromBody] CostIn body)
    {
        TeamService.CheckArea(body.Area);
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, id);
        if (string.IsNullOrWhiteSpace(body.ItemName))
        {
            throw ApiException.Bad("Give the expense a description.");
        }
        if (body.Qty < 0 || body.Rate < 0)
        {
            throw ApiException.Bad("Quantity and rate can't be negative.");
        }
        var cid = await w.Scalar<long>(
            """
            INSERT INTO CostLine (VersionId, Area, CategoryName, ItemName, SortKey, Qty, UomCode, Rate, IsBillable,
              Note, CsiCode, ChangedBy)
            VALUES (@id, @Area::CostArea, coalesce(nullif(trim(@CategoryName), ''), 'General'), trim(@ItemName),
                    (SELECT coalesce(max(SortKey), 0) + 1 FROM CostLine WHERE VersionId = @id AND Area = @Area::CostArea),
                    coalesce(@Qty, 1), nullif(upper(@UomCode), ''), coalesce(@Rate, 0), coalesce(@IsBillable, true),
                      @Note, nullif(trim(@CsiCode), ''), @u) RETURNING CostLineId
            """,
            new
            {
                id,
                body.Area,
                body.CategoryName,
                body.ItemName,
                body.Qty,
                body.UomCode,
                body.Rate,
                body.IsBillable,
                body.Note,
                body.CsiCode,
                u = w.User.UserId,
            });
        return Reply(await TeamService.CostsDone(w, id, s.ProjectId, body.Area!, "cost.create", cid, body));
    }

    [HttpPatch("costs/{id:long}")]
    public async Task<IActionResult> UpdateCost(long id, [FromBody] CostIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Cost(w, id);
        await TradeService.CheckRev(w, "CostLine", "CostLineId", id, body.RowRev);
        if (body.Qty < 0 || body.Rate < 0)
        {
            throw ApiException.Bad("Quantity and rate can't be negative.");
        }
        var area = await w.Scalar<string>("SELECT Area::text FROM CostLine WHERE CostLineId = @id", new { id });
        await w.Exec(
            """
            UPDATE CostLine
            SET CategoryName = coalesce(nullif(trim(@CategoryName), ''), CategoryName),
              ItemName = CASE WHEN @ItemName IS NULL THEN ItemName ELSE trim(@ItemName) END,
              Qty = coalesce(@Qty, Qty),
                UomCode = CASE WHEN @UomCode IS NULL THEN UomCode ELSE nullif(upper(@UomCode), '') END,
                Rate = coalesce(@Rate, Rate),
              IsBillable = coalesce(@IsBillable, IsBillable),
                CsiCode = CASE WHEN @CsiCode IS NULL THEN CsiCode ELSE nullif(trim(@CsiCode), '') END,
              Note = CASE WHEN @Note IS NULL THEN Note ELSE nullif(@Note, '') END, ChangedBy = @u,
                ChangedAt = now(),
                RowRev = RowRev + 1
            WHERE CostLineId = @id
            """,
            new
            {
                body.CategoryName,
                body.ItemName,
                body.Qty,
                body.UomCode,
                body.Rate,
                body.IsBillable,
                body.CsiCode,
                body.Note,
                u = w.User.UserId,
                id,
            });
        return Reply(await TeamService.CostsDone(w, s.VersionId, s.ProjectId, area, "cost.update", id, body));
    }

    [HttpDelete("costs/{id:long}")]
    public async Task<IActionResult> DeleteCost(long id)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Cost(w, id);
        var area = await w.Scalar<string>("SELECT Area::text FROM CostLine WHERE CostLineId = @id", new { id });
        await w.Exec("DELETE FROM CostLine WHERE CostLineId = @id", new { id });
        return Reply(await TeamService.CostsDone(w, s.VersionId, s.ProjectId, area, "cost.delete", id));
    }

    // Delete selected (was: Delete Selected, with confirmation)
    [HttpPost("versions/{id:long}/costs/delete")]
    public async Task<IActionResult> DeleteCosts(
        long id,
        [FromQuery, BindRequired] string area,
        [FromBody] TeamIdsIn body)
    {
        TeamService.CheckArea(area);
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, id);
        if (body.Ids is null || body.Ids.Count == 0)
        {
            throw ApiException.Bad("Nothing selected.");
        }
        var n = await w.Exec("""
            DELETE
            FROM CostLine
            WHERE VersionId = @id AND Area = @area::CostArea AND CostLineId = ANY(@ids)
            """, new { id, area, ids = body.Ids.ToArray() });
        return Reply(await TeamService.CostsDone(
            w, id, s.ProjectId, area, "cost.delete", $"{n} lines", new { deleted = n }));
    }

    // Quoted % or Quoted total (a total back-calculates the %, capped at 100%)
    [HttpPut("versions/{id:long}/costs/quoted")]
    public async Task<IActionResult> SetCostsQuoted(long id, [FromBody] QuotedIn body)
    {
        TeamService.CheckArea(body.Area);
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, id);
        decimal pct;
        if (body.QuotedTotal is decimal qt)
        {
            if (qt < 0)
            {
                throw ApiException.Bad("The quoted total can't be negative.");
            }
            dynamic cur = await TeamService.LoadCosts(w.C, w.Tx, id, body.Area);
            // the % applies to what's quoted to the client: billable lines (+ labour for precon), so divide by that
            decimal quotable = (decimal)cur.totals.billableActual + (decimal)cur.totals.labourActual;
            pct = quotable > 0 ? qt / quotable * 100m : 0;
        }
        else
        {
            pct = body.QuotedPct ?? throw ApiException.Bad("Send a Quoted % or a Quoted total.");
        }
        pct = Math.Round(Math.Clamp(pct, 0, 100), 3);
        await w.Exec(
            $"UPDATE ProjectVersion SET {(body.Area == "precon"
                ? "PreconQuotedPct"
                : "GenreqQuotedPct")} = @pct WHERE VersionId = @id",
            new { id, pct });
        return Reply(await TeamService.CostsDone(w, id, s.ProjectId, body.Area, "cost.quoted", id, new { pct }));
    }

    // Copy expense template (was: Copy Expense Template)
    [HttpPost("versions/{id:long}/costs/apply-kit")]
    public async Task<IActionResult> ApplyCostKit(long id, [FromBody] CostKitIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, id);
        await Access.CostKit(w, body.CostKitId);
        var area = await w.Scalar<string?>("""
            SELECT Area::text
            FROM CostKit
            WHERE CostKitId = @k
            """, new { k = body.CostKitId }) ?? throw ApiException.Bad("Unknown cost template.");
        var n = await w.Exec("""
            INSERT INTO CostLine (VersionId, Area, CategoryName, ItemName, SortKey, Qty, UomCode, Rate, CsiCode,
              IsBillable, ChangedBy)
            SELECT @id, k.Area, i.CategoryName, i.ItemName,
                   (SELECT coalesce(max(SortKey), 0) FROM CostLine WHERE VersionId = @id AND Area = k.Area) + row_number() OVER (ORDER BY i.SortOrder, i.CostKitItemId),
                   coalesce(i.DefaultQty, 0), i.UomCode, coalesce(i.DefaultRate, 0), i.CsiCode, i.IsBillable, @u
            FROM CostKit k JOIN CostKitItem i ON i.CostKitId = k.CostKitId
            WHERE k.CostKitId = @k
            AND NOT EXISTS (SELECT 1 FROM CostLine c
                WHERE c.VersionId = @id AND c.Area = k.Area AND lower(c.ItemName) = lower(i.ItemName))
            """, new { id, k = body.CostKitId, u = w.User.UserId });
        await TeamService.ApplyQuotedPct(w, id, area);
        var sum = await Recalc.Summary(w, id, "cost.kit");
        await w.Log(s.ProjectId, id, "cost.kit", "version", id, after: new { body.CostKitId, added = n });
        await w.Commit();
        return Ok(new { added = n, costs = await TeamService.LoadCosts(w.C, null, id, area), totalsHash = sum.Hash });
    }
}
