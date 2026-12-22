using Dapper;
using Npgsql;
using Preconic.Infrastructure;

namespace Preconic.Models;

// Request and response shapes for the AI endpoints (AiController).

public sealed class ProjectHeadRow
{
    public long ProjectId { get; set; }
    public string ProjectNo { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public string? Stage { get; set; }
    public string? ClientName { get; set; }
    public string? ProjectType { get; set; }
    public string? City { get; set; }
    public string? StateCode { get; set; }
    public DateOnly? BidDueOn { get; set; }
    public long? VersionId { get; set; }
    public int? VersionNo { get; set; }
    public string? VersionLabel { get; set; }
    public int GrossAreaSf { get; set; }
    public int VersionCount { get; set; }
    public int TradeCount { get; set; }
    public int TradesCarriedCount { get; set; }
    public decimal? TradesTotalUsd { get; set; }
    public decimal? RollupTotalUsd { get; set; }
}

public sealed class ProjectDatesRow
{
    public string? PreconStartOn { get; set; }
    public string? PreconEndOn { get; set; }
    public string? BuildStartOn { get; set; }
    public string? BuildEndOn { get; set; }
    public string? CloseoutOn { get; set; }
}
