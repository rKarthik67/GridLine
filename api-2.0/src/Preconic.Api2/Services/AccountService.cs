using System.Text.RegularExpressions;
using Microsoft.AspNetCore.RateLimiting;
using Dapper;
using Preconic.Infrastructure;
using Preconic.Models;

namespace Preconic.Services;

/// <summary>Queries and helpers shared by the account endpoints and other parts of the API.</summary>
public static class AccountService
{
    internal static readonly Regex EmailRx = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled);

    /// <summary>A URL-safe handle from the company name, made unique with a number if needed.</summary>
    public static async Task<string> FreeSlug(Npgsql.NpgsqlConnection c, Npgsql.NpgsqlTransaction? t, string name)
    {
        var baseSlug = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (baseSlug.Length < 3)
        {
            baseSlug = "company-" + baseSlug;
        }
        baseSlug = baseSlug[..Math.Min(baseSlug.Length, 40)];
        var slug = baseSlug;
        for (var i = 2; await c.ExecuteScalarAsync<bool>("""
            SELECT EXISTS (SELECT 1 FROM Company WHERE Slug = @slug)
            """, new { slug }, t); i++)
        {
            slug = $"{baseSlug}-{i}";
        }
        return slug;
    }

    internal static readonly string[] Colours = [
        "#27624d",
        "#315c91",
        "#946211",
        "#b33632",
        "#586719",
        "#6a32d4",
        "#0e7490",
        "#be185d",
        "#7c2d12",
        "#4d7c0f",
    ];

    public static string Colour(string seed) => Colours[Math.Abs(seed.GetHashCode()) % Colours.Length];
}
