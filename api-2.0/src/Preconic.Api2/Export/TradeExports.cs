using ClosedXML.Excel;
using Dapper;
using Preconic.Models;
using Preconic.Services;
using Preconic.Infrastructure;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Preconic.Export;

/// <summary>
/// Scope match exports laid out like the original app's (hpm-api ExportServices + Templates):
/// trade-scope-sheet.xlsx  = "Trade Scope Sheet"  (BidTradeScope.xlsx: project header, trade title, SCOPE OF WORK band,
/// # / item / desired scope)
/// trade-bids.xlsx         = "Trade Bids Excel"   (BidTradeQuotes.xlsx: posted bids side by side, base bid / scope
/// adjustments / total, every scope line)
/// trade-package.pdf       = "Trade Package PDF"  (the trade bids sheet as a PDF, then the trade's files ticked
/// "Include in PDF", in their order)
/// Sections follow the original's order: base requirements (general scope), trade items, zones (breakout areas),
/// alternates,
/// value engineering, unit prices. Only posted bids with a total above zero that aren't incomplete are shown, like the
/// original.
/// </summary>
public static class TradeExports
{
    const string Font = "Urbanist";
    const string Currency = "_($* #,##0_);_($* (#,##0);_($* \"0\"??_);_(@_)";
    /// <summary>
    /// Colours come from the company's brand (Administration → Company → brand colour; PreconicAI green when none is
    /// set),
    /// not the original app's navy / yellow: brand colour for the header band, a darker shade for section rows,
    /// light tints for the total row and header rows, amber for amounts not counted in scope adjustments.
    /// </summary>
    public sealed record Palette(string Primary, string Dark, string Tint, string Pale, string Skip, string Line)
    {
        public static Palette From(string? brand)
        {
            var hex = brand is { Length: 7 } b && b[0] == '#' && int.TryParse(
                b[1..], System.Globalization.NumberStyles.HexNumber, null, out _) ? b : "#27624D";
            var (r, g, bl) = (Convert.ToInt32(
                hex[1..3], 16), Convert.ToInt32(hex[3..5], 16), Convert.ToInt32(hex[5..7], 16));
            string Mix(
                int to,
                double t) =>
                    $"#{(int)Math.Round(r + (to - r) * t):X2}{(int)Math.Round(g + (to - g) * t):X2}{(int)Math.Round(bl + (to - bl) * t):X2}";
            return new Palette(
                hex.ToUpperInvariant(), Mix(0, 0.3), Mix(255, 0.78), Mix(255, 0.9), "#946211", Mix(255, 0.55));
        }
        public XLColor X(string h) => XLColor.FromHtml(h);
    }

    public sealed record Cell(object? Value, string? Colour);
    public sealed class Row
    {
        public string Kind = "line";              // section | heading | line
        public string No = "";
        public string Label = "";
        public int Indent;
        public string? Desired;
        public bool Skip;
        public Dictionary<long, Cell> Cells = [];
    }
    public sealed class Pack
    {
        public Palette Pal = Palette.From(null);
        public string Company = "";
        public string ProjectName = "";
        public string Address = "";
        public string VersionLabel = "";
        public string Csi = "";
        public string TradeName = "";
        public string Title => $"{Csi} - {TradeName}";
        public List<BidDto> Bids = [];
        public List<Row> Rows = [];
    }

    static readonly Dictionary<string, string> DesiredText = new()
    {
        ["included"] = "Included",
        ["excluded"] = "Excluded",
        ["price"] = "Price",
        ["text"] = "Text",
    };

    public static async Task<Pack> Load(Work w, long tradeId)
    {
        var t = await TradeService.One(w.C, w.Tx, tradeId);
        var head = await w.One<(string company, string? brand, string name, string? street, string? city, string? state, string version)>("""
            SELECT c.DisplayName, c.BrandPrimary, p.ProjectName, p.Street, p.City,
              coalesce(s.StateName, p.StateCode::text), coalesce(v.VersionLabel, 'Version ' || v.VersionNo)
            FROM Trade t
            JOIN ProjectVersion v ON v.VersionId = t.VersionId
            JOIN Project p ON p.ProjectId = v.ProjectId
            JOIN Company c ON c.CompanyId = p.CompanyId
            LEFT JOIN UsState s ON s.StateCode = p.StateCode WHERE t.TradeId = @tradeId
            """, new { tradeId });
        var pack = new Pack
        {
            Pal = Palette.From(head.brand), Company = head.company, ProjectName = head.name, VersionLabel = head.version, Csi = t.CsiCode, TradeName = t.TradeName,
            Address = string.Join(
                ", ", new[] { head.street, head.city, head.state }.Where(x => !string.IsNullOrWhiteSpace(x))),
            // like the original: posted bids with a total above zero, not incomplete; lane order
            Bids = t.Bids.Where(b => b.IsPosted
                && (b.TotalAmount ?? 0) > 0
                && b.State != "incomplete").OrderBy(b => b.LaneNo).ThenBy(b => b.TotalAmount).ToList(),
        };
        var lines = (await w.Query<LineDto>("""
            SELECT LineId, Section::text AS Section, SortKey, IsHeading, LineText, Desired::text AS Desired,
              SkipInAdjustments, Indent, LineNote, ZoneId, RequirementLineId, SumId, RowRev
            FROM ScopeLine WHERE TradeId = @tradeId AND ArchivedAt IS NULL
            ORDER BY CASE Section WHEN 'baserequirement' THEN 1 WHEN 'tradeitem' THEN 2 ELSE 3 END, SortKey, LineId
            """, new { tradeId })).ToList();
        var answers = (await w.Query<AnswerDto>("""
            SELECT a.LineId, a.BidId, a.Kind::text AS Kind, a.Amount, a.AnswerText, a.CellColour
            FROM ScopeAnswer a
            JOIN Bid b ON b.BidId = a.BidId
            WHERE b.TradeId = @tradeId
            """, new { tradeId }))
                      .ToDictionary(a => (a.LineId, a.BidId));
        foreach (var (sec, title) in new[]
        {
            ("baserequirement", "BASE REQUIREMENTS"),
            ("tradeitem", "TRADE ITEMS"),
            ("zone", "ZONES"),
        })
        {
            var ls = lines.Where(l => l.Section == sec).ToList();
            if (sec == "zone" && ls.Count == 0)
            {
                continue;
            }            // the original shows breakout areas only when there are some
            pack.Rows.Add(new Row { Kind = "section", Label = title });
            var n = 0;
            foreach (var l in ls)
            {
                if (l.Section == "tradeitem"
                    && !l.IsHeading
                    && string.IsNullOrWhiteSpace(l.LineText)
                    && !pack.Bids.Any(b => answers.ContainsKey((l.LineId, b.BidId))))
                {
                    continue;
                }   // empty rows are not exported
                var r = new Row { Kind = l.IsHeading
                    ? "heading"
                    : "line", Label = l.LineText, Indent = l.Indent, Skip = l.SkipInAdjustments,
                                  Desired = l.IsHeading || l.Desired is null ? null : DesiredText.GetValueOrDefault(
                                      l.Desired, l.Desired), No = l.IsHeading ? "" : (++n).ToString() };
                if (!l.IsHeading)
                {
                    foreach (var b in pack.Bids)
                    {
                        if (answers.TryGetValue((l.LineId, b.BidId), out var a))
                        {
                            r.Cells[b.BidId] = new Cell(a.Kind switch
                            {
                                "amount" => a.Amount, "included" => "Included", "excluded" => "Excluded", "text" => a.AnswerText, "blank" => null, _ => a.Kind,
                            }, a.CellColour);
                        }
                    }
                }
                pack.Rows.Add(r);
            }
        }
        // alternates, VE and unit prices: PreconicAI prices them per trade, so the trade's amount sits under the picked
        // bid
        var feats = (await w.Query<(string k, string v)>("""
            SELECT SettingKey, SettingValue::text
            FROM Setting
            WHERE SettingKey IN ('feature.options', 'feature.unitrates')
            """)).ToDictionary(x => x.k, x => x.v == "true");
        var picked = pack.Bids.FirstOrDefault(b => b.IsCarried);
        if (feats.GetValueOrDefault("feature.options"))
        {
            var opts = (await w.Query<(string kind, string code, string desc, decimal? amount, string? note)>("""
                SELECT o.Kind, o.OptionNo, o.Description, ot.CarriedAmount, ot.Note
                FROM PriceOption o
                JOIN Trade t ON t.VersionId = o.VersionId AND t.TradeId = @tradeId
                LEFT JOIN PriceOptionTrade ot ON ot.OptionId = o.OptionId AND ot.TradeId = t.TradeId
                ORDER BY o.Kind, o.OptionIndex, o.OptionId
                """, new { tradeId })).ToList();
            foreach (var (kind, title) in new[] { ("option", "ALTERNATES"), ("saving", "VALUE ENGINEERING") })
            {
                pack.Rows.Add(new Row { Kind = "section", Label = title });
                foreach (var o in opts.Where(o => o.kind == kind))
                {
                    var r = new Row
                    {
                        No = o.code,
                        Label = o.desc + (string.IsNullOrWhiteSpace(o.note) ? "" : $" ({o.note})"),
                    };
                    if (o.amount is decimal a && picked is not null)
                    {
                        r.Cells[picked.BidId] = new Cell(a, null);
                    }
                    pack.Rows.Add(r);
                }
            }
        }
        if (feats.GetValueOrDefault("feature.unitrates"))
        {
            pack.Rows.Add(new Row { Kind = "section", Label = "UNIT PRICES" });
            var ups = await w.Query<(int idx, string desc, string? unit, decimal? price, string? note)>("""
                SELECT u.UnitIndex, u.Description, u.Unit, ut.Price, ut.Note
                FROM UnitRate u
                JOIN Trade t ON t.VersionId = u.VersionId AND t.TradeId = @tradeId
                LEFT JOIN UnitRateTrade ut ON ut.UnitRateId = u.UnitRateId AND ut.TradeId = t.TradeId
                ORDER BY u.UnitIndex, u.UnitRateId
                """, new { tradeId });
            foreach (var u in ups)
            {
                var r = new Row
                {
                    No = u.idx.ToString(),
                    Label = u.desc + (u.unit is { Length: > 0 }
                        ? $" (per {u.unit})"
                        : "") + (string.IsNullOrWhiteSpace(u.note) ? "" : $" ({u.note})"),
                };
                if (u.price is decimal p && picked is not null)
                {
                    r.Cells[picked.BidId] = new Cell(p, null);
                }
                pack.Rows.Add(r);
            }
        }
        return pack;
    }

    static string Col(int n) { var s = "";
    while (n > 0) { var m = (n - 1) % 26;
    s = (char)('A' + m) + s;
    n = (n - 1) / 26; }
    return s; }
    static XLColor? Fill(string? colour) => colour switch
    {
        "red" => XLColor.FromHtml("#FDE2E1"),
        "yellow" => XLColor.FromHtml("#FEF3C7"),
        "green" => XLColor.FromHtml("#DCFCE7"),
        null => null,
        _ => colour.StartsWith('#') ? XLColor.FromHtml(colour) : null,
    };
    static string? FillHex(string? colour) => colour switch
    {
        "red" => "#FDE2E1",
        "yellow" => "#FEF3C7",
        "green" => "#DCFCE7",
        null => null,
        _ => colour.StartsWith('#') ? colour : null,
    };
    static string BidHeader(BidDto b) => b.BidderName.Length > 80 ? b.BidderName[..80] : b.BidderName;

    // ------------------------------------------------------------------ Trade Bids Excel (was: BidTradeQuotes)
    public static byte[] BidsXlsx(Pack p)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Trade Scope");
        var pal = p.Pal;
        XLColor Primary = pal.X(pal.Primary), Dark = pal.X(pal.Dark), Tint = pal.X(pal.Tint), Pale = pal.X(pal.Pale), Skip = pal.X(pal.Skip);
        ws.Style.Font.FontName = Font;
        ws.Style.Font.FontSize = 10;
        var nb = Math.Max(p.Bids.Count, 1);
        var last = 3 + nb;
        var lastCol = Col(last);
        ws.Column(1).Width = 8.71;
        ws.Column(2).Width = 58.71;
        ws.Column(3).Width = 13.43;
        for (var i = 0; i < nb; i++)
        {
            ws.Column(4 + i).Width = 21.29;
        }
        // header: project, address, company (where the original has its logo), date
        ws.Range("A1:D1").Merge();
        ws.Cell("A1").Value = p.ProjectName;
        ws.Cell("A1").Style.Font.SetBold().Font.SetFontSize(18);
        ws.Row(1).Height = 30;
        ws.Range("A2:B2").Merge();
        ws.Cell("A2").Value = p.Address;
        ws.Cell("A2").Style.Font.SetFontSize(14);
        ws.Row(2).Height = 20.25;
        var logo = ws.Cell(1, Math.Max(6, last));
        logo.Value = p.Company;
        logo.Style.Font.SetBold().Font.SetFontSize(16).Font.SetFontColor(Primary).Alignment.SetHorizontal(XLAlignmentHorizontalValues.Right);
        var dt = ws.Cell(4, Math.Max(6, last));
        dt.Value = DateTime.Now.ToString("MM/dd/yyyy");
        dt.Style.Font.SetFontSize(9).Alignment.SetHorizontal(XLAlignmentHorizontalValues.Right);
        // row 5: navy band with the trade, desired scope and one column per bidder
        var band = ws.Range(5, 1, 5, last);
        band.Style.Fill.SetBackgroundColor(Primary).Font.SetFontColor(XLColor.White).Font.SetBold().Alignment.SetWrapText(true).Alignment.SetVertical(XLAlignmentVerticalValues.Center);
        ws.Cell(5, 2).Value = p.Title;
        ws.Cell(5, 2).Style.Font.SetFontSize(14);
        ws.Cell(5, 3).Value = $"{p.Company} Desired Scope";
        ws.Cell(5, 3).Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Center);
        for (var i = 0; i < p.Bids.Count; i++)
        {
            var c = ws.Cell(5, 4 + i);
            c.Value = BidHeader(p.Bids[i]) + (p.Bids[i].IsCarried ? "\nPicked" : "");
            c.Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Center);
        }
        ws.Row(5).Height = 75;
        // rows 6–8: base bid, scope adjustments, total
        var totals = new (string label, Func<BidDto, decimal?> v)[]
        {
            ("Base bid", b => b.BaseAmount),
            ("Scope adjustments", b => b.ScopeAdjustments),
            ("Total", b => b.TotalAmount),
        };
        var row = 6;
        foreach (var (label, v) in totals)
        {
            ws.Cell(row, 2).Value = label;
            ws.Range(row, 1, row, last).Style.Font.SetBold();
            for (var i = 0; i < p.Bids.Count; i++) { var c = ws.Cell(row, 4 + i);
            if (v(p.Bids[i]) is decimal d)
            {
                c.Value = d;
            }
            c.Style.NumberFormat.Format = Currency;
            c.Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Left); }
            if (label == "Total")
            {
                ws.Range(row, 1, row, last).Style.Fill.SetBackgroundColor(Tint).Font.SetFontColor(Dark);
            }
            ws.Row(row).Height = 15.95;
            row++;
        }
        Borders(ws.Range(6, 1, row - 1, last), pal.X(pal.Line));
        // data rows
        var first = row;
        foreach (var r in p.Rows)
        {
            var range = ws.Range(row, 1, row, last);
            range.Style.Alignment.SetVertical(XLAlignmentVerticalValues.Top);
            if (r.Kind == "section")
            {
                range.Style.Fill.SetBackgroundColor(Dark).Font.SetFontColor(XLColor.White).Font.SetBold();
            }
            else if (r.Kind == "heading")
            {
                range.Style.Fill.SetBackgroundColor(Pale).Font.SetBold();
            }
            var a = ws.Cell(row, 1);
            if (int.TryParse(r.No, out var no))
            {
                a.Value = no;
            }
            else if (r.No.Length > 0)
            {
                a.Value = r.No;
            }
            a.Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Right).Alignment.SetIndent(1).Alignment.SetVertical(XLAlignmentVerticalValues.Center).NumberFormat.Format = "#####0";
            var b = ws.Cell(row, 2);
            b.Value = r.Label;
            b.Style.Alignment.SetWrapText(true).Alignment.SetVertical(XLAlignmentVerticalValues.Top);
            if (r.Indent > 0)
            {
                b.Style.Alignment.SetIndent(r.Indent);
            }
            var c3 = ws.Cell(row, 3);
            c3.Value = r.Desired ?? "";
            c3.Style.Alignment.SetWrapText(true).Alignment.SetHorizontal(XLAlignmentHorizontalValues.Center).Alignment.SetVertical(XLAlignmentVerticalValues.Center);
            var lines = Math.Max(Lines(r.Label, 58.71), Lines(r.Desired, 13.43));
            for (var i = 0; i < p.Bids.Count; i++)
            {
                if (!r.Cells.TryGetValue(p.Bids[i].BidId, out var cell))
                {
                    continue;
                }
                var c = ws.Cell(row, 4 + i);
                if (cell.Value is decimal d)
                {
                    c.Value = d;
                    // not counted in scope adjustments
                    if (r.Skip) { c.Style.Font.SetFontColor(Skip).NumberFormat.Format = d < 0
                        ? "#,##0;-#,##0"
                        : "#,##0"; }
                    else
                    {
                        c.Style.NumberFormat.Format = Currency;
                    }
                    c.Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Left);
                }
                else if (cell.Value is string s)
                {
                    c.Value = s;
                    c.Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Left).Alignment.SetWrapText(true);
                    if (r.Skip)
                    {
                        c.Style.Font.SetFontColor(Skip);
                    }
                    lines = Math.Max(lines, Lines(s, 21.29));
                }
                if (Fill(cell.Colour) is XLColor f)
                {
                    c.Style.Fill.SetBackgroundColor(f);
                }
            }
            ws.Row(row).Height = Math.Max(1, lines) * 15.0;
            row++;
        }
        if (row > first)
        {
            Borders(ws.Range(first, 1, row - 1, last), pal.X(pal.Line));
        }
        ws.PageSetup.PrintAreas.Add($"A4:{lastCol}{Math.Max(row - 1, 8)}");
        ws.PageSetup.SetRowsToRepeatAtTop(1, 8);
        ws.PageSetup.SetColumnsToRepeatAtLeft(1, 3);
        ws.PageSetup.Scale = 60;
        ws.PageSetup.PageOrientation = XLPageOrientation.Portrait;
        ws.PageSetup.PaperSize = XLPaperSize.LetterPaper;
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    // ------------------------------------------------------------------ Trade Scope Sheet (was: BidTradeScope)
    public static byte[] ScopeSheetXlsx(Pack p)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Trade Scope");
        var pal = p.Pal;
        XLColor Primary = pal.X(pal.Primary), Dark = pal.X(pal.Dark), Tint = pal.X(pal.Tint), Pale = pal.X(pal.Pale);
        ws.Style.Font.FontName = Font;
        ws.Style.Font.FontSize = 11;
        ws.Column(1).Width = 6.54;
        ws.Column(2).Width = 96.45;
        ws.Column(3).Width = 22.73;
        ws.Column(4).Width = 26;
        ws.Cell("A1").Value = p.ProjectName;
        ws.Cell("A1").Style.Font.SetBold().Font.SetFontSize(18);
        ws.Row(1).Height = 30;
        ws.Cell("A2").Value = p.Address;
        ws.Cell("A2").Style.Font.SetFontSize(14);
        ws.Row(2).Height = 20;
        ws.Cell("D1").Value = p.Company;
        ws.Cell("D1").Style.Font.SetBold().Font.SetFontSize(16).Font.SetFontColor(Primary).Alignment.SetHorizontal(XLAlignmentHorizontalValues.Right);
        ws.Cell("A4").Value = p.Title;
        ws.Cell("A4").Style.Font.SetBold().Font.SetFontSize(22).Font.SetFontColor(Primary);
        ws.Row(4).Height = 26.25;
        ws.Cell("D4").Value = $"{p.VersionLabel} · {DateTime.Now:MM/dd/yyyy}";
        ws.Cell("D4").Style.Font.SetFontSize(9).Alignment.SetHorizontal(XLAlignmentHorizontalValues.Right);
        ws.Range("A5:B5").Merge();
        ws.Cell("A5").Value = "SCOPE OF WORK";
        ws.Cell("C5").Value = $"{p.Company} Desired Scope:";
        var band = ws.Range("A5:D5");
        band.Style.Fill.SetBackgroundColor(Primary).Font.SetFontColor(XLColor.White).Font.SetBold().Font.SetFontSize(10).Alignment.SetWrapText(true);
        ws.Cell("C5").Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Center);
        var row = 6;
        foreach (var r in p.Rows)
        {
            var range = ws.Range(row, 1, row, 4);
            if (int.TryParse(r.No, out var no))
            {
                ws.Cell(row, 1).Value = no;
            }
            else if (r.No.Length > 0)
            {
                ws.Cell(row, 1).Value = r.No;
            }
            ws.Cell(
                row,
                1).Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Center).Alignment.SetVertical(XLAlignmentVerticalValues.Top);
            var b = ws.Cell(row, 2);
            b.Value = r.Label;
            b.Style.Alignment.SetWrapText(true);
            if (r.Indent > 0)
            {
                b.Style.Alignment.SetIndent(r.Indent);
            }
            ws.Cell(row, 3).Value = r.Desired ?? "";
            ws.Cell(row, 3).Style.Alignment.SetVertical(XLAlignmentVerticalValues.Top);
            if (r.Kind == "heading")
            {
                range.Style.Fill.SetBackgroundColor(Pale).Font.SetBold();
            }
            else if (r.Kind == "section") { range.Style.Fill.SetBackgroundColor(Tint).Font.SetFontColor(Dark).Font.SetBold();
            b.Style.Font.SetUnderline(XLFontUnderlineValues.Single); }
            ws.Row(row).Height = Math.Max(16, Lines(r.Label, 96.45) * 15.0);
            range.Style.Border.SetBottomBorder(XLBorderStyleValues.Hair).Border.SetBottomBorderColor(pal.X(pal.Line));
            row++;
        }
        ws.PageSetup.PrintAreas.Add($"A1:D{Math.Max(row - 1, 5)}");
        ws.PageSetup.SetRowsToRepeatAtTop(1, 5);
        ws.PageSetup.FitToPages(1, 0);
        ws.PageSetup.PaperSize = XLPaperSize.LetterPaper;
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    static int Lines(
        string? text,
        double width) => string.IsNullOrEmpty(text) ? 1 : text.Split('\n').Sum(l => Math.Max(
            1, (int)Math.Ceiling(l.Length / Math.Max(width, 1))));
    static void Borders(IXLRange r, XLColor line)
    {
        r.Style.Border.SetOutsideBorder(XLBorderStyleValues.Thin).Border.SetInsideBorder(XLBorderStyleValues.Thin)
         .Border.SetOutsideBorderColor(line).Border.SetInsideBorderColor(line);
    }

    // ------------------------------------------------------------------ Trade Package PDF (was: BidTradeQuotesPDF)
    public static byte[] PackagePdf(Pack p, IReadOnlyList<string> attachments, ILogger? log = null)
    {
        const float NoW = 30, ItemW = 220, DesW = 72, BidW = 92, Usable = 792 - 2 * 28;
        var pal = p.Pal;
        var perPage = Math.Max(1, (int)((Usable - NoW - ItemW - DesW) / BidW));
        var groups = p.Bids.Count == 0 ? [[]] : p.Bids.Chunk(perPage).Select(c => c.ToList()).ToList();
        var main = Document.Create(doc =>
        {
            foreach (var (bids, gi) in groups.Select((g, i) => (g, i)))
                doc.Page(page =>
                {
                    page.Size(PageSizes.Letter.Landscape());
                    page.Margin(28);
                    page.DefaultTextStyle(x => x.FontSize(8));
                    page.Header().PaddingBottom(6).Row(r =>
                    {
                        r.RelativeItem().Column(c =>
                        {
                            c.Item().Text(p.ProjectName).FontSize(16).Bold();
                            c.Item().Text(p.Address).FontSize(11);
                        });
                        r.ConstantItem(260).AlignRight().Column(c =>
                        {
                            c.Item().AlignRight().Text(p.Company).FontSize(14).Bold().FontColor(pal.Primary);
                            c.Item().AlignRight().Text(DateTime.Now.ToString("MM/dd/yyyy") + (groups.Count > 1
                                ? $" · bidders {gi * perPage + 1}–{gi * perPage + bids.Count} of {p.Bids.Count}"
                                : "")).FontSize(8).FontColor(Colors.Grey.Darken2);
                        });
                    });
                    page.Content().Table(tb =>
                    {
                        tb.ColumnsDefinition(d => { d.ConstantColumn(NoW);
                        d.ConstantColumn(ItemW);
                        d.ConstantColumn(DesW);
                        foreach (var _ in bids)
                        {
                            d.ConstantColumn(BidW);
                        } });
                        tb.Header(h =>
                        {
                            h.Cell().Element(x => Band(x, pal.Primary)).Text("");
                            h.Cell().Element(x => Band(
                                x,
                                pal.Primary)).AlignMiddle().Text(p.Title).FontSize(10).Bold().FontColor(Colors.White);
                            h.Cell()
                                .Element(x => Band(
                                x,
                                pal.Primary))
                                .AlignCenter()
                                .AlignMiddle()
                                .Text($"{p.Company} Desired Scope")
                                .Bold()
                                .FontColor(Colors.White);
                            foreach (var b in bids)
                            {
                                h.Cell().Element(x => Band(
                                    x,
                                    pal.Primary)).AlignCenter().AlignMiddle().Text(BidHeader(b) + (b.IsCarried
                                        ? "\nPicked"
                                        : "")).Bold().FontColor(Colors.White);
                            }
                            foreach (var (label, v) in new (string, Func<BidDto, decimal?>)[]
                            {
                                ("Base bid", b => b.BaseAmount),
                                ("Scope adjustments", b => b.ScopeAdjustments),
                                ("Total", b => b.TotalAmount),
                            })
                            {
                                var bg = label == "Total" ? pal.Tint : "#FFFFFF";
                                h.Cell().Element(x => Box(x, bg, pal.Line)).Text("");
                                h.Cell().Element(x => Box(x, bg, pal.Line)).Text(label).Bold();
                                h.Cell().Element(x => Box(x, bg, pal.Line)).Text("");
                                foreach (var b in bids)
                                {
                                    h.Cell().Element(x => Box(x, bg, pal.Line)).Text(Money(v(b))).Bold();
                                }
                            }
                        });
                        foreach (var r in p.Rows)
                        {
                            var bg = r.Kind == "section" ? pal.Dark : r.Kind == "heading" ? pal.Pale : "#FFFFFF";
                            var fg = r.Kind == "section" ? Colors.White : Colors.Black;
                            var bold = r.Kind != "line";
                            tb.Cell().Element(x => Box(x, bg, pal.Line)).AlignRight().Text(r.No).FontColor(fg).Bw(bold);
                            tb.Cell().Element(x => Box(
                                x, bg, pal.Line)).PaddingLeft(r.Indent * 8).Text(r.Label).FontColor(fg).Bw(bold);
                            tb.Cell().Element(x => Box(
                                x, bg, pal.Line)).AlignCenter().Text(r.Desired ?? "").FontColor(fg).Bw(bold);
                            foreach (var b in bids)
                            {
                                r.Cells.TryGetValue(b.BidId, out var cell);
                                var cbg = FillHex(cell?.Colour) ?? bg;
                                var text = cell?.Value switch
                                {
                                    decimal d => r.Skip ? d.ToString("#,##0") : Money(d),
                                    string s => s,
                                    _ => "",
                                };
                                tb.Cell().Element(x => Box(
                                    x,
                                    cbg,
                                    pal.Line)).Text(text).FontColor(r.Skip && cell is not null
                                        ? pal.Skip
                                        : fg).Bw(bold);
                            }
                        }
                    });
                    page.Footer().AlignRight().Text(
                        x => { x.Span($"{p.Title} · Trade package · page ").FontSize(7).FontColor(Colors.Grey.Darken1);
                        x.CurrentPageNumber().FontSize(7).FontColor(Colors.Grey.Darken1); });
                });
        }).GeneratePdf();
        if (attachments.Count == 0)
        {
            return main;
        }
        // append the trade's PDFs ("Include in PDF"), one at a time so one damaged file doesn't stop the rest
        var tmp = Path.Combine(Path.GetTempPath(), "preconicai-pkg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var cur = Path.Combine(tmp, "0.pdf");
            File.WriteAllBytes(cur, main);
            var i = 0;
            foreach (var a in attachments)
            {
                var next = Path.Combine(tmp, $"{++i}.pdf");
                try { DocumentOperation.LoadFile(cur).MergeFile(a).Save(next);
                cur = next; }
                catch (Exception ex) { log?.LogWarning(
                    ex,
                    "Trade package: skipped an attachment that isn't a readable PDF ({File})",
                    Path.GetFileName(a)); }
            }
            return File.ReadAllBytes(cur);
        }
        finally { try { Directory.Delete(tmp, true); } catch { /* temp clean-up only */ } }
    }
    static TextBlockDescriptor Bw(this TextBlockDescriptor t, bool bold) => bold ? t.Bold() : t;
    static string Money(decimal? d) => d is null ? "" : d < 0 ? $"$ ({Math.Abs(d.Value):#,##0})" : $"$ {d:#,##0}";
    static IContainer Band(
        IContainer c,
        string bg) => c.Background(bg).Border(0.5f).BorderColor(bg).MinHeight(46).Padding(3);
    static IContainer Box(
        IContainer c,
        string bg,
        string line = "#A9C0B5") =>
            c.Background(bg).Border(0.5f).BorderColor(line).PaddingVertical(2).PaddingHorizontal(3);
}
