using Microsoft.AspNetCore.RateLimiting;
using Dapper;
using Preconic.Infrastructure;

namespace Preconic.Models;

// Request and response shapes for the auth endpoints (AuthController).

public sealed record LoginIn(string Email, string Password, bool? RememberMe);
