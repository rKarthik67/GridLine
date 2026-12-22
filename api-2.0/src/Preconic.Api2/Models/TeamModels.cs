using Dapper;
using Npgsql;
using Preconic.Calc;
using Preconic.Infrastructure;

namespace Preconic.Models;

// Request and response shapes for the team endpoints (TeamController).

public sealed record TeamMemberIn(long? StaffId, long? StaffRoleId, string? RoleLabel, string? TeamGroup, decimal? HourlyCost, decimal? QuotedPct,
                              decimal? RelocationCost, string? Note, long? MoveAfterId, int? RowRev, bool? ClearStaff,
                              decimal? BuildHours, decimal? CloseoutHours);

public sealed record HoursIn(List<HourCell> Cells);

public sealed record HourCell(long WeekId, decimal Hours);

public sealed record MonthIn(int MonthNo, decimal Hours);

public sealed record PhaseHoursIn(string Phase, decimal Hours, int? Weeks);

public sealed record PerDiemIn(long? PlaceId, DateOnly? Start, DateOnly? End, string? Days, string? Kind, bool? Clear);

public sealed record ScheduleIn(DateOnly StartsOn, int PreconWeeks, int BuildWeeks, int CloseoutWeeks);

/// <summary>Schedule dates (was: Project setup dates). Preview = only report how many weeks would be added /
/// removed.</summary>
public sealed record DatesIn(
    DateOnly? PreconStartOn,
    DateOnly? PreconEndOn,
    DateOnly? BuildStartOn,
    DateOnly? BuildEndOn,
    DateOnly? CloseoutOn,
    decimal? SalaryEscalationPct,
    bool? Preview);

public sealed record WeekChange(string Phase, int Added, int Removed, decimal HoursLost);

public sealed record CrewSettingsIn(decimal? SalaryEscalationPct);

public sealed record ColumnsIn(List<string> Columns, bool? AllProjects, long? ProjectId);

public sealed record CostIn(string? Area, string? CategoryName, string? ItemName, decimal? Qty, string? UomCode, decimal? Rate,
                            bool? IsBillable, string? Note, string? CsiCode, int? RowRev);

public sealed record CostKitIn(long CostKitId);

public sealed record QuotedIn(string Area, decimal? QuotedPct, decimal? QuotedTotal);

public sealed record TeamIdsIn(List<long> Ids);
