using ClosedXML.Excel;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Models;
using Preconic.Services;

namespace Preconic.Export;

/// <summary>
/// bid-board-view.xlsx: the Bid board laid out like the screen. Trade and picked value on the left, the Position
/// columns (budget, lowest, buyout), one cell per bid like the tiles (lane letter, bidder, amount, Picked / Lowest /
/// +x% / status) in the same colours, zone totals, plug and notes, the indirect costs and roll-up rows, and the
/// totals bar underneath. Always every column and every trade, whatever is switched on screen.
/// The flat one-value-per-cell export stays as bid-board.xlsx ("Bid board data").
/// </summary>
public static class BidBoardSheet
{
    public sealed class ZoneCol
    {
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Colour { get; set; }
        public decimal? FloorArea { get; set; }
    }

    public sealed class Model
    {
        public HeadRow Head { get; set; } = new();
        public List<TradeDto> Trades { get; set; } = [];
        public List<ZoneCol> Zones { get; set; } = [];
        /// <summary>Price roll-up lines after the trades (indirects, markups, contract total).</summary>
        public List<SummaryLine> Lines { get; set; } = [];
        public Dictionary<string, decimal?> Budgets { get; set; } = [];
    }

    const int WideSpread = 15, GoodCoverage = 3;
    static readonly string[] LetterColours =
        ["#27624d", "#0ea5e9", "#e11d74", "#16a34a", "#f59e0b", "#7c3aed", "#0891b2", "#db2777", "#65a30d", "#ea580c"];
    static readonly Dictionary<string, string> StateLabel = new()
    {
        ["invited"] = "Invited", ["bidding"] = "Bidding", ["posted"] = "Posted", ["late"] = "Late",
        ["incomplete"] = "Incomplete", ["notplansspecs"] = "Not plans & specs", ["undecided"] = "Undecided",
        ["disqualified"] = "DQ", ["declined"] = "Declined",
    };

    // the app's colours (app.css)
    static readonly XLColor Primary = XLColor.FromHtml("#27624D"), Ink = XLColor.FromHtml("#18221F"),
        Muted = XLColor.FromHtml("#646F68"), Line = XLColor.FromHtml("#E4E8E1"), Soft = XLColor.FromHtml("#EEF1EA"),
        Good = XLColor.FromHtml("#27624D"), Bad = XLColor.FromHtml("#B33632"), Warn = XLColor.FromHtml("#946211"),
        Accent = XLColor.FromHtml("#D8EF58"), AccentInk = XLColor.FromHtml("#283518"),
        PickedFill = XLColor.FromHtml("#F6FADF"), PickedBorder = XLColor.FromHtml("#BCD35A"),
        LowFill = XLColor.FromHtml("#E5F2EC"), NotPostedFill = XLColor.FromHtml("#F3F5EF"),
        UnresFill = XLColor.FromHtml("#FBEFEE"), HeadFill = XLColor.FromHtml("#F7F8F4");

    const string Money = "$#,##0;-$#,##0";
    const string Delta = "+$#,##0;-$#,##0;$0";
    const string DeltaLowest = "+$#,##0;-$#,##0;\"Lowest\"";

    public static async Task<byte[]> Xlsx(Work w, long versionId, HeadRow head)
    {
        var (input, _, budgets) = await Recalc.SummaryInput(w, versionId);
        var zones = (await ProjectService.Zones(w.C, versionId)).Select(z => new ZoneCol
        {
            Code = (string)z.zoneCode, Name = (string)z.zoneName, Colour = (string?)z.colour,
            FloorArea = z.floorArea is null ? null : Convert.ToDecimal(z.floorArea),
        }).ToList();
        return Build(new Model
        {
            Head = head,
            Trades = await TradeService.LoadTrades(w.C, w.Tx, versionId),
            Zones = zones,
            Lines = Rules.Summary(input).Where(l => l.Kind != "trades").ToList(),
            Budgets = budgets,
        });
    }

    public static byte[] Build(Model m)
    {
        var h = m.Head;
        var trades = m.Trades;
        decimal area = h.GrossArea;
        var maxB = Math.Max(1, trades.Select(t => t.Bids.Count).DefaultIfEmpty(0).Max());
        string[] metric = ["Budget", "Δ budget", "Lowest", "Δ to lowest", "Buyout %", "Buyout savings", "Anticipated contract value"];

        // column map
        const int cTrade = 1, cPicked = 2, cMetric = 3;
        var cBid = cMetric + metric.Length;
        var cZone = cBid + maxB;
        var cPlug = cZone + m.Zones.Count * 2;
        var lastCol = cPlug;

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Bid board");
        ws.Style.Font.SetFontName("Calibri").Font.SetFontSize(10).Font.SetFontColor(Ink);
        ws.ShowGridLines = false;

        // ---------------------------------------------------------------- title, stats
        ws.Cell(1, 1).Value = "Bid board";
        ws.Cell(1, 1).Style.Font.SetBold().Font.SetFontSize(16).Font.SetFontColor(Ink);
        var where = string.Join(", ", new[] { h.City, h.StateCode }.Where(x => !string.IsNullOrEmpty(x)));
        ws.Cell(2, 1).Value = $"{h.ProjectNo} · {h.ProjectName} · {h.VersionLabel}{(where.Length > 0 ? " · " + where : "")}"
            + $"{(h.GrossArea > 0 ? $" · {h.GrossArea:#,##0} SF" : "")} · exported {DateTime.Now:d MMM yyyy HH:mm}";
        ws.Cell(2, 1).Style.Font.SetFontColor(Muted);

        var postedOf = (TradeDto t) => t.Bids.Count(b => b.IsPosted);
        var picked = trades.Count(t => t.Bids.Any(b => b.IsCarried));
        var unresolved = trades.Count(t => t.CarriedValue is null);
        var covered = trades.Count(t => postedOf(t) >= GoodCoverage);
        var wide = trades.Count(t => (Spread(t) ?? 0) >= WideSpread);
        var stats = ws.Cell(3, 1).GetRichText();
        void Stat(string n, string label, XLColor? dot = null)
        {
            if (dot is not null)
            {
                stats.AddText("● ").SetFontColor(dot);
            }
            stats.AddText(n).SetBold();
            stats.AddText($" {label}     ").SetFontColor(Muted);
        }
        Stat(trades.Count.ToString(), "trades");
        Stat(picked.ToString(), "picked", Primary);
        Stat(unresolved.ToString(), "unresolved", Bad);
        Stat($"{covered}/{trades.Count}", $"with {GoodCoverage}+ bids");
        Stat(wide.ToString(), "wide spread");
        foreach (var r in new[] { 1, 2, 3 })
        {
            ws.Range(r, 1, r, Math.Min(lastCol, 8)).Merge();
        }

        // ---------------------------------------------------------------- header (two rows, grouped like the screen)
        const int g1 = 5, g2 = 6;
        void Group(int c1, int c2, string text, XLColor colour, string? sub = null)
        {
            var rg = ws.Range(g1, c1, g1, c2);
            if (c2 > c1)
            {
                rg.Merge();
            }
            var rt = ws.Cell(g1, c1).GetRichText();
            rt.AddText(text.ToUpperInvariant()).SetBold().SetFontColor(colour).SetFontSize(9);
            if (sub is not null)
            {
                rt.AddNewLine();
                rt.AddText(sub).SetFontColor(Muted).SetFontSize(8);
            }
            rg.Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Center).Alignment.SetVertical(XLAlignmentVerticalValues.Bottom)
                .Alignment.SetWrapText(true).Fill.SetBackgroundColor(HeadFill)
                .Border.SetBottomBorder(XLBorderStyleValues.Medium).Border.SetBottomBorderColor(colour);
        }
        void Tall(int c, string text, XLAlignmentHorizontalValues align = XLAlignmentHorizontalValues.Left)
        {
            var rg = ws.Range(g1, c, g2, c).Merge();
            ws.Cell(g1, c).Value = text;
            rg.Style.Font.SetBold().Font.SetFontSize(9).Font.SetFontColor(Muted).Fill.SetBackgroundColor(HeadFill)
                .Alignment.SetVertical(XLAlignmentVerticalValues.Bottom).Alignment.SetHorizontal(align)
                .Border.SetBottomBorder(XLBorderStyleValues.Thin).Border.SetBottomBorderColor(Line);
        }
        Tall(cTrade, "Trade");
        Tall(cPicked, "Picked value");
        Group(cMetric, cMetric + metric.Length - 1, "Position", Primary);
        Group(cBid, cBid + maxB - 1, "Bids · side by side", Primary);
        foreach (var (z, i) in m.Zones.Select((z, i) => (z, i)))
        {
            var zc = ZoneColour(z);
            Group(cZone + i * 2, cZone + i * 2 + 1, z.Name, zc, z.FloorArea is > 0 ? $"{z.FloorArea:#,##0} SF" : null);
        }
        Tall(cPlug, "Plug & notes");
        var sub2 = new List<(int col, string text)>();
        for (var i = 0; i < metric.Length; i++) sub2.Add((cMetric + i, metric[i]));
        for (var i = 0; i < maxB; i++) sub2.Add((cBid + i, $"Bid {i + 1}"));
        for (var i = 0; i < m.Zones.Count; i++) { sub2.Add((cZone + i * 2, "Total")); sub2.Add((cZone + i * 2 + 1, "$/SF")); }
        foreach (var (col, text) in sub2)
        {
            var c = ws.Cell(g2, col);
            c.Value = text;
            c.Style.Font.SetBold().Font.SetFontSize(9).Font.SetFontColor(Muted).Fill.SetBackgroundColor(HeadFill)
                .Alignment.SetHorizontal(col >= cBid && col < cZone ? XLAlignmentHorizontalValues.Left : XLAlignmentHorizontalValues.Right)
                .Alignment.SetWrapText(true).Alignment.SetVertical(XLAlignmentVerticalValues.Bottom)
                .Border.SetBottomBorder(XLBorderStyleValues.Thin).Border.SetBottomBorderColor(Line);
        }
        ws.Row(g1).Height = 30;
        ws.Row(g2).Height = 26;

        // ---------------------------------------------------------------- trade rows
        var row = g2 + 1;
        var tt = trades.Sum(t => t.CarriedValue ?? t.LowestValue ?? 0);
        foreach (var t in trades)
        {
            var posted = postedOf(t);
            var pk = t.Bids.FirstOrDefault(b => b.IsCarried);
            var cv = t.CarriedValue;
            var basis = cv ?? t.LowestValue ?? 0;
            var spread = Spread(t);

            // Trade: code · name, then coverage
            var trc = ws.Cell(row, cTrade).GetRichText();
            trc.AddText(t.CsiCode + "  ").SetFontColor(Muted).SetFontSize(9);
            trc.AddText(t.TradeName).SetBold();
            trc.AddNewLine();
            trc.AddText($"{posted}/{t.Bids.Count} bids").SetFontColor(Muted).SetFontSize(9);
            if (posted > 0 && posted < GoodCoverage && cv is null)
            {
                trc.AddText("  thin").SetFontColor(Bad).SetFontSize(9).SetBold();
            }
            if (spread is decimal sp)
            {
                trc.AddText($"  ±{sp:0}%").SetFontColor(sp >= WideSpread ? Warn : Muted).SetFontSize(9).SetBold(sp >= WideSpread);
            }

            // Picked value: amount, then who / plug, then $/SF against past projects
            var pv = ws.Cell(row, cPicked).GetRichText();
            if (cv is null)
            {
                pv.AddText("Unresolved").SetBold().SetFontColor(Bad);
            }
            else
            {
                pv.AddText(cv.Value.ToString("$#,##0")).SetBold().SetFontSize(11);
            }
            pv.AddNewLine();
            var who = t.PlugAmount is > 0
                ? pk is not null ? $"Plug · replaces {pk.BidderName}" : "Plug value"
                : pk is not null ? pk.BidderName + (t.Adjustment != 0 ? $" · adj {(t.Adjustment > 0 ? "+" : "")}{t.Adjustment:$#,##0;-$#,##0}" : "") : "No bid picked";
            pv.AddText(who).SetFontColor(Muted).SetFontSize(9);
            if (t.Benchmark is { } bm && area > 0 && cv is not null)
            {
                var psf = cv.Value / area;
                var outside = psf < bm.LowPerSf * 0.9m || psf > bm.HighPerSf * 1.1m;
                pv.AddNewLine();
                pv.AddText($"${psf:0.00}/SF {(outside ? "· outside past range" : $"· range ${bm.LowPerSf:0}–{bm.HighPerSf:0}")}")
                    .SetFontColor(outside ? Bad : Muted).SetFontSize(9);
            }

            // Position
            Num(ws.Cell(row, cMetric), t.BudgetValue, Money, Muted);
            if (t.BudgetValue is decimal bv)
            {
                var d = basis - bv;
                Num(ws.Cell(row, cMetric + 1), d, Delta, d > 0 ? Bad : Good);
            }
            else Dash(ws.Cell(row, cMetric + 1));
            Num(ws.Cell(row, cMetric + 2), t.LowestValue, Money);
            decimal? d2l = cv is not null && t.LowestValue is not null && (pk is not null || t.PlugAmount is > 0)
                ? Math.Round(cv.Value - t.LowestValue.Value, 2) : null;
            if (d2l is decimal dl)
            {
                Num(ws.Cell(row, cMetric + 3), dl, DeltaLowest, dl > 0 ? Warn : Good);
                if (dl == 0) ws.Cell(row, cMetric + 3).Style.Font.SetBold();
            }
            else Dash(ws.Cell(row, cMetric + 3));
            Num(ws.Cell(row, cMetric + 4), t.BuyoutPct, "0.0\"%\"");
            Num(ws.Cell(row, cMetric + 5), t.BuyoutSavings, Money, Good);
            Num(ws.Cell(row, cMetric + 6), t.AnticipatedValue, Money);

            // Bids, one tile per cell
            for (var bi = 0; bi < maxB; bi++)
            {
                var c = ws.Cell(row, cBid + bi);
                if (bi < t.Bids.Count) Tile(c, t, t.Bids[bi], posted);
            }

            // Zones
            for (var i = 0; i < m.Zones.Count; i++)
            {
                var z = m.Zones[i];
                var s = t.ZoneShares.GetValueOrDefault(z.Code);
                var v = basis * s;
                if (s != 0)
                {
                    Num(ws.Cell(row, cZone + i * 2), Math.Round(v), Money);
                    if (z.FloorArea is > 0) Num(ws.Cell(row, cZone + i * 2 + 1), v / z.FloorArea.Value, "0.00", Muted);
                    else Dash(ws.Cell(row, cZone + i * 2 + 1));
                }
                else { Dash(ws.Cell(row, cZone + i * 2)); Dash(ws.Cell(row, cZone + i * 2 + 1)); }
            }

            // Plug & notes
            var pc = ws.Cell(row, cPlug);
            if (t.PlugAmount is > 0 || !string.IsNullOrEmpty(t.ClientNote) || !string.IsNullOrEmpty(t.TeamNote))
            {
                var rt = pc.GetRichText();
                var first = true;
                void Next() { if (!first) rt.AddNewLine(); first = false; }
                if (t.PlugAmount is > 0) { Next(); rt.AddText($"Plug {t.PlugAmount:$#,##0}").SetBold().SetFontColor(Warn); }
                if (!string.IsNullOrEmpty(t.ClientNote)) { Next(); rt.AddText(t.ClientNote); }
                if (!string.IsNullOrEmpty(t.TeamNote)) { Next(); rt.AddText("Team: " + t.TeamNote).SetItalic().SetFontColor(Muted); }
            }
            else Dash(pc);

            var line = ws.Range(row, 1, row, lastCol);
            line.Style.Alignment.SetVertical(XLAlignmentVerticalValues.Top).Alignment.SetWrapText(true)
                .Border.SetBottomBorder(XLBorderStyleValues.Thin).Border.SetBottomBorderColor(Line);
            if (cv is null)
            {
                ws.Range(row, cTrade, row, cPicked).Style.Fill.SetBackgroundColor(UnresFill);
                ws.Cell(row, cTrade).Style.Border.SetLeftBorder(XLBorderStyleValues.Thick).Border.SetLeftBorderColor(Bad);
            }
            ws.Cell(row, cPicked).Style.Border.SetRightBorder(XLBorderStyleValues.Thin).Border.SetRightBorderColor(Line);
            ws.Row(row).Height = t.Benchmark is not null && cv is not null ? 46 : 34;
            row++;
        }

        // ---------------------------------------------------------------- indirect costs & roll-up
        var zoneShare = m.Zones.ToDictionary(z => z.Code,
            z => tt == 0 ? 0 : trades.Sum(t => (t.CarriedValue ?? t.LowestValue ?? 0) * t.ZoneShares.GetValueOrDefault(z.Code)) / tt);
        var sec = ws.Range(row, 1, row, lastCol);
        ws.Cell(row, 1).Value = "Indirect costs & roll-up";
        sec.Style.Font.SetBold().Font.SetFontColor(Primary).Fill.SetBackgroundColor(Soft)
            .Border.SetTopBorder(XLBorderStyleValues.Thin).Border.SetTopBorderColor(Primary);
        ws.Row(row).Height = 20;
        row++;
        foreach (var l in m.Lines)
        {
            var isCalc = l.Kind == "calculated";
            var isCt = l.Name.StartsWith("Contract total", StringComparison.OrdinalIgnoreCase);
            var nm = ws.Cell(row, cTrade).GetRichText();
            if (l.Kind == "custom") nm.AddText("Custom  ").SetFontColor(XLColor.FromHtml("#0EA5E9")).SetFontSize(9).SetBold();
            nm.AddText(l.Name).SetBold(isCalc || isCt);
            if (l.RatePct is decimal rp) nm.AddText($"   {rp:0.###}%").SetFontColor(Muted).SetFontSize(9);
            Num(ws.Cell(row, cPicked), l.Amount, Money);
            ws.Cell(row, cPicked).Style.Font.SetBold();
            var b = l.Code is null ? null : m.Budgets.GetValueOrDefault(l.Code);
            if (b is decimal bb)
            {
                Num(ws.Cell(row, cMetric), bb, Money, Muted);
                Num(ws.Cell(row, cMetric + 1), l.Amount - bb, Delta);
            }
            var src = isCalc ? "Calculated" : l.Kind == "cost" ? (l.Code == "genreq" ? "From Project overheads" : "From Precon services") : "";
            if (src.Length > 0)
            {
                ws.Cell(row, cBid).Value = src;
                ws.Cell(row, cBid).Style.Font.SetFontColor(Muted).Font.SetFontSize(9);
            }
            for (var i = 0; i < m.Zones.Count; i++)
            {
                var z = m.Zones[i];
                var v = l.Zones.TryGetValue(z.Code, out var zv) ? zv : l.Amount * zoneShare[z.Code];
                Num(ws.Cell(row, cZone + i * 2), Math.Round(v), Money);
                if (z.FloorArea is > 0) Num(ws.Cell(row, cZone + i * 2 + 1), v / z.FloorArea.Value, "0.00", Muted);
                else Dash(ws.Cell(row, cZone + i * 2 + 1));
            }
            var lr = ws.Range(row, 1, row, lastCol);
            lr.Style.Border.SetBottomBorder(XLBorderStyleValues.Hair).Border.SetBottomBorderColor(Line);
            if (isCalc) lr.Style.Fill.SetBackgroundColor(HeadFill);
            if (isCt)
            {
                lr.Style.Fill.SetBackgroundColor(Primary).Font.SetFontColor(XLColor.White).Font.SetBold();
                ws.Cell(row, cTrade).GetRichText().SetFontColor(XLColor.White).SetBold();
            }
            row++;
        }

        // ---------------------------------------------------------------- totals bar (the strip under the board)
        row++;
        var bd = trades.Sum(t => t.BudgetValue ?? 0);
        var lw = trades.Sum(t => t.LowestValue ?? 0);
        var bsav = trades.Sum(t => t.BuyoutSavings ?? 0);
        var contract = m.Lines.FirstOrDefault(l => l.Name.StartsWith("Contract total", StringComparison.OrdinalIgnoreCase))?.Amount;
        var bar = new (string label, decimal? value, string fmt, XLColor? colour)[]
        {
            ("Budget", bd, Money, null),
            ("Δ budget", tt - bd, Delta, tt - bd > 0 ? Bad : Good),
            ("Trades total", tt, Money, Primary),
            ("Δ to lowest", tt - lw, Delta, Warn),
            ("Lowest", lw, Money, null),
            ("Buyout savings", bsav, Money, Good),
            ("Anticipated trades total", tt - bsav, Money, null),
            ("Contract total", contract, Money, null),
            ("$/SF", area > 0 ? tt / area : null, "$0.00", null),
        };
        // label row + value row; laid across the first columns
        for (var i = 0; i < bar.Length; i++)
        {
            var col = i + 1;
            ws.Cell(row, col).Value = bar[i].label;
            ws.Cell(row, col).Style.Font.SetFontSize(9).Font.SetFontColor(Muted).Alignment.SetWrapText(true).Alignment.SetVertical(XLAlignmentVerticalValues.Bottom);
            Num(ws.Cell(row + 1, col), bar[i].value, bar[i].fmt, bar[i].colour);
            ws.Cell(row + 1, col).Style.Font.SetBold().Font.SetFontSize(12);
            ws.Range(row, col, row + 1, col).Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Left);
        }
        var barRange = ws.Range(row, 1, row + 1, bar.Length);
        barRange.Style.Fill.SetBackgroundColor(Soft);
        barRange.Style.Border.SetOutsideBorder(XLBorderStyleValues.Thin).Border.SetOutsideBorderColor(Line);
        ws.Row(row).Height = 24;
        ws.Row(row + 1).Height = 20;
        var lastRow = row + 1;

        // ---------------------------------------------------------------- widths, freeze, print
        ws.Column(cTrade).Width = 36;
        ws.Column(cPicked).Width = 24;
        for (var i = 0; i < metric.Length; i++) ws.Column(cMetric + i).Width = 13;
        for (var i = 0; i < maxB; i++) ws.Column(cBid + i).Width = 24;
        for (var i = 0; i < m.Zones.Count; i++) { ws.Column(cZone + i * 2).Width = 13; ws.Column(cZone + i * 2 + 1).Width = 8; }
        ws.Column(cPlug).Width = 34;
        ws.Column(cPlug).Style.Alignment.SetIndent(1);
        for (var c = cMetric; c < cBid; c++) ws.Column(c).Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Right);
        for (var c = cZone; c < cPlug; c++) ws.Column(c).Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Right);
        ws.Range(1, 1, 3, lastCol).Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Left);
        ws.Range(row, 1, row + 1, bar.Length).Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Left);
        ws.SheetView.Freeze(g2, cPicked);
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.PaperSize = XLPaperSize.TabloidPaper;
        ws.PageSetup.FitToPages(1, 0);
        ws.PageSetup.SetRowsToRepeatAtTop(g1, g2);
        ws.PageSetup.PrintAreas.Add(1, 1, lastRow, lastCol);
        ws.PageSetup.Margins.SetLeft(0.4).SetRight(0.4).SetTop(0.5).SetBottom(0.5);
        ws.PageSetup.Footer.Right.AddText($"{h.ProjectNo} v{h.VersionNo} bid board · page &P of &N");

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    /// <summary>One bid as a tile: "A  Bidder name  #2" over "amount  ✓ Picked | Lowest | +3.0% | status".</summary>
    static void Tile(IXLCell c, TradeDto t, BidDto b, int posted)
    {
        var isPosted = b.IsPosted && b.TotalAmount is not null;
        var low = isPosted && b.TotalAmount == t.LowestValue && posted > 1;
        var over = isPosted && t.LowestValue is > 0 ? (b.TotalAmount!.Value - t.LowestValue.Value) / t.LowestValue.Value * 100 : 0;
        var dq = b.State == "disqualified";
        var lc = XLColor.FromHtml(LetterColours[(Math.Max(1, b.LaneNo) - 1) % LetterColours.Length]);

        var rt = c.GetRichText();
        rt.AddText(((char)('A' + (Math.Max(1, b.LaneNo) - 1) % 26)).ToString() + "  ").SetBold().SetFontColor(lc);
        rt.AddText(b.BidderName + (b.AddedByUser ? "*" : "")).SetBold().SetFontColor(XLColor.FromHtml("#34453A"));
        if (isPosted && posted > 1 && b.Rank is int rk) rt.AddText($"  #{rk}").SetFontColor(Muted).SetFontSize(9);
        rt.AddNewLine();
        if (isPosted)
        {
            var am = rt.AddText(b.TotalAmount!.Value.ToString("$#,##0")).SetBold().SetFontSize(11)
                .SetFontColor(low && !b.IsCarried ? Primary : Ink);
            if (dq) am.SetStrikethrough();
        }
        else
        {
            rt.AddText(StateLabel.GetValueOrDefault(b.State, "Not posted")).SetFontColor(Muted).SetFontSize(9).SetBold();
        }
        if (b.IsCarried) rt.AddText("   ✓ Picked").SetBold().SetFontColor(AccentInk).SetFontSize(9);
        else if (low) rt.AddText("   Lowest").SetBold().SetFontColor(Primary).SetFontSize(9);
        else if (isPosted && b.State is not ("posted" or "invited")) rt.AddText("   " + StateLabel.GetValueOrDefault(b.State, b.State).ToUpperInvariant()).SetBold().SetFontColor(Warn).SetFontSize(8);
        else if (isPosted && over != 0) rt.AddText($"   +{over:0.0}%").SetFontColor(Warn).SetFontSize(9);

        c.Style.Alignment.SetIndent(1);
        c.Style.Border.SetLeftBorder(XLBorderStyleValues.Thick).Border.SetLeftBorderColor(lc);
        c.Style.Border.SetRightBorder(XLBorderStyleValues.Thin).Border.SetRightBorderColor(Line);
        if (b.IsCarried)
        {
            c.Style.Fill.SetBackgroundColor(PickedFill);
            c.Style.Border.SetTopBorder(XLBorderStyleValues.Thin).Border.SetTopBorderColor(PickedBorder)
                .Border.SetBottomBorder(XLBorderStyleValues.Thin).Border.SetBottomBorderColor(PickedBorder)
                .Border.SetRightBorderColor(PickedBorder);
        }
        else if (low) c.Style.Fill.SetBackgroundColor(LowFill);
        else if (!isPosted || dq) c.Style.Fill.SetBackgroundColor(NotPostedFill);
    }

    static decimal? Spread(TradeDto t)
    {
        var v = t.Bids.Where(b => b.IsPosted && b.TotalAmount is not null && b.State != "disqualified").Select(b => b.TotalAmount!.Value).ToList();
        if (v.Count < 2) return null;
        var lo = v.Min();
        return lo > 0 ? (v.Max() - lo) / lo * 100 : null;
    }

    static XLColor ZoneColour(ZoneCol z) => XLColor.FromHtml(string.IsNullOrWhiteSpace(z.Colour) ? "#27624d" : z.Colour);

    static void Num(IXLCell c, decimal? v, string fmt, XLColor? colour = null)
    {
        if (v is null) { Dash(c); return; }
        c.Value = v.Value;
        c.Style.NumberFormat.Format = fmt;
        if (colour is not null) c.Style.Font.SetFontColor(colour);
    }

    static void Dash(IXLCell c)
    {
        c.Value = "–";
        c.Style.Font.SetFontColor(XLColor.FromHtml("#B5BCB6"));
    }
}
