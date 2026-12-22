using Dapper;
using Preconic.Calc;
using Preconic.Infrastructure;

namespace Preconic.Models;

// Request and response shapes for the pricing extras endpoints (PricingExtrasController).

public sealed record AltIn(
    string? Kind,
    string? Description,
    decimal? QuotedPct,
    string? Status,
    string? Comments,
    string? IncludeCode,
    bool? Included,
    int? RowRev);

public sealed record AltTradeIn(long OptionId, decimal? Amount, bool? ClearAmount, string? Note);

public sealed record PricingExtrasIdsIn(List<long> Ids, string? Status);

public sealed record SumIn(string? Kind, string? Description, long? TradeId, int? RowRev);

public sealed record SumTradeIn(bool Included);

public sealed record SumBulkIn(List<SumTradeKey> Items, bool Included);

public sealed record SumTradeKey(long SumId, long TradeId);

public sealed record ApplyIn(long TradeId, decimal Amount);

public sealed record UnitIn(
    string? Description,
    string? Unit,
    decimal? QuotedPct,
    string? Comments,
    string? IncludeCode,
    bool? Included,
    long? SelectTradeId,
    bool? ClearSelection,
    int? RowRev);

public sealed record UnitTradeIn(long UnitRateId, decimal? Price, bool? ClearPrice, string? Note);
