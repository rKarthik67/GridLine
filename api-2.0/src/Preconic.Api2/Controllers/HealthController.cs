using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Preconic.Infrastructure;

namespace Preconic.Controllers;

/// <summary>Health checks used by the deploy scripts and load balancer. No sign-in needed.</summary>
[Tags("Health")]
public sealed class HealthController(Db db, IHostEnvironment env) : ApiControllerBase
{
    /// <summary>Database reachable, schema number, and (outside Production) the database name.</summary>
    [AllowAnonymous]
    [HttpGet("health")]
    public async Task<IActionResult> GetHealth()
    {
        await using var c = await db.Open();
        var schema = await c.ExecuteScalarAsync<int>("SELECT max(ChangeNo) FROM SchemaChange");
        // the database name is an operational detail: only shown outside Production
        var dbName = env.IsProduction()
            ? null
            : await c.ExecuteScalarAsync<string>("SELECT current_database()");
        return Ok(new
        {
            ok = true,
            schema,
            db = dbName,
            time = DateTime.UtcNow,
            version = typeof(Program).Assembly.GetName().Version?.ToString(3),
            backend = "2.0 (controllers)",
        });
    }

    /// <summary>The process is up (no database call).</summary>
    [AllowAnonymous]
    [HttpGet("health/live")]
    public IActionResult GetLive()
    {
        return Ok(new { ok = true });
    }
}
