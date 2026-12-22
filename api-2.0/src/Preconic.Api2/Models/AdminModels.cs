using Dapper;
using Preconic.Infrastructure;

namespace Preconic.Models;

// Request and response shapes for the admin endpoints (AdminController).

public sealed record CompanyPatch(
    string? DisplayName,
    string? LegalName,
    string? HelpEmail,
    string? TimeZone,
    string? ProjectNoPrefix,
    int? NextProjectNo,
    string? BrandPrimary,
    string? BrandAccent);

public sealed record AdminInviteIn(string? Email, string? GivenName, string? FamilyName, string? Role);

public sealed record UserPatch(
    string? Role,
    bool? IsActive,
    string? GivenName,
    string? FamilyName,
    string? JobTitle,
    string? Colour);

public sealed record PartnerIn(
    string? CompanyName,
    string? Website,
    bool? IsPrequalified,
    DateOnly? PrequalExpires,
    string[]? DiverseTags,
    string? ContactName,
    string? ContactEmail,
    string? ContactPhone,
    string? City,
    string? StateCode,
    string[]? CsiCodes);

public sealed record StaffIn(
    string? FullName,
    string? WorkEmail,
    string? StaffNo,
    long? StaffRoleId,
    decimal? HourlyCost,
    decimal? BillRate,
    string? TeamGroup,
    bool? IsActive);

public sealed record RoleIn(string? RoleName, string? ShortName, short? Seniority, decimal? DefaultRate);

public sealed record TemplatePatch(string? Name, bool? IsActive, bool? IsDefault);
