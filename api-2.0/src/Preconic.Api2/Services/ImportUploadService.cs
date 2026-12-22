using System.Diagnostics;
using Dapper;
using Preconic.Import;
using Preconic.Infrastructure;
using Preconic.Models;

namespace Preconic.Services;

/// <summary>Queries and helpers shared by the import endpoints and other parts of the API.</summary>
public static class ImportUploadService
{
    internal static async Task<IResult> Check(HttpContext ctx, Storage st, long? versionId)
    {
        var me = ctx.Me();
        me.Require("import.run");
        if (!ctx.Request.HasFormContentType)
        {
            throw ApiException.Bad("Upload the workbook as a file.");
        }
        var form = await ctx.Request.ReadFormAsync();
        var file = form.Files.GetFile("file")
            ?? form.Files.FirstOrDefault() ?? throw ApiException.Bad("Choose the filled template (.xlsx).");
        if (!file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            throw ApiException.Bad("Only .xlsx workbooks can be imported. In Excel, use Save As → Excel Workbook.");
        }

        await using var w = await Work.Begin(ctx);
        if (versionId is long vid)
        {
            await Access.Version(w, vid);
        }
        var token = Guid.NewGuid();
        var (rel, size) = await st.Save(file, "imports", $"{token}.xlsx");
        var sw = Stopwatch.StartNew();
        ImportModel m;
        await using (var f = st.Open(rel))
        {
            m = Template.Read(f, tradesOnly: versionId is not null);
        }

        // database checks: project number free, state code, existing trades (for "into version")
        if (versionId is null)
        {
            if (m.P("Project number") is string no && await w.Scalar<bool>("""
                SELECT EXISTS (SELECT 1 FROM Project WHERE ProjectNo = @no AND CompanyId = @cid)
                """, new { no, cid = me.CompanyId }))
            {
                m.Issues.Add(new(
                    "Project",
                    null,
                    "Project number",
                    "error",
                    $"Project number {no} is already used. Leave it blank to auto-number."));
            }
            if (m.P("State") is string state && state.Length == 2 && !await w.Scalar<bool>("""
                SELECT EXISTS (SELECT 1 FROM UsState WHERE StateCode = upper(@state))
                """, new { state }))
            {
                m.Issues.Add(new("Project", null, "State", "error", $"'{state}' is not a US state code."));
            }
            foreach (var k in new[] { "Estimator", "Project manager" })
            {
                if (m.P(k) is string who && !await w.Scalar<bool>("""
                    SELECT EXISTS (SELECT 1 FROM AppUser WHERE CompanyId = @cid AND (LoginEmail = @who::citext OR split_part(LoginEmail::text,
                           '@',
                             1) = lower(split_part(@who, '@',
                               1)) OR lower(GivenName || ' ' || FamilyName) = lower(@who)))
                    """, new { who, cid = me.CompanyId }))
                {
                    m.Issues.Add(new(
                        "Project",
                        null,
                        k,
                        "warning",
                        $"{who} is not a PreconicAI user; {k.ToLowerInvariant()} will be left empty."));
                }
            }
        }
        var kits = (await w.Query<string>("""
            SELECT lower(KitName)
            FROM ScopeKit
            WHERE IsActive AND CompanyId = @cid
            """, new { cid = me.CompanyId })).ToHashSet();
        foreach (var t in m.Trades.Where(t => t.Kit is not null && !kits.Contains(t.Kit.ToLowerInvariant())))
        {
            m.Issues.Add(new(
                "Trades",
                t.Row,
                "Scope kit",
                "warning",
                $"Scope kit '{t.Kit}' was not found; the trade starts without kit lines."));
        }
        var existing = versionId is long v2
            ? (await w.Query<string>("""
                SELECT CsiCode
                FROM Trade
                WHERE VersionId = @v2 AND ArchivedAt IS NULL
                """, new { v2 })).ToHashSet() : [];
        var names = m.Bidders.Select(b => b.Partner.ToLowerInvariant()).Distinct().ToArray();
        var known = (await w.Query<string>("""
            SELECT lower(CompanyName)
            FROM TradePartner
            WHERE CompanyId = @cid AND lower(CompanyName) = ANY(@names)
            """, new { names, cid = me.CompanyId })).ToHashSet();

        var bidders = m.Bidders.GroupBy(b => b.Code).ToDictionary(g => g.Key, g => g.Count());
        var ok = m.ErrorCount == 0;
        var counts = m.Counts();
        var batchId = await w.Scalar<long>(
            """
            INSERT INTO ImportBatch (PublicKey, FileName, Mode, TargetVersionId, Status, RowCounts, StartedBy)
            VALUES (@token, @fn, @mode, @versionId, @status, @counts::jsonb, @u) RETURNING BatchId
            """,
            new
            {
                token,
                fn = file.FileName,
                mode = versionId is null ? "newproject" : "tradesintoversion",
                versionId,
                status = ok ? "checked" : "failed",
                counts = Jsonb.Text(counts),
                u = me.UserId,
            });
        foreach (var i in m.Issues.Take(2000))
        {
            await w.Exec("""
                INSERT INTO ImportIssue (BatchId, SheetName, RowNo, ColumnName, Severity, Message)
                VALUES (@batchId, @Sheet, @Row, @Column, @Severity, @Message)
                """,
                new { batchId, i.Sheet, i.Row, i.Column, i.Severity, i.Message });
        }
        await w.Commit();

        return Results.Ok(new
        {
            token, ok, fileName = file.FileName, bytes = size, ms = sw.ElapsedMilliseconds, counts,
            issues = m.Issues.OrderBy(i => i.Severity == "error" ? 0 : 1).Take(500)
                     .Select(i => new
                     {
                         sheet = i.Sheet,
                         row = i.Row,
                         column = i.Column,
                         severity = i.Severity,
                         message = i.Message,
                     }),
            errors = m.ErrorCount, warnings = m.Issues.Count - m.ErrorCount,
            project = new
            {
                name = m.P("Project name") ?? "(trades only)",
                number = m.P("Project number"),
                client = m.P("Client"),
            },
            trades = m.Trades.Take(1000).Select(t => new
            {
                code = t.Code,
                title = t.Title,
                budget = t.Budget,
                bidders = bidders.GetValueOrDefault(t.Code),
                match = existing.Contains(t.Code) ? "Update" : "New",
            }),
            partners = new { matched = known.Count, created = names.Length - known.Count },
        });
    }
}
