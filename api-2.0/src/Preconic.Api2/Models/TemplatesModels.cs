using Dapper;
using Preconic.Infrastructure;

namespace Preconic.Models;

// Request and response shapes for the templates endpoints (TemplatesController).

public sealed record TemplateLineIn(string? Section, string? Text, bool? IsHeading, string? Desired, bool? SkipInAdjustments, int? Indent,
                            string? Kind, string? CsiCode, decimal? Qty, string? Uom, decimal? Rate, bool? IsBillable);

public sealed record TemplateIn(string? Name, string? Description, long? DivisionId, string? CsiCode, string? Area, bool? IsActive, bool? IsDefault,
                                int? RowRev, List<TemplateLineIn>? Lines, long? CopyFromId);
