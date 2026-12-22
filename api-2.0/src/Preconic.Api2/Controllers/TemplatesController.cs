using Microsoft.AspNetCore.Mvc;
using Dapper;
using Preconic.Infrastructure;
using Preconic.Models;
using Preconic.Services;

namespace Preconic.Controllers;

/// <summary>
/// Template library (was: Templates — Trade Scope, General Scope, Clarifications, Expenses). Each company keeps its
/// own;
/// another company never sees them. Administrators create, edit, copy and delete them; projects start from or apply
/// them.
///   trade-scope    → ScopeKit / ScopeKitLine                 (CSI code required, like BidTradeTemplates)
///   general-scope  → RequirementSet (IsTemplate) / RequirementLine (BidQuoteChecklists)
///   clarifications → QualificationSet / QualificationSetLine (ClarificationTemplates)
/// expenses       → CostKit / CostKitItem                   (ExpenseTemplates; bid section Project overheads or Precon
/// services)
/// The editor saves the header and the whole list of lines in one call (like the original's Save), checked with RowRev.
/// </summary>
[Tags("Template library")]
public sealed class TemplatesController(Db db) : ApiControllerBase
{
    [HttpGet("admin/template-library")]
    public async Task<IActionResult> GetLibrary()
    {
        var me = HttpContext.Me();
        me.RequireAdmin();
        await using var c = await db.Open();
        return Ok(new
        {
            items = await c.QueryAsync(TemplateService.ListSql + " ORDER BY lower(t.name)", new { cid = me.CompanyId }),
            divisions = await c.QueryAsync("""
                SELECT DivisionId AS "divisionId", DivisionName AS "divisionName", ShortCode AS "shortCode"
                FROM Division
                WHERE CompanyId = @cid
                ORDER BY DivisionName
                """, new { cid = me.CompanyId }),
        });
    }

    [HttpGet("admin/template-library/{kind}/{id:long}")]
    public async Task<IActionResult> GetLibraryItem(string kind, long id)
    {
        var me = HttpContext.Me();
        me.RequireAdmin();
        TemplateService.Meta(kind);
        await using var c = await db.Open();
        return Reply(await TemplateService.Detail(c, null, me.CompanyId, kind, id));
    }

    [HttpPost("admin/template-library/{kind}")]
    public async Task<IActionResult> AddLibraryItem(string kind, [FromBody] TemplateIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        w.User.RequireAdmin();
        var m = TemplateService.Meta(kind);
        var id = await TemplateService.Create(w, kind, body);
        if (body.CopyFromId is long src)      // "Copy" on the list: same lines, new name
        {
            await TemplateService.Owned(w, kind, src);
            await TemplateService.WriteLines(
                w,
                kind,
                id,
                (await TemplateService.Lines(w.C, w.T, kind, src)).Select(TemplateService.ToLineIn).ToList());
        }
        else if (body.Lines is { Count: > 0 })
        {
            await TemplateService.WriteLines(w, kind, id, body.Lines);
        }
        await TemplateService.Audit(w, "template.create", kind, id, new { body.Name, copiedFrom = body.CopyFromId });
        await w.Commit();
        return Ok(await TemplateService.Detail(w.C, null, w.User.CompanyId, kind, id));
    }

    [HttpPut("admin/template-library/{kind}/{id:long}")]
    public async Task<IActionResult> SaveLibraryItem(string kind, long id, [FromBody] TemplateIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        w.User.RequireAdmin();
        var m = TemplateService.Meta(kind);
        await TemplateService.Owned(w, kind, id);
        var cur = await w.One<(int rev, string? who)>($"""
            SELECT t.RowRev, (SELECT u.GivenName || ' ' || u.FamilyName FROM AppUser u WHERE u.UserId = t.ChangedBy)
            FROM {m.table} t
            WHERE t.{m.id} = @id
            """, new { id });
        if (body.RowRev is int rr && rr != cur.rev)
        {
            throw ApiException.Clash(cur.who ?? "Someone");
        }
        await TemplateService.Header(w, kind, id, body, creating: false);
        if (body.Lines is not null)
        {
            if (kind == "general-scope")
            {
                await TemplateService.DetachVersions(w, id);
            }
            await TemplateService.WriteLines(w, kind, id, body.Lines);
        }
        await w.Exec($"""
            UPDATE {m.table}
            SET ChangedAt = now(), ChangedBy = @u, RowRev = RowRev + 1
            WHERE {m.id} = @id
            """, new { id, u = w.User.UserId });
        await TemplateService.Audit(w, "template.update", kind, id, new { body.Name, lines = body.Lines?.Count });
        await w.Commit();
        return Ok(await TemplateService.Detail(w.C, null, w.User.CompanyId, kind, id));
    }

    [HttpDelete("admin/template-library/{kind}/{id:long}")]
    public async Task<IActionResult> DeleteLibraryItem(string kind, long id)
    {
        await using var w = await Work.Begin(HttpContext);
        w.User.RequireAdmin();
        var m = TemplateService.Meta(kind);
        await TemplateService.Owned(w, kind, id);
        if (kind == "general-scope")
        {
            await TemplateService.DetachVersions(w, id);
            var wasDefault = await w.Scalar<bool>("""
                SELECT IsDefault
                FROM RequirementSet
                WHERE RequirementSetId = @id
                """, new { id });
            await w.Exec("DELETE FROM RequirementSet WHERE RequirementSetId = @id", new { id });
            if (wasDefault)
            {
                await w.Exec("""
                    UPDATE RequirementSet
                    SET IsDefault = true
                    WHERE RequirementSetId = (SELECT min(RequirementSetId) FROM RequirementSet
                        WHERE CompanyId = @cid AND IsTemplate)
                    """, new { cid = w.User.CompanyId });
            }
        }
        else
        {
            await w.Exec($"DELETE FROM {m.table} WHERE {m.id} = @id", new { id });
        }
        await TemplateService.Audit(w, "template.delete", kind, id);
        await w.Commit();
        return NoContent();
    }
}
