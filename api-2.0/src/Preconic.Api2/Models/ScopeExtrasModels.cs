using Dapper;
using Preconic.Infrastructure;

namespace Preconic.Models;

// Request and response shapes for the scope extras endpoints (ScopeExtrasController).

public sealed record QualIn(string? Kind, string? QualText, bool? ShowToClient, bool? ProjectWide, long? MoveAfterId);

public sealed record SetIn(long SetId);

public sealed record DocExportIn(bool ForExport);

public sealed record DocOrderIn(List<long>? Ids);

public sealed record ReqLineIn(
    long? AfterId,
    string? SectionName,
    string? LineText,
    string? Desired,
    bool? IsHeading,
    int? Count);

public sealed record ReqLinePatch(
    string? SectionName,
    string? LineText,
    string? Desired,
    bool? ClearDesired,
    bool? IsHeading,
    long? MoveAfterId);
