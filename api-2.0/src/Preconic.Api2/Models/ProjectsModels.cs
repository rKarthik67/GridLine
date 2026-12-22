using Dapper;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Live;

namespace Preconic.Models;

// Request and response shapes for the projects endpoints (ProjectsController).

public sealed class ProjectIn
{
    public string? ProjectName { get; set; }
    public string? ProjectNo { get; set; }
    public string? Stage { get; set; }
    public string? ClientName { get; set; }
    public string? ProjectType { get; set; }
    public string? ContractType { get; set; }
    public long? DivisionId { get; set; }
    public long? BranchId { get; set; }
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? StateCode { get; set; }
    public string? CountyName { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BidDueOn { get; set; }
    public string? CrmRef { get; set; }
    public long? EstimatorId { get; set; }
    public long? ManagerId { get; set; }
    public int? GrossArea { get; set; }
    public int? RowRev { get; set; }
}

public sealed class VersionRow
{
    public long VersionId { get; set; }
    public int VersionNo { get; set; }
    public string? VersionLabel { get; set; }
    public bool IsPrimary { get; set; }
    public string Status { get; set; } = "";
    public int GrossArea { get; set; }
    public decimal? BuildMonths { get; set; }
    public decimal FeePct { get; set; }
    public string? BaselineName { get; set; }
    public long? CopiedFromVersionId { get; set; }
    public DateTime CreatedAt { get; set; }
    public int RowRev { get; set; }
    public bool ZonesSetArea { get; set; }
    public string PrimaryAreaUnit { get; set; } = "SF";
    public string PrimaryUnitLabel { get; set; } = "N/A";
    public decimal TotalUnits { get; set; }
}

public sealed record FavIn(bool IsFavourite);

public sealed record CopyProjectIn(long VersionId, string? ProjectName);

public sealed record NewVersionIn(long? FromVersionId, string? VersionLabel);

public sealed record VersionPatch(
    string? VersionLabel,
    string? Status,
    int? GrossArea,
    decimal? BuildMonths,
    decimal? FeePct,
    string? BaselineName);

public sealed record ZoneIn(long? ZoneId, string? ZoneCode, string? ZoneName, int? FloorArea, decimal? UnitCount, string? UnitLabel, decimal? DefaultShare, string? Colour,
                            string? AreaUnit, bool? IsRemainder, bool? ExcludeFromTotal, decimal? ProjectReservePct, decimal? DesignReservePct, decimal? EscalationReservePct);

public sealed record ZonesPut(
    List<ZoneIn>? Zones,
    bool? ZonesSetArea,
    string? PrimaryAreaUnit,
    string? PrimaryUnitLabel,
    int? GrossArea);

public sealed record MarkupPut(
    string Code,
    decimal? RatePct,
    decimal? FixedAmount,
    decimal? BudgetAmount,
    bool? ClearFixed,
    bool? IsOff);

public sealed record ProjectMemberIn(long UserId, string Access);
