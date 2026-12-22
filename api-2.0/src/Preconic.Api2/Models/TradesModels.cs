using Dapper;
using Npgsql;
using Preconic.Calc;
using Preconic.Infrastructure;

namespace Preconic.Models;

// Request and response shapes for the trades endpoints (TradesController).

public sealed class BidDto
{
    public long BidId { get; set; }
    public long TradeId { get; set; }
    public int LaneNo { get; set; }
    public string BidderName { get; set; } = "";
    public long? PartnerId { get; set; }
    public string State { get; set; } = "";
    public bool IsPosted { get; set; }
    public bool IsCarried { get; set; }
    public decimal? BaseAmount { get; set; }
    public decimal ScopeAdjustments { get; set; }
    public decimal? TotalAmount { get; set; }
    public bool AddedByUser { get; set; }
    public string? BaseSource { get; set; }
    public string? Email { get; set; }
    public string? Contact { get; set; }
    public int? Rank { get; set; }
    public int RowRev { get; set; }
    public bool HiddenInScope { get; set; }
    public decimal? BuyoutSavings { get; set; }   // procurement analysis: anticipated buy savings ($)
}

public sealed class Benchmark
{
    public string CsiCode { get; set; } = "";
    public decimal LowPerSf { get; set; }
    public decimal MedianPerSf { get; set; }
    public decimal HighPerSf { get; set; }
    public int Projects { get; set; }
}

public sealed class TradeDto
{
    public long TradeId { get; set; }
    public long VersionId { get; set; }
    public string CsiCode { get; set; } = "";
    public long? CodeId { get; set; }
    public string TradeName { get; set; } = "";
    public int ScopeNo { get; set; }
    public long? KitId { get; set; }
    public long? EstimatorId { get; set; }
    public DateOnly? BidDueOn { get; set; }
    public decimal? LowestValue { get; set; }
    public decimal? CarriedValue { get; set; }
    public decimal Adjustment { get; set; }
    public decimal? BudgetValue { get; set; }
    public decimal? BudgetDelta { get; set; }
    public decimal? BuyoutPct { get; set; }
    public decimal? PlugAmount { get; set; }
    public decimal? BuyoutSavings { get; set; }
    public decimal? AnticipatedValue { get; set; }
    public string? ClientNote { get; set; }
    public string? TeamNote { get; set; }
    public int? SortOrder { get; set; }
    public int RowRev { get; set; }
    public DateTime ChangedAt { get; set; }
    public string? ChangedByName { get; set; }
    public bool ZonesFromScope { get; set; }
    public List<BidDto> Bids { get; set; } = [];
    public Dictionary<string, decimal> ZoneShares { get; set; } = [];
    public Benchmark? Benchmark { get; set; }
}

public sealed record NewTradeIn(
    string? CsiCode,
    string? TradeName,
    long? CodeId,
    decimal? BudgetValue,
    long? KitId,
    long? EstimatorId,
    DateOnly? BidDueOn);

public sealed class TradePatch
{
    public string? TradeName { get; set; }
    public string? CsiCode { get; set; }
    public long? CodeId { get; set; }
    public decimal? Adjustment { get; set; }
    public decimal? PlugAmount { get; set; }
    public bool? ClearPlug { get; set; }
    public decimal? BudgetValue { get; set; }
    public bool? ClearBudget { get; set; }
    public string? ClientNote { get; set; }
    public string? TeamNote { get; set; }
    public long? EstimatorId { get; set; }
    public DateOnly? BidDueOn { get; set; }
    public int? SortOrder { get; set; }
    public int? RowRev { get; set; }
    public string? ClientHash { get; set; }
}

public sealed record CarryIn(long? BidId, string? ClientHash);

public sealed record TradeBidIn(
    string? BidderName,
    long? PartnerId,
    decimal? BaseAmount,
    string? State,
    string? Email,
    string? Contact);

public sealed class BuyoutIn
{
    public decimal? BuyoutPct { get; set; }
    public decimal? AnticipatedValue { get; set; }
    public bool? Clear { get; set; }
    public string? ClientHash { get; set; }
}

public sealed class BidPatch
{
    public string? BidderName { get; set; }
    public decimal? BaseAmount { get; set; }
    public bool? ClearBase { get; set; }
    public string? State { get; set; }
    /// <summary>Procurement analysis: anticipated buy savings ($) for this bidder; ClearBuyout empties it.</summary>
    public decimal? BuyoutSavings { get; set; }
    public bool? ClearBuyout { get; set; }
    public int? RowRev { get; set; }
    public string? ClientHash { get; set; }
}

public sealed record ZonesIn(Dictionary<string, decimal> Shares);

public sealed record LanesIn(List<long>? Order, List<long>? Hidden);

public sealed record BudgetIn(string BudgetName, List<BudgetValueIn> Values);

public sealed record BudgetValueIn(string CsiCode, decimal Amount);

public sealed record CopyBudgetIn(long FromVersionId);
