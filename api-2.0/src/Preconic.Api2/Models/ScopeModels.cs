using System.Text.Json;
using Dapper;
using Npgsql;
using Preconic.Calc;
using Preconic.Infrastructure;

namespace Preconic.Models;

// Request and response shapes for the scope endpoints (ScopeController).

public sealed class LineDto
{
    public long LineId { get; set; }
    public string Section { get; set; } = "";
    public decimal SortKey { get; set; }
    public bool IsHeading { get; set; }
    public string LineText { get; set; } = "";
    public string? Desired { get; set; }
    public bool SkipInAdjustments { get; set; }
    public int Indent { get; set; }
    public string? LineNote { get; set; }
    public long? ZoneId { get; set; }
    public long? RequirementLineId { get; set; }
    public long? SumId { get; set; }
    public int RowRev { get; set; }
}

public sealed class AnswerDto
{
    public long LineId { get; set; }
    public long BidId { get; set; }
    public string Kind { get; set; } = "blank";
    public decimal? Amount { get; set; }
    public string? AnswerText { get; set; }
    public string? Formula { get; set; }
    public string? CellColour { get; set; }
    public string? Note { get; set; }
    public string Source { get; set; } = "manual";
    public int RowRev { get; set; }
    public DateTime ChangedAt { get; set; }
    public string? ChangedByName { get; set; }
}

public sealed class AnswerPut
{
    public long LineId { get; set; }
    public long BidId { get; set; }
    /// <summary>What the user typed: Included / Excluded / Price / 25,000 / (500) / =62700+25000 / text. Empty clears
    /// the cell.</summary>
    public string? Value { get; set; }
    public string? CellColour { get; set; }
    public bool? ClearColour { get; set; }
    public string? Note { get; set; }
    public int? RowRev { get; set; }
}

public sealed record AnswersIn(List<AnswerPut> Items, string? ClientHash, bool? Force);

public sealed record NewScopeLineIn(
    long? AfterLineId,
    long? BeforeLineId,
    int? Count,
    string? Section,
    bool? IsHeading,
    string? LineText,
    string? Desired,
    int? Indent);

public sealed class LinePatch
{
    public string? LineText { get; set; }
    public string? Desired { get; set; }
    public bool? ClearDesired { get; set; }
    public bool? IsHeading { get; set; }
    public int? Indent { get; set; }
    public bool? SkipInAdjustments { get; set; }
    public string? LineNote { get; set; }
    public long? MoveAfterLineId { get; set; }
    public long? MoveBeforeLineId { get; set; }
    public int? RowRev { get; set; }
}

public sealed record KitIn(long KitId);

public sealed record EstimateRow(string? LineText, decimal? Qty, string? UomCode, decimal? UnitCost);
