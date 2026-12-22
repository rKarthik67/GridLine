using Dapper;
using Npgsql;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Models;

namespace Preconic.Services;

/// <summary>Queries and helpers shared by the team endpoints and other parts of the API.</summary>
public static class TeamService
{
    internal static readonly string[] Groups = ["operations", "siteops", "corporate"];

    // ------------------------------------------------------------------ crew plan
    public static async Task<object> LoadTeam(
        NpgsqlConnection c,
        NpgsqlTransaction? t,
        long projectId,
        long? userId = null)
    {
        var (weeks, members, esc) = await Crew.Load(c, t, projectId);
        Crew.Totals Sum(
            Func<Crew.MemberRow, decimal> h,
            Func<Crew.MemberRow, decimal> cost,
            Func<Crew.MemberRow, decimal> q) => new(members.Sum(h), members.Sum(cost), members.Sum(q));
        var columns = userId is long u ? await c.QueryFirstOrDefaultAsync<string[]>("""
            SELECT Columns
            FROM ColumnChoice
            WHERE UserId = @u AND GridKey = 'crew' AND ProjectId IN (@projectId, 0)
            ORDER BY ProjectId DESC
            LIMIT 1
            """, new { u, projectId }, t) : null;
        var dates = await c.QueryFirstAsync("""
            SELECT to_char(PreconStartOn, 'YYYY-MM-DD') AS "preconStartOn",
              to_char(PreconEndOn, 'YYYY-MM-DD') AS "preconEndOn",
              to_char(BuildStartOn, 'YYYY-MM-DD') AS "buildStartOn", to_char(BuildEndOn, 'YYYY-MM-DD') AS "buildEndOn",
              to_char(CloseoutOn, 'YYYY-MM-DD') AS "closeoutOn",
                   (SELECT count(*) FROM ProjectWeek w WHERE w.ProjectId = p.ProjectId AND w.Phase = 'precon')::int AS "preconWeeks",
                   (SELECT count(*) FROM ProjectWeek w WHERE w.ProjectId = p.ProjectId AND w.Phase = 'build')::int AS "buildWeeks",
                   (SELECT count(*) FROM ProjectWeek w WHERE w.ProjectId = p.ProjectId AND w.Phase = 'closeout')::int AS "closeoutWeeks"
            FROM Project p WHERE p.ProjectId = @projectId
            """, new { projectId }, t);
        var first = weeks.Count > 0 ? weeks.Min(x => x.StartsOn.Year) : 0;
        return new
        {
            projectId, salaryEscalationPct = esc, schedule = dates,
            weeks = weeks.Select(
                w => new
                {
                    weekId = w.WeekId,
                    weekNo = w.WeekNo,
                    startsOn = DateOnly.FromDateTime(w.StartsOn),
                    phase = w.Phase,
                    monthNo = w.MonthNo,
                    year = w.StartsOn.Year,
                    multiplier = Math.Round(Crew.Multiplier(w.StartsOn, first, esc), 6),
                }),
            members,
            totals = new
            {
                construction = Sum(m => m.ConstructionHours, m => m.ConstructionCost, m => m.ConstructionQuoted),
                closeout = Sum(m => m.CloseoutHours, m => m.CloseoutCost, m => m.CloseoutQuoted),
                total = Sum(m => m.TotalHours, m => m.TotalCost, m => m.TotalQuoted),
                perDiem = members.Sum(m => m.PerDiemCost), relocation = members.Sum(m => m.RelocationCost),
            },
            columns,
        };
    }

    /// <summary>Crew quotes are General conditions on every unlocked version's roll-up.</summary>
    internal static async Task RecalcProject(Work w, long projectId, string trigger)
    {
        foreach (var vid in await w.Query<long>("""
            SELECT VersionId
            FROM ProjectVersion
            WHERE ProjectId = @projectId AND Status <> 'locked'
            """, new { projectId }))
        {
            await Recalc.Summary(w, vid, trigger);
        }
    }

    internal static async Task<IResult> Done(Work w, long projectId, string verb, long id, object? after = null)
    {
        await RecalcProject(w, projectId, verb);
        await w.Log(projectId, null, verb, "team", id, after: after);
        await w.Commit();
        return Results.Ok(await LoadTeam(w.C, null, projectId, w.User.UserId));
    }

    internal static async Task SetPhaseHours(
        Work w,
        long memberId,
        long projectId,
        string phase,
        decimal hours,
        int? weeks)
    {
        if (phase is not ("build" or "closeout"))
        {
            throw ApiException.Bad("Phase must be build or closeout.");
        }
        if (hours is < 0 or > 80)
        {
            throw ApiException.Bad("Hours per week must be between 0 and 80.");
        }
        await w.Exec("""
            DELETE
            FROM TeamMemberWeek mw USING ProjectWeek wk
            WHERE mw.WeekId = wk.WeekId AND mw.TeamMemberId = @memberId AND wk.Phase = @phase::TeamPhase;
            INSERT INTO TeamMemberWeek (TeamMemberId, WeekId, Hours)
            SELECT @memberId, WeekId, @hours
            FROM (SELECT WeekId,
              row_number() OVER (ORDER BY WeekNo) AS n
              FROM ProjectWeek
              WHERE ProjectId = @projectId AND Phase = @phase::TeamPhase) x
            WHERE @hours > 0 AND (@weeks::int IS NULL OR x.n <= @weeks);
            """, new { memberId, projectId, phase, hours, weeks });
    }

    internal static DateOnly Monday(DateOnly d) => d.AddDays(-(((int)d.DayOfWeek + 6) % 7));

    internal static IEnumerable<DateOnly> Mondays(DateOnly? from, DateOnly? to)
    {
        if (from is null || to is null || to < from)
        {
            yield break;
        }
        for (var m = Monday(from.Value); m <= to.Value; m = m.AddDays(7))
        {
            yield return m;
        }
    }

    /// <summary>
    /// Weeks follow the dates like today's sp_synchWeeks: precon weeks from precon start to end, construction weeks
    /// from
    /// construction start to substantial completion, closeout weeks after that up to the closeout date. A week that
    /// stays
    /// (same phase and Monday) keeps its hours; weeks that drop out lose theirs. apply = false reports only.
    /// </summary>
    public static async Task<List<WeekChange>> RebuildWeeks(Work w, long projectId, bool apply)
    {
        var d = await w.One<(DateTime? ps, DateTime? pe, DateTime? bs, DateTime? be, DateTime? co)>(
            """
            SELECT PreconStartOn, PreconEndOn, BuildStartOn, BuildEndOn, CloseoutOn
            FROM Project
            WHERE ProjectId = @projectId
            """, new { projectId });
        DateOnly? D(DateTime? x) => x is DateTime v ? DateOnly.FromDateTime(v) : null;
        var want = Mondays(D(d.ps), D(d.pe)).Select(m => ("precon", m))
            .Concat(Mondays(D(d.bs), D(d.be)).Select(m => ("build", m)))
            .Concat(D(d.be) is DateOnly be ? Mondays(
                Monday(be).AddDays(7), D(d.co)).Select(m => ("closeout", m)) : []).ToList();
        var have = (await w.Query<(long id, string phase, DateTime startsOn, decimal hours)>("""
            SELECT wk.WeekId, wk.Phase::text, wk.StartsOn,
              coalesce((SELECT sum(Hours) FROM TeamMemberWeek mw WHERE mw.WeekId = wk.WeekId), 0)
            FROM ProjectWeek wk
            WHERE wk.ProjectId = @projectId
            """, new { projectId })).ToList();
        var wantSet = want.ToHashSet();
        var gone = have.Where(h => !wantSet.Contains((h.phase, DateOnly.FromDateTime(h.startsOn)))).ToList();
        var haveSet = have.Select(h => (h.phase, DateOnly.FromDateTime(h.startsOn))).ToHashSet();
        var changes = new[]
        {
            "precon",
            "build",
            "closeout",
        }.Select(p => new WeekChange(
            p,
            want.Count(x => x.Item1 == p && !haveSet.Contains(x)),
            gone.Count(g => g.phase == p),
            gone.Where(g => g.phase == p).Sum(g => g.hours))).ToList();
        if (!apply)
        {
            return changes;
        }
        if (gone.Count > 0)
        {
            await w.Exec(
                "DELETE FROM ProjectWeek WHERE WeekId = ANY(@ids)", new { ids = gone.Select(g => g.id).ToArray() });
        }
        // park numbers before renumbering
        await w.Exec("UPDATE ProjectWeek SET WeekNo = -WeekNo - 10000 WHERE ProjectId = @projectId", new { projectId });
        var ordered = want.OrderBy(x => x.Item2).ThenBy(x => x.Item1 == "precon"
            ? 0
            : x.Item1 == "build" ? 1 : 2).ToList();
        var first = ordered.Count > 0 ? ordered[0].Item2 : default;
        for (var i = 0; i < ordered.Count; i++)
        {
            var (phase, m) = ordered[i];
            var month = (m.Year - first.Year) * 12 + m.Month - first.Month + 1;
            var n = await w.Exec("""
                UPDATE ProjectWeek
                SET WeekNo = @no, MonthNo = @month
                WHERE ProjectId = @projectId AND Phase = @phase::TeamPhase AND StartsOn = @m
                """, new { no = i + 1, month, projectId, phase, m });
            if (n == 0)
            {
                await w.Exec("""
                    INSERT INTO ProjectWeek (ProjectId, WeekNo, StartsOn, Phase, MonthNo)
                    VALUES (@projectId, @no, @m, @phase::TeamPhase, @month)
                    """, new { projectId, no = i + 1, m, phase, month });
            }
        }
        await w.Exec("""
            UPDATE ProjectVersion
            SET BuildMonths = round(@b / 4.345, 1)
            WHERE ProjectId = @projectId AND Status <> 'locked'
            """, new { projectId, b = (decimal)want.Count(x => x.Item1 == "build") });
        return changes;
    }

    // ------------------------------------------------------------------ precon services expenses / project overheads
    public static async Task<object> LoadCosts(NpgsqlConnection c, NpgsqlTransaction? t, long versionId, string area)
    {
        var lines = (await c.QueryAsync("""
            SELECT CostLineId AS "costLineId", CategoryName AS "categoryName", ItemName AS "itemName",
              SortKey AS "sortKey", Qty AS "qty", UomCode AS "uomCode",
                   Rate AS "rate", QuotedRate AS "quotedRate", IsBillable AS "isBillable",
                     ActualTotal AS "actualTotal", QuotedTotal AS "quotedTotal", Note AS "note", CsiCode AS "csiCode",
                   (SELECT w.CodeTitle FROM WorkCode w WHERE w.CsiCode = cl.CsiCode LIMIT 1) AS "csiTitle",
                     RowRev AS "rowRev",
                   ChangedAt AS "changedAt",
                     (SELECT u.GivenName || ' ' || u.FamilyName FROM AppUser u WHERE u.UserId = cl.ChangedBy) AS "changedByName"
            FROM CostLine cl WHERE VersionId = @versionId AND Area = @area::CostArea ORDER BY SortKey, CostLineId
            """, new { versionId, area }, t)).ToList();
        var pct = await c.ExecuteScalarAsync<decimal>(
            $"SELECT {(area == "precon"
                ? "PreconQuotedPct"
                : "GenreqQuotedPct")} FROM ProjectVersion WHERE VersionId = @versionId",
            new { versionId },
            t);
        decimal actual = lines.Sum(l =>
            (decimal)l.actualTotal), billable = lines.Where(l =>
                (bool)l.isBillable).Sum(l => (decimal)l.actualTotal), quoted = lines.Sum(l => (decimal)l.quotedTotal);
        decimal labour = 0;
        if (area == "precon")
        {
            labour = await c.ExecuteScalarAsync<decimal?>("""
                SELECT sum(round(t.Hours * p.PostingRate, 2))
                FROM PreconMember p
                JOIN PreconMemberTask t ON t.PreconMemberId = p.PreconMemberId
                JOIN VersionTask vt ON vt.VersionId = p.VersionId AND vt.ActivityId = t.ActivityId
                WHERE p.VersionId = @versionId
                """, new { versionId }, t) ?? 0;
            quoted = Math.Round((labour + billable) * pct / 100m, 0, MidpointRounding.AwayFromZero);
        }
        return new { versionId, area, lines, quotedPct = pct,
                     totals = new
                     {
                         labourActual = labour,
                         expensesActual = actual,
                         billableActual = billable,
                         actual = labour + actual,
                         quoted,
                         difference = quoted - (labour + actual),
                     } };
    }

    /// <summary>Quoted rate follows the Quoted %: billable lines get rate × %, the rest 0 (was:
    /// handleMarkupBlur).</summary>
    public static Task ApplyQuotedPct(Work w, long versionId, string area) => w.Exec($"""
        UPDATE CostLine c SET QuotedRate = CASE WHEN c.IsBillable THEN round(c.Rate * v.{(area == "precon"
            ? "PreconQuotedPct"
            : "GenreqQuotedPct")} / 100, 2) ELSE 0 END
        FROM ProjectVersion v WHERE v.VersionId = c.VersionId AND c.VersionId = @versionId AND c.Area = @area::CostArea
          AND c.QuotedRate IS DISTINCT FROM CASE WHEN c.IsBillable THEN round(c.Rate * v.{(area == "precon"
              ? "PreconQuotedPct"
              : "GenreqQuotedPct")} / 100, 2) ELSE 0 END
        """, new { versionId, area });

    internal static async Task<IResult> CostsDone(
        Work w,
        long versionId,
        long projectId,
        string area,
        string verb,
        object? key,
        object? after = null)
    {
        await ApplyQuotedPct(w, versionId, area);
        var sum = await Recalc.Summary(w, versionId, verb);
        await w.Log(projectId, versionId, verb, "cost", key, after: after);
        await w.Commit();
        return Results.Ok(new { costs = await LoadCosts(w.C, null, versionId, area), totalsHash = sum.Hash });
    }

    internal static void CheckArea(string? area) { if (area is not ("precon" or "genreq"))
    {
        throw ApiException.Bad("Area must be 'precon' or 'genreq'.");
    } }
}
