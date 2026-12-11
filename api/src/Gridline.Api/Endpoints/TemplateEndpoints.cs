using Dapper;
using Gridline.Infrastructure;

namespace Gridline.Endpoints;

/// <summary>
/// Template library (was: Templates — Trade Scope, General Scope, Clarifications, Expenses). Each company keeps its own;
/// another company never sees them. Administrators create, edit, copy and delete them; projects start from or apply them.
///   trade-scope    → ScopeKit / ScopeKitLine                 (CSI code required, like BidTradeTemplates)
///   general-scope  → RequirementSet (IsTemplate) / RequirementLine (BidQuoteChecklists)
///   clarifications → QualificationSet / QualificationSetLine (ClarificationTemplates)
///   expenses       → CostKit / CostKitItem                   (ExpenseTemplates; bid section Project overheads or Precon services)
/// The editor saves the header and the whole list of lines in one call (like the original's Save), checked with RowRev.
/// </summary>
public static class TemplateEndpoints
{
    public sealed record LineIn(string? Section, string? Text, bool? IsHeading, string? Desired, bool? SkipInAdjustments, int? Indent,
                                string? Kind, string? CsiCode, decimal? Qty, string? Uom, decimal? Rate, bool? IsBillable);
    public sealed record TemplateIn(string? Name, string? Description, long? DivisionId, string? CsiCode, string? Area, bool? IsActive, bool? IsDefault,
                                    int? RowRev, List<LineIn>? Lines, long? CopyFromId);

    static readonly string[] Kinds = ["trade-scope", "general-scope", "clarifications", "expenses"];
    static readonly string[] Desired = ["included", "excluded", "price", "text"];
    static readonly string[] QualKinds = ["assumption", "exclusion", "qualification"];
    const int MaxLines = 5000;

    // table, id column, name column, company filter for templates
    static (string table, string id, string name, string where) Meta(string kind) => kind switch
    {
        "trade-scope" => ("ScopeKit", "KitId", "KitName", "true"),
        "general-scope" => ("RequirementSet", "RequirementSetId", "SetName", "IsTemplate"),
        "clarifications" => ("QualificationSet", "QualificationSetId", "SetName", "true"),
        "expenses" => ("CostKit", "CostKitId", "KitName", "true"),
        _ => throw ApiException.NotFound("Template type"),
    };

    const string ListSql = """
        WITH t AS (
          SELECT 'trade-scope' AS kind, k.KitId AS id, k.KitName AS name, k.Description, k.DivisionId, w.CsiCode, w.CodeTitle, NULL::text AS area,
                 k.IsActive, NULL::boolean AS isdefault, (SELECT count(*) FROM ScopeKitLine l WHERE l.KitId = k.KitId AND NOT l.IsHeading) AS lines,
                 (SELECT count(*) FROM Trade x WHERE x.KitId = k.KitId AND x.ArchivedAt IS NULL) AS used, k.CreatedBy, k.ChangedBy, k.ChangedAt, k.RowRev
          FROM ScopeKit k LEFT JOIN WorkCode w ON w.CodeId = k.CodeId WHERE k.CompanyId = @cid
          UNION ALL
          SELECT 'general-scope', s.RequirementSetId, s.SetName, s.Description, s.DivisionId, NULL, NULL, NULL, true, s.IsDefault,
                 (SELECT count(*) FROM RequirementLine l WHERE l.RequirementSetId = s.RequirementSetId AND NOT l.IsHeading),
                 (SELECT count(*) FROM ProjectVersion v WHERE v.RequirementSetId = s.RequirementSetId), s.CreatedBy, s.ChangedBy, s.ChangedAt, s.RowRev
          FROM RequirementSet s WHERE s.CompanyId = @cid AND s.IsTemplate
          UNION ALL
          SELECT 'clarifications', s.QualificationSetId, s.SetName, s.Description, s.DivisionId, NULL, NULL, NULL, s.IsActive, NULL,
                 (SELECT count(*) FROM QualificationSetLine l WHERE l.QualificationSetId = s.QualificationSetId), NULL, s.CreatedBy, s.ChangedBy, s.ChangedAt, s.RowRev
          FROM QualificationSet s WHERE s.CompanyId = @cid
          UNION ALL
          SELECT 'expenses', k.CostKitId, k.KitName, k.Description, k.DivisionId, NULL, NULL, k.Area::text, true, k.IsDefault,
                 (SELECT count(*) FROM CostKitItem i WHERE i.CostKitId = k.CostKitId), NULL, k.CreatedBy, k.ChangedBy, k.ChangedAt, k.RowRev
          FROM CostKit k WHERE k.CompanyId = @cid)
        SELECT t.kind AS "kind", t.id AS "id", t.name AS "name", t.Description AS "description", t.DivisionId AS "divisionId", d.DivisionName AS "divisionName",
               t.CsiCode AS "csiCode", t.CodeTitle AS "codeTitle", t.area AS "area", t.IsActive AS "isActive", t.isdefault AS "isDefault",
               t.lines AS "lines", t.used AS "used", t.ChangedAt AS "changedAt", t.RowRev AS "rowRev",
               (SELECT u.GivenName || ' ' || u.FamilyName FROM AppUser u WHERE u.UserId = t.CreatedBy) AS "author",
               (SELECT u.GivenName || ' ' || u.FamilyName FROM AppUser u WHERE u.UserId = t.ChangedBy) AS "changedByName"
        FROM t LEFT JOIN Division d ON d.DivisionId = t.DivisionId
        """;

    static Task<IEnumerable<dynamic>> Lines(Npgsql.NpgsqlConnection c, Npgsql.NpgsqlTransaction? t, string kind, long id) => kind switch
    {
        "trade-scope" => c.QueryAsync("""
            SELECT LineText AS "text", IsHeading AS "isHeading", Desired::text AS "desired", SkipInAdjustments AS "skipInAdjustments", Indent AS "indent"
            FROM ScopeKitLine WHERE KitId = @id ORDER BY SortKey, KitLineId
            """, new { id }, t),
        "general-scope" => c.QueryAsync("""
            SELECT SectionName AS "section", LineText AS "text", IsHeading AS "isHeading", Desired::text AS "desired", SkipInAdjustments AS "skipInAdjustments", Indent AS "indent"
            FROM RequirementLine WHERE RequirementSetId = @id ORDER BY SortKey, RequirementLineId
            """, new { id }, t),
        "clarifications" => c.QueryAsync("""
            SELECT Kind AS "kind", QualText AS "text" FROM QualificationSetLine WHERE QualificationSetId = @id ORDER BY SortOrder, QualificationSetLineId
            """, new { id }, t),
        _ => c.QueryAsync("""
            SELECT CategoryName AS "section", ItemName AS "text", CsiCode AS "csiCode", DefaultQty AS "qty", UomCode AS "uom", DefaultRate AS "rate", IsBillable AS "isBillable"
            FROM CostKitItem WHERE CostKitId = @id ORDER BY SortOrder, CostKitItemId
            """, new { id }, t),
    };

    static async Task<object> Detail(Npgsql.NpgsqlConnection c, Npgsql.NpgsqlTransaction? t, long companyId, string kind, long id)
    {
        var head = await c.QueryFirstOrDefaultAsync($"SELECT * FROM ({ListSql}) x WHERE x.\"kind\" = @kind AND x.\"id\" = @id", new { cid = companyId, kind, id }, t)
                   ?? throw ApiException.NotFound("Template");
        return new { template = head, lines = await Lines(c, t, kind, id) };
    }

    /// <summary>Project versions still reading a general scope template get their own copy first, so editing or deleting
    /// the template never changes a project (the original copies the checklist into the bid the same way).</summary>
    static async Task DetachVersions(Work w, long setId)
    {
        var versions = (await w.Query<long>("SELECT VersionId FROM ProjectVersion WHERE RequirementSetId = @setId ORDER BY VersionId", new { setId })).ToList();
        foreach (var v in versions) await ScopeExtrasEndpoints.OwnSet(w, v);
    }

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/admin/template-library", async (HttpContext ctx, Db db) =>
        {
            var me = ctx.Me(); me.RequireAdmin();
            await using var c = await db.Open();
            return new
            {
                items = await c.QueryAsync(ListSql + " ORDER BY lower(t.name)", new { cid = me.CompanyId }),
                divisions = await c.QueryAsync("SELECT DivisionId AS \"divisionId\", DivisionName AS \"divisionName\", ShortCode AS \"shortCode\" FROM Division WHERE CompanyId = @cid ORDER BY DivisionName", new { cid = me.CompanyId }),
            };
        });

        api.MapGet("/admin/template-library/{kind}/{id:long}", async (string kind, long id, HttpContext ctx, Db db) =>
        {
            var me = ctx.Me(); me.RequireAdmin(); Meta(kind);
            await using var c = await db.Open();
            return await Detail(c, null, me.CompanyId, kind, id);
        });

        api.MapPost("/admin/template-library/{kind}", async (string kind, TemplateIn body, HttpContext ctx) =>
        {
            await using var w = await Work.Begin(ctx);
            w.User.RequireAdmin();
            var m = Meta(kind);
            var id = await Create(w, kind, body);
            if (body.CopyFromId is long src)      // "Copy" on the list: same lines, new name
            {
                await Owned(w, kind, src);
                await WriteLines(w, kind, id, (await Lines(w.C, w.T, kind, src)).Select(ToLineIn).ToList());
            }
            else if (body.Lines is { Count: > 0 }) await WriteLines(w, kind, id, body.Lines);
            await Audit(w, "template.create", kind, id, new { body.Name, copiedFrom = body.CopyFromId });
            await w.Commit();
            return Results.Ok(await Detail(w.C, null, w.User.CompanyId, kind, id));
        });

        api.MapPut("/admin/template-library/{kind}/{id:long}", async (string kind, long id, TemplateIn body, HttpContext ctx) =>
        {
            await using var w = await Work.Begin(ctx);
            w.User.RequireAdmin();
            var m = Meta(kind);
            await Owned(w, kind, id);
            var cur = await w.One<(int rev, string? who)>($"SELECT t.RowRev, (SELECT u.GivenName || ' ' || u.FamilyName FROM AppUser u WHERE u.UserId = t.ChangedBy) FROM {m.table} t WHERE t.{m.id} = @id", new { id });
            if (body.RowRev is int rr && rr != cur.rev) throw ApiException.Clash(cur.who ?? "Someone");
            await Header(w, kind, id, body, creating: false);
            if (body.Lines is not null)
            {
                if (kind == "general-scope") await DetachVersions(w, id);
                await WriteLines(w, kind, id, body.Lines);
            }
            await w.Exec($"UPDATE {m.table} SET ChangedAt = now(), ChangedBy = @u, RowRev = RowRev + 1 WHERE {m.id} = @id", new { id, u = w.User.UserId });
            await Audit(w, "template.update", kind, id, new { body.Name, lines = body.Lines?.Count });
            await w.Commit();
            return Results.Ok(await Detail(w.C, null, w.User.CompanyId, kind, id));
        });

        api.MapDelete("/admin/template-library/{kind}/{id:long}", async (string kind, long id, HttpContext ctx) =>
        {
            await using var w = await Work.Begin(ctx);
            w.User.RequireAdmin();
            var m = Meta(kind);
            await Owned(w, kind, id);
            if (kind == "general-scope")
            {
                await DetachVersions(w, id);
                var wasDefault = await w.Scalar<bool>("SELECT IsDefault FROM RequirementSet WHERE RequirementSetId = @id", new { id });
                await w.Exec("DELETE FROM RequirementSet WHERE RequirementSetId = @id", new { id });
                if (wasDefault)    // the next oldest becomes the one new projects start from
                    await w.Exec("UPDATE RequirementSet SET IsDefault = true WHERE RequirementSetId = (SELECT min(RequirementSetId) FROM RequirementSet WHERE CompanyId = @cid AND IsTemplate)", new { cid = w.User.CompanyId });
            }
            else await w.Exec($"DELETE FROM {m.table} WHERE {m.id} = @id", new { id });
            await Audit(w, "template.delete", kind, id);
            await w.Commit();
            return Results.NoContent();
        });
    }

    static LineIn ToLineIn(dynamic l)
    {
        var d = (IDictionary<string, object?>)l;
        object? g(string k) => d.TryGetValue(k, out var v) ? v : null;
        return new LineIn(g("section") as string, g("text") as string, g("isHeading") as bool?, g("desired") as string, g("skipInAdjustments") as bool?,
                          g("indent") is short s ? s : null, g("kind") as string, g("csiCode") as string, g("qty") as decimal?, g("uom") as string, g("rate") as decimal?, g("isBillable") as bool?);
    }

    static async Task Owned(Work w, string kind, long id)
    {
        var m = Meta(kind);
        if (await w.Scalar<long?>($"SELECT {m.id} FROM {m.table} WHERE {m.id} = @id AND CompanyId = @cid AND {m.where}", new { id, cid = w.User.CompanyId }) is null)
            throw ApiException.NotFound("Template");
    }

    static Task Audit(Work w, string verb, string kind, long id, object? after = null) =>
        w.C.ExecuteAsync("INSERT INTO ActivityEvent (UserId, Verb, SubjectType, SubjectKey, AfterState) VALUES (@u, @verb, @st, @sk, @a::jsonb)",
            new { u = w.User.UserId, verb, st = kind, sk = id.ToString(), a = after is null ? null : Jsonb.Text(after) }, w.T);

    static async Task<long> Create(Work w, string kind, TemplateIn body)
    {
        var name = await CheckName(w, kind, body.Name, 0);
        var p = new { cid = w.User.CompanyId, u = w.User.UserId, name };
        var id = kind switch
        {
            "trade-scope" => await w.Scalar<long>("INSERT INTO ScopeKit (CompanyId, KitName, CreatedBy, ChangedBy) VALUES (@cid, @name, @u, @u) RETURNING KitId", p),
            "general-scope" => await w.Scalar<long>("INSERT INTO RequirementSet (CompanyId, SetName, IsTemplate, CreatedBy, ChangedBy) VALUES (@cid, @name, true, @u, @u) RETURNING RequirementSetId", p),
            "clarifications" => await w.Scalar<long>("INSERT INTO QualificationSet (CompanyId, SetName, CreatedBy, ChangedBy) VALUES (@cid, @name, @u, @u) RETURNING QualificationSetId", p),
            _ => await w.Scalar<long>("INSERT INTO CostKit (CompanyId, KitName, Area, CreatedBy, ChangedBy) VALUES (@cid, @name, 'genreq', @u, @u) RETURNING CostKitId", p),
        };
        await Header(w, kind, id, body, creating: true);
        // a company's first general scope template is the one new projects start from
        if (kind == "general-scope")
            await w.Exec("UPDATE RequirementSet SET IsDefault = true WHERE RequirementSetId = @id AND NOT EXISTS (SELECT 1 FROM RequirementSet x WHERE x.CompanyId = @cid AND x.IsTemplate AND x.IsDefault AND x.RequirementSetId <> @id)", new { id, cid = w.User.CompanyId });
        return id;
    }

    static async Task Header(Work w, string kind, long id, TemplateIn body, bool creating)
    {
        var m = Meta(kind); var cid = w.User.CompanyId;
        var name = body.Name?.Trim();
        if (!creating && name is not null)
        {
            name = await CheckName(w, kind, name, id);
            await w.Exec($"UPDATE {m.table} SET {m.name} = @name WHERE {m.id} = @id", new { name, id });
        }
        if (body.Description is not null) await w.Exec($"UPDATE {m.table} SET Description = nullif(trim(@d), '') WHERE {m.id} = @id", new { d = body.Description, id });
        if (body.DivisionId is long div)
        {
            if (div == 0) await w.Exec($"UPDATE {m.table} SET DivisionId = NULL WHERE {m.id} = @id", new { id });
            else
            {
                if (!await w.Scalar<bool>("SELECT EXISTS (SELECT 1 FROM Division WHERE DivisionId = @div AND CompanyId = @cid)", new { div, cid })) throw ApiException.Bad("Unknown business unit.");
                await w.Exec($"UPDATE {m.table} SET DivisionId = @div WHERE {m.id} = @id", new { div, id });
            }
        }
        switch (kind)
        {
            case "trade-scope":
                if (creating || body.CsiCode is not null)
                {
                    var code = TradeEndpoints.NormaliseCsi(body.CsiCode) ?? throw ApiException.Bad("A CSI code like '08 44 00' is required for a trade scope template.");
                    var codeId = await w.Scalar<long?>("""
                        SELECT w.CodeId FROM WorkCode w JOIN CodeGroup g ON g.GroupId = w.GroupId JOIN CodeEdition e ON e.EditionId = g.EditionId
                        WHERE w.CsiCode = @code ORDER BY e.IsCurrent DESC LIMIT 1
                        """, new { code }) ?? throw ApiException.Bad($"Unknown CSI code \"{body.CsiCode}\".");
                    await w.Exec("UPDATE ScopeKit SET CodeId = @codeId WHERE KitId = @id", new { codeId, id });
                }
                if (body.IsActive is bool on) await w.Exec("UPDATE ScopeKit SET IsActive = @on WHERE KitId = @id", new { on, id });
                break;
            case "clarifications":
                if (body.IsActive is bool on2) await w.Exec("UPDATE QualificationSet SET IsActive = @on2 WHERE QualificationSetId = @id", new { on2, id });
                break;
            case "general-scope":
                if (body.IsDefault == true)
                {
                    await w.Exec("UPDATE RequirementSet SET IsDefault = false WHERE CompanyId = @cid AND IsTemplate AND RequirementSetId <> @id", new { cid, id });
                    await w.Exec("UPDATE RequirementSet SET IsDefault = true WHERE RequirementSetId = @id", new { id });
                }
                break;
            case "expenses":
                if (creating || body.Area is not null)
                {
                    var area = body.Area switch { "genreq" or "General Requirements" => "genreq", "precon" or "Precon Dept" => "precon", _ => throw ApiException.Bad("Bid section is required: Project overheads (general requirements) or Precon services.") };
                    await w.Exec("UPDATE CostKit SET Area = @area::CostArea WHERE CostKitId = @id", new { area, id });
                }
                if (body.IsDefault is bool d2) await w.Exec("UPDATE CostKit SET IsDefault = @d2 WHERE CostKitId = @id", new { d2, id });
                break;
        }
    }

    static async Task<string> CheckName(Work w, string kind, string? raw, long id)
    {
        var m = Meta(kind); var name = raw?.Trim();
        if (string.IsNullOrWhiteSpace(name)) throw ApiException.Bad("Template name is required.");
        if (name.Length > 200) throw ApiException.Bad("Template names can be at most 200 characters.");
        if (await w.Scalar<bool>($"SELECT EXISTS (SELECT 1 FROM {m.table} WHERE CompanyId = @cid AND {m.where} AND lower({m.name}) = lower(@name) AND {m.id} <> @id)", new { cid = w.User.CompanyId, name, id }))
            throw new ApiException(409, $"Your company already has a {Label(kind)} template called \"{name}\". Pick another name.", "duplicate");
        return name;
    }

    static string Label(string kind) => kind switch { "trade-scope" => "trade scope", "general-scope" => "general scope", "clarifications" => "clarifications", _ => "expense" };

    /// <summary>Replaces every line of the template, in the order given.</summary>
    static async Task WriteLines(Work w, string kind, long id, List<LineIn> lines)
    {
        if (lines.Count > MaxLines) throw ApiException.Bad($"A template can have at most {MaxLines:N0} lines.");
        var rows = lines.Select((l, i) => (l, i)).Where(x => !string.IsNullOrWhiteSpace(x.l.Text)).ToList();   // blank rows are dropped, like the original
        foreach (var (l, i) in rows)
        {
            if (l.Text!.Length > 4000) throw ApiException.Bad($"Line {i + 1} is longer than 4,000 characters.");
            if (l.Desired is { Length: > 0 } d && !Desired.Contains(d)) throw ApiException.Bad($"Line {i + 1}: desired scope must be Included, Excluded, Price or Text.");
            if (l.Indent is < 0 or > 6) throw ApiException.Bad($"Line {i + 1}: indent must be between 0 and 6.");
            if (l.Qty is < 0 or > 1_000_000_000 || l.Rate is < -1_000_000_000 or > 1_000_000_000) throw ApiException.Bad($"Line {i + 1}: the quantity or rate is out of range.");
        }
        var m = Meta(kind); var n = 0;
        switch (kind)
        {
            case "trade-scope":
                await w.Exec("DELETE FROM ScopeKitLine WHERE KitId = @id", new { id });
                foreach (var (l, _) in rows)
                    await w.Exec("""
                        INSERT INTO ScopeKitLine (KitId, SortKey, IsHeading, LineText, Desired, SkipInAdjustments, Indent)
                        VALUES (@id, @k, @h, @t, CASE WHEN @h THEN NULL ELSE nullif(@d, '')::DesiredKind END, @s, @ind)
                        """, new { id, k = ++n * 10m, h = l.IsHeading ?? false, t = l.Text!.Trim(), d = l.Desired, s = l.SkipInAdjustments ?? false, ind = (short)(l.Indent ?? 0) });
                break;
            case "general-scope":
                await w.Exec("DELETE FROM RequirementLine WHERE RequirementSetId = @id", new { id });
                foreach (var (l, _) in rows)
                    await w.Exec("""
                        INSERT INTO RequirementLine (RequirementSetId, SortKey, SectionName, IsHeading, LineText, Desired, SkipInAdjustments, Indent)
                        VALUES (@id, @k, nullif(trim(@sec), ''), @h, @t, CASE WHEN @h THEN NULL ELSE nullif(@d, '')::DesiredKind END, @s, @ind)
                        """, new { id, k = ++n * 10m, sec = l.Section, h = l.IsHeading ?? false, t = l.Text!.Trim(), d = l.Desired, s = l.SkipInAdjustments ?? false, ind = (short)(l.Indent ?? 0) });
                break;
            case "clarifications":
                await w.Exec("DELETE FROM QualificationSetLine WHERE QualificationSetId = @id", new { id });
                foreach (var (l, i) in rows)
                {
                    var k = string.IsNullOrWhiteSpace(l.Kind) ? "qualification" : l.Kind.Trim().ToLowerInvariant();
                    if (!QualKinds.Contains(k)) throw ApiException.Bad($"Line {i + 1}: type must be Assumption, Exclusion or Qualification.");
                    await w.Exec("INSERT INTO QualificationSetLine (QualificationSetId, Kind, SortOrder, QualText) VALUES (@id, @k, @o, @t)", new { id, k, o = ++n, t = l.Text!.Trim() });
                }
                break;
            default:
                await w.Exec("DELETE FROM CostKitItem WHERE CostKitId = @id", new { id });
                var canon = (await w.Query<string>("SELECT UomCode FROM UnitOfMeasure")).ToDictionary(x => x, StringComparer.OrdinalIgnoreCase);
                foreach (var (l, i) in rows)
                {
                    string? uom = string.IsNullOrWhiteSpace(l.Uom) ? null : canon.TryGetValue(l.Uom.Trim(), out var u) ? u : throw ApiException.Bad($"Line {i + 1}: unknown unit \"{l.Uom}\".");
                    await w.Exec("""
                        INSERT INTO CostKitItem (CostKitId, CategoryName, ItemName, DefaultQty, UomCode, DefaultRate, SortOrder, CsiCode, IsBillable)
                        VALUES (@id, coalesce(nullif(trim(@cat), ''), 'General'), @t, @q, @uom, @r, @o, nullif(trim(@csi), ''), @b)
                        """, new { id, cat = l.Section, t = l.Text!.Trim(), q = l.Qty, uom, r = l.Rate, o = ++n, csi = TradeEndpoints.NormaliseCsi(l.CsiCode), b = l.IsBillable ?? true });
                }
                break;
        }
    }
}
