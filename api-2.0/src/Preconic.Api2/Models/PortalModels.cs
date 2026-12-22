using Microsoft.AspNetCore.SignalR;
using Dapper;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Live;

namespace Preconic.Models;

// Request and response shapes for the portal endpoints (PortalController).

public sealed record PortalInviteIn(
    long? BidId,
    long? PartnerId,
    string? BidderName,
    string? Email,
    string? Message,
    int? ExpiresDays);

public sealed record PortalAnswer(long LineId, string? Value);

public sealed record PortalIn(decimal? BaseAmount, string? Notes, List<PortalAnswer>? Answers);

public sealed record DecideIn(string Decision);

public sealed class InviteRow
{
    public long InviteId { get; set; }
    public long TradeId { get; set; }
    public long ProjectId { get; set; }
    public long VersionId { get; set; }
    public string Status { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public string TradeName { get; set; } = "";
    public string CsiCode { get; set; } = "";
    public string CompanyName { get; set; } = "";
    public DateOnly? BidDueOn { get; set; }
    public string? Message { get; set; }
    public string Company { get; set; } = "";
}
