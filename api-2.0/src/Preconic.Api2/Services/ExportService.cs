using System.Diagnostics;
using ClosedXML.Excel;
using Dapper;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using Preconic.Export;
using Preconic.Infrastructure;
using Preconic.Models;

namespace Preconic.Services;

/// <summary>Queries and helpers shared by the exports endpoints and other parts of the API.</summary>
public static class ExportService
{
    internal const string Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    internal const string Money = "$#,##0;[Red]-$#,##0";

    internal const string Money2 = "$#,##0.00;[Red]-$#,##0.00";

    internal static readonly XLColor Brand = XLColor.FromHtml("#6A32D4"), Head = XLColor.FromHtml("#EFE9FB"), Band = XLColor.FromHtml("#FAF8FE");

    internal static readonly string BrandHex = "#6A32D4";

    public static readonly string[] Kinds =
    [
        "portfolio.xlsx", "bid-board.xlsx", "bid-board-view.xlsx", "bid-quotes.pdf", "scope-match.xlsx", "trade-bids.xlsx", "trade-scope-sheet.xlsx", "trade-package.pdf",
        "price-roll-up.xlsx", "price-roll-up.pdf", "crew-plan.xlsx", "precon-services.xlsx", "project-overheads.xlsx",
    ];

    internal static string Safe(string n) => string.Concat(n.Split(Path.GetInvalidFileNameChars()));

    internal static string Where(HeadRow h) => string.Join(
        ", ", new[] { h.City, h.StateCode }.Where(x => !string.IsNullOrEmpty(x)));

    // ------------------------------------------------------------------ Excel helpers
    internal static IXLWorksheet Sheet(XLWorkbook wb, string name, string title, HeadRow? h, int cols)
    {
        var ws = wb.Worksheets.Add(name);
        ws.Cell(1, 1).Value = title;
        ws.Cell(1, 1).Style.Font.SetBold().Font.SetFontSize(15).Font.SetFontColor(Brand);
        ws.Cell(
            2,
            1).Value = h is null
                ? $"Exported {DateTime.Now:d MMM yyyy HH:mm}"
                : $"{h.ProjectNo} · {h.ProjectName} · {h.VersionLabel}{(Where(h) is { Length: > 0 } w
                    ? " · " + w
                    : "")} · exported {DateTime.Now:d MMM yyyy HH:mm}";
        ws.Cell(2, 1).Style.Font.SetFontColor(XLColor.Gray);
        ws.Range(1, 1, 1, Math.Max(cols, 1)).Merge();
        ws.Range(2, 1, 2, Math.Max(cols, 1)).Merge();
        return ws;
    }

    internal static void Header(IXLWorksheet ws, int row, params string[] titles)
    {
        for (var i = 0; i < titles.Length; i++)
        {
            ws.Cell(row, i + 1).Value = titles[i];
        }
        var r = ws.Range(row, 1, row, titles.Length);
        r.Style.Font.SetBold().Fill.SetBackgroundColor(Head).Border.SetBottomBorder(XLBorderStyleValues.Thin).Border.SetBottomBorderColor(Brand);
        ws.SheetView.FreezeRows(row);
    }

    internal static void Set(IXLCell c, object? v, string? fmt = null)
    {
        c.Value = v switch
        {
            null => Blank.Value,
            decimal d => d,
            int i => i,
            long l => l,
            double d => d,
            DateTime dt => dt,
            DateOnly d => d.ToDateTime(TimeOnly.MinValue),
            bool b => b ? "Yes" : "",
            _ => v.ToString(),
        };
        if (fmt is not null)
        {
            c.Style.NumberFormat.Format = fmt;
        }
    }

    internal static byte[] Save(XLWorkbook wb) { foreach (var ws in wb.Worksheets)
    {
        ws.Columns().AdjustToContents(8, 60);
    }
    using var ms = new MemoryStream();
    wb.SaveAs(ms);
    return ms.ToArray(); }

    // ------------------------------------------------------------------ portfolio
    internal static async Task<byte[]> Portfolio(Work w)
    {
        var me = w.User;
        var rows = (await w.Query(
            """
            SELECT s.ProjectNo, s.ProjectName, s.Stage::text AS Stage, s.ClientName, s.ProjectType, s.City,
              s.StateCode, s.BidDueOn, s.PrimaryVersionNo,
                   s.GrossArea, s.Trades, s.TradesCarried, s.TradesTotal, s.ContractTotal
            FROM ProjectSummary s
            WHERE s.CompanyId = @cid
              AND (@all OR EXISTS (SELECT 1 FROM ProjectMember m WHERE m.ProjectId = s.ProjectId AND m.UserId = @u))
            ORDER BY s.BidDueOn NULLS LAST, s.ProjectNo
            """,
            new
            {
                all = me.IsAdmin || me.Can("project.edit") || me.Can("project.view"),
                u = me.UserId,
                cid = me.CompanyId,
            })).Cast<IDictionary<string, object?>>().ToList();
        using var wb = new XLWorkbook();
        var ws = Sheet(wb, "Portfolio", "Portfolio", null, 13);
        Header(
            ws,
            4,
            "Project no.",
            "Project",
            "Stage",
            "Client",
            "Type",
            "City",
            "State",
            "Bid due",
            "Version",
            "Gross SF",
            "Trades picked",
            "Trades total",
            "Contract total");
        var r = 5;
        foreach (var p in rows)
        {
            Set(ws.Cell(r, 1), p["projectno"]);
            Set(ws.Cell(r, 2), p["projectname"]);
            Set(ws.Cell(r, 3), p["stage"]);
            Set(ws.Cell(r, 4), p["clientname"]);
            Set(ws.Cell(r, 5), p["projecttype"]);
            Set(ws.Cell(r, 6), p["city"]);
            Set(ws.Cell(r, 7), p["statecode"]);
            Set(ws.Cell(r, 8), p["biddueon"], "d mmm yyyy");
            Set(ws.Cell(r, 9), p["primaryversionno"]);
            Set(ws.Cell(r, 10), p["grossarea"], "#,##0");
            Set(ws.Cell(r, 11), $"{p["tradescarried"]}/{p["trades"]}");
            Set(ws.Cell(r, 12), p["tradestotal"], Money);
            Set(ws.Cell(r, 13), p["contracttotal"], Money);
            r++;
        }
        ws.Range(4, 1, Math.Max(r - 1, 4), 13).SetAutoFilter();
        return Save(wb);
    }

    // ------------------------------------------------------------------ trade summary (bids side by side)
    internal static async Task<byte[]> TradeSummaryXlsx(Work w, long versionId, HeadRow h)
    {
        var trades = await TradeService.LoadTrades(w.C, w.Tx, versionId);
        var lanes = Math.Max(1, trades.Select(t => t.Bids.Count).DefaultIfEmpty(0).Max());
        using var wb = new XLWorkbook();
        var fixedCols = new[]
        {
            "CSI",
            "Trade",
            "Budget",
            "Lowest",
            "Picked value",
            "Δ budget",
            "Plug",
            "Adjustment",
            "Picked bidder",
            "Client note",
            "Team note",
        };
        var ws = Sheet(wb, "Bid board", "Bid board", h, fixedCols.Length + lanes * 2);
        var titles = fixedCols.ToList();
        for (var i = 0; i < lanes; i++) { titles.Add($"Bidder {(char)('A' + i % 26)}");
        titles.Add($"Total {(char)('A' + i % 26)}"); }
        Header(ws, 4, titles.ToArray());
        var r = 5;
        foreach (var t in trades)
        {
            Set(ws.Cell(r, 1), t.CsiCode);
            Set(ws.Cell(r, 2), t.TradeName);
            Set(ws.Cell(r, 3), t.BudgetValue, Money);
            Set(ws.Cell(r, 4), t.LowestValue, Money);
            Set(ws.Cell(r, 5), t.CarriedValue, Money);
            Set(ws.Cell(r, 6), t.BudgetDelta, Money);
            Set(ws.Cell(r, 7), t.PlugAmount, Money);
            Set(ws.Cell(r, 8), t.Adjustment == 0 ? null : t.Adjustment, Money);
            // a plug replaces the picked bid
            Set(ws.Cell(r, 9), t.PlugAmount is > 0 ? "Plug" : t.Bids.FirstOrDefault(b => b.IsCarried)?.BidderName);
            Set(ws.Cell(r, 10), t.ClientNote);
            Set(ws.Cell(r, 11), t.TeamNote);
            var col = fixedCols.Length + 1;
            foreach (var b in t.Bids)
            {
                Set(ws.Cell(r, col), $"{b.BidderName}{(b.State is "posted" ? "" : $" ({b.State})")}");
                Set(ws.Cell(r, col + 1), b.TotalAmount, Money);
                if (b.IsCarried)
                {
                    ws.Range(
                        r, col, r, col + 1).Style.Fill.SetBackgroundColor(XLColor.FromHtml("#E6F6EC")).Font.SetBold();
                }
                col += 2;
            }
            if (r % 2 == 0)
            {
                ws.Range(r, 1, r, fixedCols.Length).Style.Fill.SetBackgroundColor(Band);
            }
            r++;
        }
        ws.Cell(r, 2).Value = "Trades total";
        ws.Cell(r, 2).Style.Font.SetBold();
        foreach (var c in new[] { 3, 4, 5, 6 })
        {
            ws.Cell(r, c).FormulaA1 = $"SUM({ws.Cell(5, c).Address}:{ws.Cell(Math.Max(5, r - 1), c).Address})";
            ws.Cell(r, c).Style.NumberFormat.Format = Money;
            ws.Cell(r, c).Style.Font.SetBold();
        }
        ws.Range(r, 1, r, fixedCols.Length).Style.Border.SetTopBorder(XLBorderStyleValues.Thin);
        ws.SheetView.FreezeColumns(2);
        return Save(wb);
    }

    internal static async Task<byte[]> TradeQuotesPdf(Work w, long versionId, HeadRow h)
    {
        var trades = await TradeService.LoadTrades(w.C, w.Tx, versionId);
        var total = trades.Sum(t => t.CarriedValue ?? t.LowestValue ?? 0);
        return Document.Create(doc => doc.Page(page =>
        {
            PageSetup(page, "Bid quotes", h);
            page.Content().PaddingTop(8).Column(col =>
            {
                col.Spacing(10);
                foreach (var t in trades)
                {
                    col.Item().ShowEntire().Border(0.5f).BorderColor(Colors.Grey.Lighten2).Padding(8).Column(c =>
                    {
                        c.Item().Row(r =>
                        {
                            r.RelativeItem().Text(x => { x.Span($"{t.CsiCode}  ").FontColor(Colors.Grey.Darken1);
                            x.Span(t.TradeName).SemiBold(); });
                            r.ConstantItem(220).AlignRight().Text($"Picked {M(t.CarriedValue)} · Budget "
                                + $"{M(t.BudgetValue)}").FontSize(8.5f);
                        });
                        if (t.Bids.Count == 0) { c.Item().PaddingTop(4).Text(t.PlugAmount is not null
                            ? $"No bids yet · plug {M(t.PlugAmount)}"
                            : "No bids yet").Italic().FontColor(Colors.Grey.Darken1);
                        return; }
                        c.Item().PaddingTop(4).Table(tb =>
                        {
                            tb.ColumnsDefinition(d => { d.ConstantColumn(22);
                            d.RelativeColumn(3);
                            d.RelativeColumn(1.4f);
                            d.RelativeColumn(1.2f);
                            d.RelativeColumn(1.2f);
                            d.RelativeColumn(1.3f);
                            d.ConstantColumn(34); });
                            tb.Header(x => { foreach (var hd in new[]
                            {
                                "",
                                "Trade partner",
                                "Status",
                                "Base",
                                "Adjustments",
                                "Total",
                                "Rank",
                            })
                            {
                                x.Cell().Element(HeadCell).Text(hd);
                            } });
                            foreach (var b in t.Bids)
                            {
                                var bg = b.IsCarried ? "#E6F6EC" : "#FFFFFF";
                                tb.Cell()
                                    .Background(bg)
                                    .Element(BodyCell)
                                    .Text(((char)('A' + (b.LaneNo - 1) % 26)).ToString());
                                tb.Cell().Background(bg).Element(BodyCell).Text(b.BidderName + (b.IsCarried
                                    ? "  (picked)"
                                    : ""));
                                tb.Cell().Background(bg).Element(BodyCell).Text(b.State);
                                tb.Cell().Background(bg).Element(BodyCell).AlignRight().Text(M(b.BaseAmount));
                                tb.Cell().Background(bg).Element(BodyCell).AlignRight().Text(b.ScopeAdjustments == 0
                                    ? "–"
                                    : M(b.ScopeAdjustments));
                                tb.Cell()
                                    .Background(bg)
                                    .Element(BodyCell)
                                    .AlignRight()
                                    .Text(M(b.TotalAmount))
                                    .SemiBold();
                                tb.Cell().Background(bg).Element(BodyCell).AlignCenter().Text(b.Rank?.ToString()
                                    ?? "–");
                            }
                        });
                        if (!string.IsNullOrEmpty(t.ClientNote))
                        {
                            c.Item().PaddingTop(3).Text($"Note: {t.ClientNote}").FontSize(8);
                        }
                    });
                }
                col.Item().AlignRight().Text($"Trades total {M(total)}").SemiBold().FontSize(11);
            });
        })).GeneratePdf();
    }

    // ------------------------------------------------------------------ executive summary
    internal static async Task<(List<Calc.SummaryLine> lines, List<Recalc2.Z> zones, Dictionary<string, decimal?> budgets)> Summary(
        Work w,
        long versionId)
    {
        var (input, zones, budgets) = await Calc.Recalc.SummaryInput(w, versionId);
        var names = (await w.Query<Recalc2.Z>("""
            SELECT ZoneCode AS Code, ZoneName AS Name, FloorArea AS Area
            FROM Zone
            WHERE VersionId = @versionId
            ORDER BY SortOrder
            """, new { versionId })).ToList();
        return (Calc.Rules.Summary(input), names, budgets);
    }

    internal static async Task<byte[]> SummaryXlsx(Work w, long versionId, HeadRow h)
    {
        var (lines, zones, budgets) = await Summary(w, versionId);
        using var wb = new XLWorkbook();
        var cols = new List<string> { "Line", "Rate %", "Amount", "% of contract", "$/SF", "Budget", "Δ budget" };
        cols.AddRange(zones.Select(z => z.Name));
        var ws = Sheet(wb, "Price roll-up", "Price roll-up", h, cols.Count);
        Header(ws, 4, cols.ToArray());
        var r = 5;
        foreach (var l in lines)
        {
            var budget = l.Code is null ? null : budgets.GetValueOrDefault(l.Code);
            Set(ws.Cell(r, 1), l.Name);
            Set(ws.Cell(r, 2), l.RatePct, "0.000");
            Set(ws.Cell(r, 3), l.Amount, Money);
            Set(ws.Cell(r, 4), l.PctOfContract / 100m, "0.00%");
            Set(ws.Cell(r, 5), l.PerArea, Money2);
            Set(ws.Cell(r, 6), budget, Money);
            Set(ws.Cell(r, 7), budget is decimal b ? l.Amount - b : null, Money);
            for (var i = 0; i < zones.Count; i++)
            {
                Set(ws.Cell(r, 8 + i), l.Zones.GetValueOrDefault(zones[i].Code), Money);
            }
            if (l.Kind == "calculated")
            {
                ws.Range(
                    r,
                    1,
                    r,
                    cols.Count).Style.Font.SetBold().Fill.SetBackgroundColor(Head).Border.SetTopBorder(XLBorderStyleValues.Thin);
            }
            r++;
        }
        ws.Cell(r + 1, 1).Value = $"Gross area {h.GrossArea:N0} SF";
        ws.Cell(r + 1, 1).Style.Font.SetFontColor(XLColor.Gray);
        return Save(wb);
    }

    internal static async Task<byte[]> SummaryPdf(Work w, long versionId, HeadRow h)
    {
        var (lines, zones, _) = await Summary(w, versionId);
        var showZones = zones.Count is > 0 and <= 5;
        return Document.Create(doc => doc.Page(page =>
        {
            PageSetup(page, "Price roll-up", h, landscape: showZones);
            page.Content().PaddingTop(10).Column(col =>
            {
                col.Item().Table(tb =>
                {
                    tb.ColumnsDefinition(d =>
                    {
                        d.RelativeColumn(3.4f);
                        d.RelativeColumn(0.9f);
                        d.RelativeColumn(1.5f);
                        d.RelativeColumn(1);
                        d.RelativeColumn(1);
                        if (showZones)
                        {
                            foreach (var _ in zones)
                            {
                                d.RelativeColumn(1.3f);
                            }
                        }
                    });
                    var heads = new List<string> { "Line", "Rate", "Amount", "% contract", "$/SF" };
                    if (showZones)
                    {
                        heads.AddRange(zones.Select(z => z.Name));
                    }
                    tb.Header(x => { foreach (var hd in heads)
                    {
                        x.Cell().Element(HeadCell).Text(hd);
                    } });
                    foreach (var l in lines)
                    {
                        var calc = l.Kind == "calculated";
                        IContainer C(IContainer c) => calc ? BodyCell(c.Background("#EFE9FB")) : BodyCell(c);
                        B(tb.Cell().Element(C).Text(l.Name).FontSize(calc ? 9.5f : 9), calc);
                        tb.Cell().Element(C).AlignRight().Text(l.RatePct is decimal rp ? $"{rp:0.###}%" : "");
                        B(tb.Cell().Element(C).AlignRight().Text(M(l.Amount)), calc);
                        tb.Cell().Element(C).AlignRight().Text(l.PctOfContract is decimal pc ? $"{pc:0.00}%" : "");
                        tb.Cell().Element(C).AlignRight().Text(l.PerArea is decimal pa ? $"${pa:N2}" : "");
                        if (showZones)
                        {
                            foreach (var z in zones)
                            {
                                tb.Cell().Element(C).AlignRight().Text(M(l.Zones.GetValueOrDefault(z.Code)));
                            }
                        }
                    }
                });
                col.Item()
                    .PaddingTop(8)
                    .Text($"Gross area {h.GrossArea:N0} SF")
                    .FontSize(8)
                    .FontColor(Colors.Grey.Darken1);
            });
        })).GeneratePdf();
    }

    // ------------------------------------------------------------------ team and costs
    internal static async Task<byte[]> TeamXlsx(Work w, long projectId, HeadRow h)
    {
        var (weeks, members, _) = await Calc.Crew.Load(w.C, w.Tx, projectId);
        using var wb = new XLWorkbook();
        string G(string g) => g switch
        {
            "siteops" => "Site operations",
            "corporate" => "Corporate resources",
            _ => "Operations",
        };
        // Team members (was: Project team → Team Members)
        var cols = new[] { "Team", "Team member", "Employee role", "Posting rate", "Contr weeks", "Closeout weeks", "Contr hrs", "Closeout hrs", "Total hrs", "Per diem", "Relocation",
                           "Act final rate", "% quoted", "Quoted rate", "Constr actual", "Closeout actual", "Total actual", "Constr quoted", "Closeout quoted", "Total quoted" };
        var ws = Sheet(wb, "Team members", "Crew plan · team members", h, cols.Length);
        Header(ws, 4, cols);
        var r = 5;
        foreach (var m in members)
        {
            object?[] v = [G(m.TeamGroup), m.StaffName
                ?? "TBA", m.RoleLabel, m.HourlyCost, m.ConstructionWeeks, m.CloseoutWeeks, m.ConstructionHours, m.CloseoutHours, m.TotalHours, m.PerDiemCost, m.RelocationCost,
                           m.FinalRate, m.QuotedPct, m.QuotedRate, m.ConstructionCost, m.CloseoutCost, m.TotalCost, m.ConstructionQuoted, m.CloseoutQuoted, m.TotalQuoted];
            for (var i = 0; i < v.Length; i++)
            {
                Set(ws.Cell(r, i + 1), v[i], i is 3 or 11 or 13 ? Money2 : i >= 9 && i != 12 ? Money : "#,##0.#");
            }
            r++;
        }
        ws.Cell(r, 2).Value = "Total";
        if (r > 5)
        {
            for (var i = 6; i < cols.Length; i++)
            {
                if (i is not (11 or 12 or 13))
                {
                    ws.Cell(r, i + 1).FormulaA1 = $"SUM({ws.Cell(5, i + 1).Address}:{ws.Cell(r - 1, i + 1).Address})";
                }
            }
        }
        ws.Range(r, 1, r, cols.Length).Style.Font.SetBold().Border.SetTopBorder(XLBorderStyleValues.Thin);
        ws.SheetView.FreezeColumns(3);
        // Resource loader (hours per week)
        var wl = Sheet(wb, "Resource loader", "Crew plan · resource loader (hours per week)", h, 3 + weeks.Count);
        Header(
            wl,
            4,
            new[]
            {
                "Team",
                "Team member",
                "Role",
            }.Concat(weeks.Select(x => $"W{x.WeekNo} {x.StartsOn:d MMM yy}")).ToArray());
        for (var i = 0; i < weeks.Count; i++) { var c = wl.Cell(3, 4 + i);
        c.Value = weeks[i].Phase == "build" ? "Construction" : "Closeout";
        c.Style.Font.SetFontColor(XLColor.Gray).Font.SetFontSize(8); }
        r = 5;
        foreach (var m in members)
        {
            Set(wl.Cell(r, 1), G(m.TeamGroup));
            Set(wl.Cell(r, 2), m.StaffName ?? "TBA");
            Set(wl.Cell(r, 3), m.RoleLabel);
            for (var i = 0; i < weeks.Count; i++)
            {
                if (m.Hours.TryGetValue(weeks[i].WeekId, out var hrs))
                {
                    Set(wl.Cell(r, 4 + i), hrs, "0.#");
                }
            }
            r++;
        }
        wl.SheetView.FreezeColumns(3);
        return Save(wb);
    }

    internal static async Task<byte[]> CostsXlsx(Work w, long versionId, string area, HeadRow h)
    {
        dynamic data = await TeamService.LoadCosts(w.C, w.Tx, versionId, area);
        using var wb = new XLWorkbook();
        var title = area == "precon" ? "Precon services" : "Project overheads";
        if (area == "precon")
        {
            dynamic team = await PreconService.Load(w.C, w.Tx, versionId);
            var tasks = ((IEnumerable<dynamic>)team.tasks).ToList();
            var tw = Sheet(wb, "Team members", "Precon services · team members", h, 6 + tasks.Count);
            Header(
                tw,
                4,
                new[]
                {
                    "Team member",
                    "Employee role",
                    "Act posting rate",
                    "Quoted posting rate",
                    "Total hours",
                    "Labour",
                }.Concat(tasks.Select(t => (string)t.taskName)).ToArray());
            var tr = 5;
            foreach (var m in (List<Row>)team.members)
            {
                Set(tw.Cell(tr, 1), m.StaffName ?? "TBA");
                Set(tw.Cell(tr, 2), m.RoleLabel);
                Set(tw.Cell(tr, 3), m.PostingRate, Money2);
                Set(tw.Cell(tr, 4), m.QuotedRate, Money2);
                Set(tw.Cell(tr, 5), m.TotalHours, "#,##0.#");
                Set(tw.Cell(tr, 6), m.Labour, Money);
                for (var i = 0; i < tasks.Count; i++)
                {
                    if (m.Hours.TryGetValue((long)tasks[i].activityId, out var hh))
                    {
                        Set(tw.Cell(tr, 7 + i), hh, "#,##0.#");
                    }
                }
                tr++;
            }
            tw.Cell(tr, 1).Value = "Total";
            tw.Range(tr, 1, tr, 6 + tasks.Count).Style.Font.SetBold().Border.SetTopBorder(XLBorderStyleValues.Thin);
            if (tr > 5)
            {
                for (var col = 5; col <= 6 + tasks.Count; col++)
                {
                    tw.Cell(tr, col).FormulaA1 = $"SUM({tw.Cell(5, col).Address}:{tw.Cell(tr - 1, col).Address})";
                }
            }
        }
        var ws = Sheet(wb, "Expenses", title + " · expenses", h, 11);
        Header(
            ws,
            4,
            "Category",
            "Item",
            "CSI code",
            "Billable",
            "Qty",
            "Unit",
            "Rate",
            "Subtotal",
            "Quoted rate",
            "Quoted subtotal",
            "Delta");
        var r = 5;
        foreach (var row in (IEnumerable<dynamic>)data.lines)
        {
            var l = (IDictionary<string, object?>)row;
            Set(ws.Cell(r, 1), l["categoryName"]);
            Set(ws.Cell(r, 2), l["itemName"]);
            Set(ws.Cell(r, 3), l["csiCode"]);
            Set(ws.Cell(r, 4), l["isBillable"]);
            Set(ws.Cell(r, 5), l["qty"], "#,##0.##");
            Set(ws.Cell(r, 6), l["uomCode"]);
            Set(ws.Cell(r, 7), l["rate"], Money2);
            Set(ws.Cell(r, 8), l["actualTotal"], Money);
            Set(ws.Cell(r, 9), l["quotedRate"], Money2);
            Set(ws.Cell(r, 10), l["quotedTotal"], Money);
            Set(ws.Cell(r, 11), (decimal)l["quotedTotal"]! - (decimal)l["actualTotal"]!, Money);
            r++;
        }
        ws.Cell(r, 2).Value = "Total";
        Set(ws.Cell(r, 8), (decimal)data.totals.expensesActual, Money);
        ws.Range(r, 1, r, 11).Style.Font.SetBold().Border.SetTopBorder(XLBorderStyleValues.Thin);
        r += 2;
        void Kv(string k, object v, string f) { ws.Cell(r, 2).Value = k;
        Set(ws.Cell(r, 8), v, f);
        r++; }
        if (area == "precon")
        {
            Kv("Labour actual", (decimal)data.totals.labourActual, Money);
        }
        Kv("Total actual", (decimal)data.totals.actual, Money);
        Kv("Quoted %", (decimal)data.quotedPct / 100m, "0.0%");
        Kv("Total quoted", (decimal)data.totals.quoted, Money);
        Kv("Differential", (decimal)data.totals.difference, Money);
        ws.Range(4, 1, Math.Max(4, r - 1), 11).SetAutoFilter();
        return Save(wb);
    }

    // ------------------------------------------------------------------ PDF helpers
    internal static void B(TextBlockDescriptor t, bool bold) { if (bold)
    {
        t.Bold();
    } }

    internal static string M(decimal? v) => v is null ? "–" : v < 0 ? $"-${-v:N0}" : $"${v:N0}";

    internal static IContainer HeadCell(IContainer c) =>
        c.Background("#EFE9FB")
            .BorderBottom(0.8f)
            .BorderColor(BrandHex)
            .PaddingVertical(3)
            .PaddingHorizontal(4)
            .DefaultTextStyle(
            x =>
                x.SemiBold().FontSize(8));

    internal static IContainer BodyCell(IContainer c) =>
        c.BorderBottom(0.4f)
            .BorderColor(Colors.Grey.Lighten2)
            .PaddingVertical(2.5f)
            .PaddingHorizontal(4)
            .DefaultTextStyle(
            x =>
                x.FontSize(8.5f));

    internal static void PageSetup(PageDescriptor page, string title, HeadRow h, bool landscape = false)
    {
        page.Size(landscape ? PageSizes.Letter.Landscape() : PageSizes.Letter);
        page.Margin(32);
        page.DefaultTextStyle(x => x.FontSize(9).FontFamily(Fonts.Arial));
        page.Header().Column(c =>
        {
            c.Item().Row(r =>
            {
                r.RelativeItem().Text(title).FontSize(16).SemiBold().FontColor(BrandHex);
                r.ConstantItem(160).AlignRight().Text("PreconicAI").FontSize(12).SemiBold().FontColor("#FF7A2F");
            });
            c.Item().Text($"{h.ProjectNo} · {h.ProjectName} · {h.VersionLabel}{(Where(h) is { Length: > 0 } w
                ? " · " + w
                : "")}").FontColor(Colors.Grey.Darken1);
            c.Item().PaddingTop(4).LineHorizontal(1).LineColor(BrandHex);
        });
        page.Footer().Row(r =>
        {
            r.RelativeItem()
                .Text($"Exported {DateTime.Now:d MMM yyyy HH:mm}")
                .FontSize(7.5f)
                .FontColor(Colors.Grey.Darken1);
            r.RelativeItem().AlignRight().Text(x => { x.Span("Page ").FontSize(7.5f);
            x.CurrentPageNumber().FontSize(7.5f);
            x.Span(" of ").FontSize(7.5f);
            x.TotalPages().FontSize(7.5f); });
        });
    }
}
