using Microsoft.AspNetCore.Mvc;
using Dapper;
using Npgsql;
using Preconic.Infrastructure;
using Preconic.Models;
using Preconic.Services;

namespace Preconic.Controllers;

/// <summary>
/// Preconic Assistant (RAG chat), phase 1: a proxy to the preconic-ai Python service (chat stream + chat
/// history: sessions list/open/rename/pin/delete and feedback) and two read-only
/// "AI view" endpoints that reshape numbers the app already computes (see docs/08-preconic-ai-rag-plan.md §9/§10).
/// Every endpoint here requires feature.ai + Company.AiEnabled + the 'ai.use' capability. /explain and
/// /rollup-explain are phase 2 and are not built here.
/// </summary>
[Tags("AI chat")]
public sealed class AiController(IConfiguration cfg, IHttpClientFactory http, Db db) : ApiControllerBase
{
    // ------------------------------------------------------------------ chat proxy (SSE)
    [HttpPost("ai/chat")]
    public async Task Chat()
    {
        await using var c = await db.Open();
        var me = await AiService.RequireAi(HttpContext, c);
        var (baseUrl, secret) = AiService.AiServerConfig(cfg);
        var header = AiAuth.Header(me, secret);

        using var upstream = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}/chat")
        {
            Content = new StreamContent(HttpContext.Request.Body),
        };
        if (HttpContext.Request.ContentType is { Length: > 0 } ct)
        {
            upstream.Content.Headers.TryAddWithoutValidation("Content-Type", ct);
        }
        var auth = HttpContext.Request.Headers.Authorization.ToString();
        if (auth.Length > 0)
        {
            upstream.Headers.TryAddWithoutValidation("Authorization", auth);
        }
        upstream.Headers.TryAddWithoutValidation("X-Preconic-User", header);

        var client = http.CreateClient("preconic-ai");
        // a little past the orchestrator's own 120 s answer timeout (plan §6)
        client.Timeout = TimeSpan.FromSeconds(130);
        using var res = await client.SendAsync(
            upstream, HttpCompletionOption.ResponseHeadersRead, HttpContext.RequestAborted);
        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(HttpContext.RequestAborted);
            throw new ApiException(
                (int)res.StatusCode, body is { Length: > 0 } b ? b : "The AI service returned an error.", "ai_error");
        }

        // Stream the SSE body straight back, chunk by chunk, as it arrives — no buffering.
        HttpContext.Response.StatusCode = StatusCodes.Status200OK;
        HttpContext.Response.ContentType = "text/event-stream";
        HttpContext.Response.Headers.CacheControl = "no-cache";
        // nginx/other reverse proxies: don't buffer this response
        HttpContext.Response.Headers["X-Accel-Buffering"] = "no";
        HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
        await using var upstreamBody = await res.Content.ReadAsStreamAsync(HttpContext.RequestAborted);
        var buffer = new byte[8192];
        int read;
        while ((read = await upstreamBody.ReadAsync(buffer.AsMemory(0, buffer.Length), HttpContext.RequestAborted)) > 0)
        {
            await HttpContext.Response.Body.WriteAsync(buffer.AsMemory(0, read), HttpContext.RequestAborted);
            await HttpContext.Response.Body.FlushAsync(HttpContext.RequestAborted);
        }
    }

    // ------------------------------------------------------------------ chat history (the panel's history list)
    // Thin proxies to preconic-ai, which scopes every query to the signed company + user.
    [HttpGet("ai/sessions")]
    public async Task<IActionResult> GetChatSessions([FromQuery] long? projectId)
    {
        return Reply(await AiService.Forward(
            HttpContext,
            cfg,
            http,
            db,
            HttpMethod.Get,
            projectId is long p ? $"/sessions?projectId={p}" : "/sessions"));
    }

    [HttpGet("ai/sessions/{id:guid}")]
    public async Task<IActionResult> GetChatSession(Guid id)
    {
        return Reply(await AiService.Forward(HttpContext, cfg, http, db, HttpMethod.Get, $"/sessions/{id}"));
    }

    [HttpPatch("ai/sessions/{id:guid}")]
    public async Task<IActionResult> UpdateChatSession(Guid id)
    {
        return Reply(await AiService.Forward(HttpContext, cfg, http, db, HttpMethod.Patch, $"/sessions/{id}"));
    }

    [HttpDelete("ai/sessions/{id:guid}")]
    public async Task<IActionResult> DeleteChatSession(Guid id)
    {
        return Reply(await AiService.Forward(HttpContext, cfg, http, db, HttpMethod.Delete, $"/sessions/{id}"));
    }

    [HttpPost("ai/feedback")]
    public async Task<IActionResult> SendFeedback()
    {
        return Reply(await AiService.Forward(HttpContext, cfg, http, db, HttpMethod.Post, "/feedback"));
    }

    // ------------------------------------------------------------------ AI view endpoints (plan §10) — phase 1 only
    [HttpGet("ai/projects/{id:long}/summary")]
    public async Task<IActionResult> GetProjectSummary(long id)
    {
        await using var c = await db.Open();
        var me = await AiService.RequireAi(HttpContext, c);
        var s = await Access.Project(c, null, me, id, "viewer");
        return Reply(await AiService.ProjectSummaryDto(c, id, s.VersionId));
    }

    [HttpGet("ai/trades/{id:long}/summary")]
    public async Task<IActionResult> GetTradeSummary(long id)
    {
        await using var c = await db.Open();
        var me = await AiService.RequireAi(HttpContext, c);
        await Access.Trade(c, me, id, "viewer");
        return Reply(await AiService.TradeSummaryDto(c, id));
    }
}
