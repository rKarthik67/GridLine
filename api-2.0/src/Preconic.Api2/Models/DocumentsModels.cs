using Dapper;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Proposal;

namespace Preconic.Models;

// Request and response shapes for the documents endpoints (DocumentsController).

public sealed record DecideItem(long SuggestionId, string Decision);

public sealed record ReadingDecideIn(List<DecideItem>? Items, string? All, bool? ApplyBase);
