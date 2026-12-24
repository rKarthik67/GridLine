using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using ClosedXML.Excel;
using Dapper;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using Preconic.Export;
using Preconic.Infrastructure;
using Preconic.Models;
using Preconic.Services;

namespace Preconic.Controllers;

/// <summary>Every export the pages offer. Each one is built from the saved data and recorded in ExportRun.</summary>
[Tags("Exports")]
public sealed class ExportsController(Storage st, ILoggerFactory lf) : ApiControllerBase
{
    [HttpGet("exports/{kind}")]
    public async Task<IActionResult> GetExport(string kind, [FromQuery] long? versionId, [FromQuery] long? tradeId)
    {
        if (!ExportService.Kinds.Contains(kind))
        {
            throw ApiException.NotFound($"Export '{kind}'");
        }
        HttpContext.Me().Require("export.run");
        var sw = Stopwatch.StartNew();
        await using var w = await Work.Begin(HttpContext);
        Scope? s = null;
        if (kind != "portfolio.xlsx")
        {
            if (tradeId is long tid) { s = await Access.Trade(w, tid, "viewer");
            versionId = s.VersionId; }
            else if (versionId is long vid)
            {
                s = await Access.Version(w, vid, "viewer");
            }
            else
            {
                throw ApiException.Bad("versionId is required.");
            }
            if (kind is "scope-match.xlsx" or "trade-bids.xlsx" or "trade-scope-sheet.xlsx" or "trade-package.pdf"
                && tradeId is null)
            {
                throw ApiException.Bad("tradeId is required.");
            }
        }
        var head = s is null ? null : await w.One<HeadRow>("""
            SELECT p.ProjectNo, p.ProjectName, p.ClientName, p.City, p.StateCode, v.VersionNo,
              coalesce(v.VersionLabel, 'Version ' || v.VersionNo) AS VersionLabel, v.GrossArea
            FROM ProjectVersion v JOIN Project p ON p.ProjectId = v.ProjectId WHERE v.VersionId = @vid
            """, new { vid = s.VersionId });
        byte[] bytes;
        string name;
        switch (kind)
        {
            case "portfolio.xlsx": (bytes, name) = (await ExportService.Portfolio(w), "PreconicAI portfolio "
                + $"{DateTime.Today:yyyy-MM-dd}.xlsx");
            break;
            case "bid-board.xlsx": (bytes, name) = (await ExportService.TradeSummaryXlsx(
                w, s!.VersionId, head!), $"{head!.ProjectNo} v{head.VersionNo} bid board.xlsx");
            break;
            // the bid board laid out like the screen (tiles, colours, roll-up rows, totals bar)
            case "bid-board-view.xlsx": (bytes, name) = (await BidBoardSheet.Xlsx(
                w, s!.VersionId, head!), $"{head!.ProjectNo} v{head.VersionNo} bid board.xlsx");
            break;
            case "bid-quotes.pdf": (bytes, name) = (await ExportService.TradeQuotesPdf(
                w, s!.VersionId, head!), $"{head!.ProjectNo} v{head.VersionNo} bid quotes.pdf");
            break;
            // scope match → Export, like the original's Trade Scope Sheet / Trade Bids Excel / Trade Package PDF
            case "scope-match.xlsx" or "trade-bids.xlsx": { var pk = await TradeExports.Load(w, tradeId!.Value);
            (bytes, name) = (TradeExports.BidsXlsx(pk), $"{pk.Title} Bids.xlsx");
            break; }
            case "trade-scope-sheet.xlsx": { var pk = await TradeExports.Load(w, tradeId!.Value);
            (bytes, name) = (TradeExports.ScopeSheetXlsx(pk), $"{pk.Title} Scope Sheet.xlsx");
            break; }
            case "trade-package.pdf":
            {
                var pk = await TradeExports.Load(w, tradeId!.Value);
                var files = (await w.Query<string>("""
                    SELECT d.StoragePath FROM Document d
                    WHERE (d.TradeId = @t OR d.BidId IN (SELECT BidId FROM Bid WHERE TradeId = @t)) AND d.ForExport
                      AND lower(d.FileName) LIKE '%.pdf'
                    ORDER BY d.SortOrder NULLS LAST, d.UploadedAt, d.DocumentId
                    """, new { t = tradeId })).Select(st.PathFor).Where(global::System.IO.File.Exists).ToList();
                (bytes, name) = (TradeExports.PackagePdf(
                    pk, files, lf.CreateLogger("Preconic.Export")), $"{pk.Title} Trade Package.pdf");
                break;
            }
            case "price-roll-up.xlsx": (bytes, name) = (await ExportService.SummaryXlsx(
                w, s!.VersionId, head!), $"{head!.ProjectNo} v{head.VersionNo} price roll-up.xlsx");
            break;
            case "price-roll-up.pdf": (bytes, name) = (await ExportService.SummaryPdf(
                w, s!.VersionId, head!), $"{head!.ProjectNo} v{head.VersionNo} price roll-up.pdf");
            break;
            case "crew-plan.xlsx": (bytes, name) = (await ExportService.TeamXlsx(
                w, s!.ProjectId, head!), $"{head!.ProjectNo} crew plan.xlsx");
            break;
            default:
                var area = kind.StartsWith("precon") ? "precon" : "genreq";
                (bytes, name) = (await ExportService.CostsXlsx(
                    w,
                    s!.VersionId,
                    area,
                    head!), $"{head!.ProjectNo} v{head.VersionNo} {(area == "precon"
                        ? "precon services"
                        : "project overheads")}.xlsx");
                break;
        }
        await w.Exec("""
            INSERT INTO ExportRun (ProjectId, VersionId, ExportKind, FileName, ByteSize, DurationMs, RequestedBy)
            VALUES (@p, @v, @kind, @name, @size, @ms, @u)
            """,
            new
            {
                p = s?.ProjectId,
                v = s?.VersionId,
                kind,
                name,
                size = bytes.LongLength,
                ms = (int)sw.ElapsedMilliseconds,
                u = w.User.UserId,
            });
        await w.Commit();
        return File(bytes, kind.EndsWith(".pdf") ? "application/pdf" : ExportService.Xlsx, ExportService.Safe(name));
    }
}
