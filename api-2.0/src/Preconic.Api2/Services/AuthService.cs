using Microsoft.AspNetCore.RateLimiting;
using Dapper;
using Preconic.Infrastructure;
using Preconic.Models;

namespace Preconic.Services;

/// <summary>Queries and helpers shared by the auth endpoints and other parts of the API.</summary>
public static class AuthService
{
    internal const int MaxFailed = 8;

    /// <summary>What the browser keeps about the signed-in person.</summary>
    public static object MeDto(CurrentUser me) => new
    {
        me.UserId, me.Name, me.Initials, me.Colour, me.Email, me.Roles, me.Capabilities,
        company = new
        {
            id = me.CompanyId,
            name = me.CompanyName,
            slug = me.CompanySlug,
            plan = me.CompanyPlan,
            trialEndsOn = me.TrialEndsOn,
            aiEnabled = me.CompanyAiEnabled,
        },
    };
}
