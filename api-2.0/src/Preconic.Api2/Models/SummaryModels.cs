using Dapper;
using Preconic.Calc;
using Preconic.Infrastructure;

namespace Preconic.Models;

// Request and response shapes for the summary endpoints (SummaryController).

public sealed record SummaryIndirectIn(
    string? ItemName,
    decimal? Amount,
    bool? OutsideFee,
    short? SortOrder,
    string? Description,
    bool? IsOff);

/// <summary>Fee carve-outs (was: fee exclusions) and bid total options for a version.</summary>
public sealed record CarveOutsIn(
    bool? ApplyFeeExcludes,
    List<string>? FeeExcludes,
    bool? ExcludeGenreqFromDirect,
    List<string>? ReservePrecon,
    List<string>? ReserveGenconds,
    decimal? FeePct);

public sealed class BuyoutTotals
{
    public decimal Savings { get; set; }
    public int Trades { get; set; }
}
