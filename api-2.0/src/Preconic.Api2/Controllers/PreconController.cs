using Microsoft.AspNetCore.Mvc;
using Dapper;
using Npgsql;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Models;
using Preconic.Services;

namespace Preconic.Controllers;

/// <summary>
/// Precon services team (was: Preconstruction → Team Members): people grouped by team, an actual posting rate,
/// the role's quoted posting rate, and hours per precon task. Tasks (was: Change Precon Dept Tasks) come from
/// the company library, plus ad-hoc tasks for one project.
/// </summary>
[Tags("Precon services team and tasks")]
public sealed class PreconController(Db db) : ApiControllerBase
{
    [HttpGet("versions/{id:long}/precon-team")]
    public async Task<IActionResult> GetPreconTeam(long id)
    {
        await using var c = await db.Open();
        await Access.Version(c, HttpContext.Me(), id);
        return Reply(await PreconService.Load(c, null, id));
    }

    // Add Team member in Preconstruction: team, role, person (or TBA), posting rate
    [HttpPost("versions/{id:long}/precon-team")]
    public async Task<IActionResult> AddPreconTeamMember(long id, [FromBody] PreconMemberIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, id);
        var group = body.TeamGroup ?? "corporate";
        if (!PreconService.Groups.Contains(group))
        {
            throw ApiException.Bad("Team must be operations, siteops or corporate.");
        }
        if (body.PostingRate is < 0)
        {
            throw ApiException.Bad("The posting rate can't be negative.");
        }
        long? roleId = body.StaffRoleId;
        decimal? rate = body.PostingRate;
        if (body.StaffId is long sid)
        {
            var st = await w.One<(string name, long? roleId, decimal? cost)>("""
                SELECT FullName, StaffRoleId, HourlyCost
                FROM Staff
                WHERE StaffId = @sid AND CompanyId = @cid
                """, new { sid, cid = w.User.CompanyId });
            if (st.name is null)
            {
                throw ApiException.Bad("Unknown staff member.");
            }
            roleId ??= st.roleId;
            rate ??= st.cost;
        }
        if (roleId is null)
        {
            throw ApiException.Bad("Pick an employee role.");
        }
        var r = await w.One<(string name, decimal? rate)>("""
            SELECT RoleName, DefaultRate
            FROM StaffRole
            WHERE StaffRoleId = @roleId AND CompanyId = @cid
            """, new { roleId, cid = w.User.CompanyId });
        var role = r.name ?? throw ApiException.Bad("Unknown employee role.");
        var key = (await w.Scalar<decimal?>("""
            SELECT max(SortKey)
            FROM PreconMember
            WHERE VersionId = @id
            """, new { id }) ?? 0) + 1;
        var mid = await w.Scalar<long>("""
            INSERT INTO PreconMember (VersionId, StaffId, StaffRoleId, RoleLabel, TeamGroup, SortKey, PostingRate,
              QuotedRate)
            VALUES (@id, @StaffId, @roleId, @role, @group, @key, coalesce(@rate, 0), @quoted) RETURNING PreconMemberId
            """, new { id, body.StaffId, roleId, role, group, key, rate = rate ?? r.rate, quoted = r.rate });
        return Reply(await PreconService.Done(
            w, id, s.ProjectId, "precon.create", mid, new { role, body.StaffId, group }));
    }

    // Change employee / posting rate / team / move
    [HttpPatch("precon-team/{id:long}")]
    public async Task<IActionResult> UpdatePreconTeamMember(long id, [FromBody] PreconMemberIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.PreconMember(w, id);
        await TradeService.CheckRev(w, "PreconMember", "PreconMemberId", id, body.RowRev);
        if (body.TeamGroup is not null && !PreconService.Groups.Contains(body.TeamGroup))
        {
            throw ApiException.Bad("Team must be operations, siteops or corporate.");
        }
        if (body.PostingRate is < 0)
        {
            throw ApiException.Bad("The posting rate can't be negative.");
        }
        decimal? rate = body.PostingRate;
        long? roleId = body.StaffRoleId;
        string? role = null;
        decimal? quoted = null;
        if (body.StaffId is long sid)
        {
            var st = await w.One<(decimal? cost, long? roleId)>("""
                SELECT HourlyCost, StaffRoleId
                FROM Staff
                WHERE StaffId = @sid AND CompanyId = @cid
                """, new { sid, cid = w.User.CompanyId });
            rate ??= st.cost;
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
            role = r.name;
            quoted = r.rate;
        }
        decimal? key = null;
        if (body.MoveAfterId is long after)
        {
            var a = after == 0 ? (decimal?)null : await w.Scalar<decimal?>("""
                SELECT SortKey
                FROM PreconMember
                WHERE PreconMemberId = @after
                """, new { after });
            var b = await w.Scalar<decimal?>("""
                SELECT min(SortKey)
                FROM PreconMember
                WHERE VersionId = @v AND SortKey > coalesce(@a, -1e9) AND PreconMemberId <> @id
                """, new { v = s.VersionId, a, id });
            key = a is null ? (b ?? 1) - 1 : b is null ? a + 1 : Math.Round((a.Value + b.Value) / 2, 4);
        }
        await w.Exec("""
            UPDATE PreconMember
            SET StaffId = coalesce(@StaffId, StaffId), StaffRoleId = coalesce(@roleId, StaffRoleId),
              RoleLabel = coalesce(@role, RoleLabel),
              QuotedRate = coalesce(@quoted, QuotedRate), PostingRate = coalesce(@rate, PostingRate),
                TeamGroup = coalesce(@TeamGroup, TeamGroup),
              SortKey = coalesce(@key, SortKey), RowRev = RowRev + 1
            WHERE PreconMemberId = @id
            """, new { body.StaffId, roleId, role, quoted, rate, body.TeamGroup, key, id });
        return Reply(await PreconService.Done(w, s.VersionId, s.ProjectId, "precon.update", id, body));
    }

    [HttpDelete("precon-team/{id:long}")]
    public async Task<IActionResult> DeletePreconTeamMember(long id)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.PreconMember(w, id);
        await w.Exec("DELETE FROM PreconMember WHERE PreconMemberId = @id", new { id });
        return Reply(await PreconService.Done(w, s.VersionId, s.ProjectId, "precon.delete", id));
    }

    [HttpPost("versions/{id:long}/precon-team/delete")]
    public async Task<IActionResult> DeletePreconTeamMembers(long id, [FromBody] PreconIdsIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, id);
        if (body.Ids is null || body.Ids.Count == 0)
        {
            throw ApiException.Bad("Nothing selected.");
        }
        var n = await w.Exec("""
            DELETE
            FROM PreconMember
            WHERE VersionId = @id AND PreconMemberId = ANY(@ids)
            """, new { id, ids = body.Ids.ToArray() });
        return Reply(await PreconService.Done(w, id, s.ProjectId, "precon.delete", $"{n} people"));
    }

    // Hours per task (one cell, a paste, a fill)
    [HttpPut("precon-team/{id:long}/tasks")]
    public async Task<IActionResult> SetMemberTasks(long id, [FromBody] List<TaskCell> cells)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.PreconMember(w, id);
        if (cells is null || cells.Count == 0)
        {
            throw ApiException.Bad("Nothing to save.");
        }
        if (cells.Any(c => c.Hours is < 0 or > 10000))
        {
            throw ApiException.Bad("Hours on a task must be between 0 and 10,000.");
        }
        var ok = (await w.Query<long>("""
            SELECT ActivityId
            FROM VersionTask
            WHERE VersionId = @v
            """, new { v = s.VersionId })).ToHashSet();
        if (cells.Any(c => !ok.Contains(c.ActivityId)))
        {
            throw ApiException.Bad("That task is not on this version. Use Change tasks to add it.");
        }
        foreach (var c in cells)
        {
            await w.Exec("""
                INSERT INTO PreconMemberTask (PreconMemberId, ActivityId, Hours) VALUES (@id, @a, @h)
                ON CONFLICT (PreconMemberId, ActivityId) DO UPDATE SET Hours = EXCLUDED.Hours
                """, new { id, a = c.ActivityId, h = c.Hours });
        }
        return Reply(await PreconService.Done(
            w, s.VersionId, s.ProjectId, "precon.hours", id, new { cells = cells.Count }));
    }

    // Change tasks: library on the left, this version's tasks on the right, plus ad-hoc tasks
    [HttpGet("versions/{id:long}/precon-tasks")]
    public async Task<IActionResult> GetPreconTasks(long id)
    {
        await using var c = await db.Open();
        var s = await Access.Version(c, HttpContext.Me(), id);
        return Ok(await c.QueryAsync("""
            SELECT a.ActivityId AS "activityId", a.ActivityName AS "taskName", a.IsDefault AS "isDefault",
              a.ProjectId IS NOT NULL AS "isAdhoc",
                   vt.SortOrder AS "sortOrder", vt.VersionId IS NOT NULL AS "selected"
            FROM Activity a LEFT JOIN VersionTask vt ON vt.ActivityId = a.ActivityId AND vt.VersionId = @id
            WHERE a.Phase = 'precon' AND a.IsActive AND a.CompanyId = @cid AND (a.ProjectId IS NULL OR a.ProjectId = @p)
            ORDER BY vt.SortOrder NULLS LAST, a.SortOrder, a.ActivityId
            """, new { id, p = s.ProjectId, cid = HttpContext.Me().CompanyId }));
    }

    [HttpPut("versions/{id:long}/precon-tasks")]
    public async Task<IActionResult> SetPreconTasks(long id, [FromBody] TasksPut body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, id);
        var adhoc = (body.Adhoc
            ?? []).Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if ((body.ActivityIds?.Count ?? 0) == 0 && adhoc.Count == 0)
        {
            throw ApiException.Bad("You must either select a task from the library or add an ad-hoc one.");
        }
        if (adhoc.Any(x => x.Length > 120))
        {
            throw ApiException.Bad("Task names can be at most 120 characters.");
        }
        var cid = w.User.CompanyId;
        var allowed = (await w.Query<long>("""
            SELECT ActivityId
            FROM Activity
            WHERE Phase = 'precon' AND IsActive AND CompanyId = @cid AND (ProjectId IS NULL OR ProjectId = @p)
            """, new { p = s.ProjectId, cid })).ToHashSet();
        if ((body.ActivityIds ?? []).Any(a => !allowed.Contains(a)))
        {
            throw ApiException.Bad("Unknown task.");
        }
        var ids = new List<long>();
        foreach (var name in adhoc)
        {
            ids.Add(await w.Scalar<long?>("""
                SELECT ActivityId
                FROM Activity
                WHERE Phase = 'precon' AND ProjectId = @p AND lower(ActivityName) = lower(@name)
                """, new { p = s.ProjectId, name })
                    ?? await w.Scalar<long>("""
                        INSERT INTO Activity (CompanyId, Phase, ActivityName, SortOrder, ProjectId)
                        VALUES (@cid, 'precon', @name, 0, @p)
                        RETURNING ActivityId
                        """, new { p = s.ProjectId, name, cid }));
        }
        ids.AddRange((body.ActivityIds ?? []).Where(a => !ids.Contains(a)));
        await w.Exec("DELETE FROM VersionTask WHERE VersionId = @id", new { id });
        for (var i = 0; i < ids.Count; i++)
        {
            await w.Exec("""
                INSERT INTO VersionTask (VersionId, ActivityId, SortOrder)
                VALUES (@id, @a, @o)
                """, new { id, a = ids[i], o = (short)(i + 1) });
        }
        return Reply(await PreconService.Done(w, id, s.ProjectId, "precon.tasks", id, new { tasks = ids.Count }));
    }
}
