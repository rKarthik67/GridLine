using System.Diagnostics;
using ClosedXML.Excel;
using Dapper;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using Preconic.Export;
using Preconic.Infrastructure;

namespace Preconic.Models;

// Request and response shapes for the exports endpoints (ExportsController).

public sealed class HeadRow
{
    public string ProjectNo { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public string? ClientName { get; set; }
    public string? City { get; set; }
    public string? StateCode { get; set; }
    public int VersionNo { get; set; }
    public string VersionLabel { get; set; } = "";
    public int GrossArea { get; set; }
}

public static class Recalc2 { public sealed class Z
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int Area { get; set; }
} }
