using Dapper;
using Npgsql;
using Preconic.Calc;
using Preconic.Infrastructure;

namespace Preconic.Models;

// Request and response shapes for the precon endpoints (PreconController).

public sealed record PreconMemberIn(
    string? TeamGroup,
    long? StaffId,
    long? StaffRoleId,
    decimal? PostingRate,
    long? MoveAfterId,
    int? RowRev);

public sealed record TaskCell(long ActivityId, decimal Hours);

public sealed record TasksPut(List<long> ActivityIds, List<string>? Adhoc);

public sealed record PreconIdsIn(List<long> Ids);

public sealed class Row
{
    public long PreconMemberId { get; set; }
    public long? StaffId { get; set; }
    public string? StaffName { get; set; }
    public long? StaffRoleId { get; set; }
    public string? RoleName { get; set; }
    public string RoleLabel { get; set; } = "";
    public string TeamGroup { get; set; } = "corporate";
    public decimal SortKey { get; set; }
    public decimal PostingRate { get; set; }
    public decimal? QuotedRate { get; set; }
    public int RowRev { get; set; }
    public Dictionary<long, decimal> Hours { get; set; } = [];
    public decimal TotalHours { get; set; }
    public decimal Labour { get; set; }
    public bool IsTba => StaffId is null;
}
