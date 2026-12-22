using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Dapper;
using Preconic.Import;
using Preconic.Infrastructure;
using Preconic.Models;
using Preconic.Services;

namespace Preconic.Controllers;

/// <summary>Excel template import: upload → check (nothing is written except the batch record) → create in one
/// transaction.</summary>
[Tags("Excel import")]
public sealed class ImportController(IWebHostEnvironment env, Storage st, Db db) : ApiControllerBase
{
    [AllowAnonymous]
    [HttpGet("template.xlsx")]
    public IActionResult DownloadImportTemplate()
    {
        var path = Path.Combine(env.ContentRootPath, "Assets", "PreconicAI-Project-Import-Template.xlsx");
        if (!global::System.IO.File.Exists(path))
        {
            path = Path.Combine(AppContext.BaseDirectory, "Assets", "PreconicAI-Project-Import-Template.xlsx");
        }
        return PhysicalFile(
            path,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "PreconicAI-Project-Import-Template.xlsx");
    }

    [HttpPost("imports/check")]
    public async Task<IActionResult> CheckImport()
    {
        return Reply(await ImportUploadService.Check(HttpContext, st, null));
    }

    [HttpPost("versions/{id:long}/imports/check")]
    public async Task<IActionResult> CheckVersionImport(long id)
    {
        return Reply(await ImportUploadService.Check(HttpContext, st, id));
    }

    [HttpPost("imports/{token:guid}/create")]
    public async Task<IActionResult> CreateFromImport(Guid token)
    {
        HttpContext.Me().Require("import.run");
        var sw = Stopwatch.StartNew();
        await using var w = await Work.Begin(HttpContext);
        var b = await w.One<(long id, string mode, long? vid, string status, long? by)>(
            """
            SELECT BatchId, Mode, TargetVersionId, Status, StartedBy
            FROM ImportBatch
            WHERE PublicKey = @token FOR UPDATE
            """, new { token });
        if (b.id == 0)
        {
            throw ApiException.NotFound("Import");
        }
        if (b.by != w.User.UserId)
        {
            throw ApiException.Forbidden("Only the person who uploaded this workbook can create from it.");
        }
        if (b.status == "created")
        {
            throw new ApiException(409, "This workbook was already imported.", "duplicate");
        }
        if (b.status != "checked")
        {
            throw ApiException.Bad("Fix the problems in the workbook and upload it again.");
        }
        ImportModel m;
        await using (var f = st.Open($"imports/{token}.xlsx"))
        {
            m = Template.Read(f, tradesOnly: b.mode == "tradesintoversion");
        }
        if (m.ErrorCount > 0)
        {
            throw ApiException.Bad("The workbook has problems. Upload it again to see them.");
        }

        ImportService.Result r;
        if (b.mode == "newproject")
        {
            r = await ImportService.CreateProject(w, m);
        }
        else
        {
            var s = await Access.Version(w, b.vid!.Value);
            r = await ImportService.IntoVersion(w, s.VersionId, m);
        }
        await w.Exec("""
            UPDATE ImportBatch
            SET Status = 'created', TargetProjectId = @p, TargetVersionId = @v, FinishedAt = now()
            WHERE BatchId = @id
            """,
            new { p = r.ProjectId, v = r.VersionId, id = b.id });
        await w.Log(r.ProjectId, r.VersionId, b.mode == "newproject"
            ? "import.create"
            : "import.trades", "import", b.id,
            after: new { r.TradesAdded, r.TradesUpdated, r.BidsAdded, r.PartnersAdded, ms = sw.ElapsedMilliseconds });
        await w.Commit();
        return Ok(new
        {
            r.ProjectId,
            r.ProjectNo,
            r.VersionId,
            r.VersionNo,
            r.TradesAdded,
            r.TradesUpdated,
            r.BidsAdded,
            r.PartnersAdded,
            ms = sw.ElapsedMilliseconds,
        });
    }

    [HttpGet("imports/{token:guid}")]
    public async Task<IActionResult> GetImport(Guid token)
    {
        await using var c = await db.Open();
        var b = await c.QueryFirstOrDefaultAsync("""
            SELECT BatchId AS "batchId", FileName AS "fileName", Mode AS "mode", Status AS "status",
              RowCounts::text AS "rowCounts", StartedAt AS "startedAt", FinishedAt AS "finishedAt",
              TargetProjectId AS "targetProjectId"
            FROM ImportBatch
            WHERE PublicKey = @token AND StartedBy = @u
            """,
            new { token, u = HttpContext.Me().UserId }) ?? throw ApiException.NotFound("Import");
        return Reply(b);
    }
}
