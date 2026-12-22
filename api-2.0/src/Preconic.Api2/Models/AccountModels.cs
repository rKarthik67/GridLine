using System.Text.RegularExpressions;
using Microsoft.AspNetCore.RateLimiting;
using Dapper;
using Preconic.Infrastructure;

namespace Preconic.Models;

// Request and response shapes for the account endpoints (AccountController).

public sealed record SignupIn(
    string? CompanyName,
    string? GivenName,
    string? FamilyName,
    string? Email,
    string? Password,
    string? ProjectNoPrefix);

public sealed record ForgotIn(string? Email);

public sealed record ResetIn(string? Token, string? Password);

public sealed record AcceptIn(string? Token, string? Password, string? GivenName, string? FamilyName);

public sealed record ChangeIn(string? CurrentPassword, string? NewPassword);
