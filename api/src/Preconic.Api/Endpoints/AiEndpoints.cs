using Dapper;
using Npgsql;
using Preconic.Infrastructure;

namespace Preconic.Endpoints;

/// <summary>
/// Preconic Assistant (RAG chat), phase 1: a proxy to the preconic-ai Python service (chat stream + chat
/// history: sessions list/open/rename/pin/delete and feedback) and two read-only
/// "AI view" endpoints that reshape numbers the app already computes (see docs/08-preconic-ai-rag-plan.md §9/§10).
/// Every endpoint here requires feature.ai + Company.AiEnabled + the 'ai.use' capability. /explain and
/// /rollup-explain are phase 2 and are not built here.
/// </summary>
public static class AiEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        // ------------------------------------------------------------------ chat proxy (SSE)
        api.MapPost("/ai/chat", async (HttpContext ctx, IConfiguration cfg, IHttpClientFactory http, Db db) =>
        {
            await using var c = await db.Open();
            var me = await RequireAi(ctx, c);
            var (baseUrl, secret) = AiServerConfig(cfg);
            var header = AiAuth.Header(me, secret);

            using var upstream = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}/chat")
            {
                Content = new StreamContent(ctx.Request.Body),
            };
            if (ctx.Request.ContentType is { Length: > 0 } ct) upstream.Content.Headers.TryAddWithoutValidation("Content-Type", ct);
            var auth = ctx.Request.Headers.Authorization.ToString();
            if (auth.Length > 0) upstream.Headers.TryAddWithoutValidation("Authorization", auth);
            upstream.Headers.TryAddWithoutValidation("X-Preconic-User", header);

            var client = http.CreateClient("preconic-ai");
            client.Timeout = TimeSpan.FromSeconds(130); // a little past the orchestrator's own 120 s answer timeout (plan §6)
            using var res = await client.SendAsync(upstream, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
            if (!res.IsSuccessStatusCode)
            {
                var body = await res.Content.ReadAsStringAsync(ctx.RequestAborted);
                throw new ApiException((int)res.StatusCode, body is { Length: > 0 } b ? b : "The AI service returned an error.", "ai_error");
            }

            // Stream the SSE body straight back, chunk by chunk, as it arrives — no buffering.
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no"; // nginx/other reverse proxies: don't buffer this response
            ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
            await using var upstreamBody = await res.Content.ReadAsStreamAsync(ctx.RequestAborted);
            var buffer = new byte[8192];
            int read;
            while ((read = await upstreamBody.ReadAsync(buffer.AsMemory(0, buffer.Length), ctx.RequestAborted)) > 0)
            {
                await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
        });

        // ------------------------------------------------------------------ chat history (the panel's history list)
        // Thin proxies to preconic-ai, which scopes every query to the signed company + user.
        api.MapGet("/ai/sessions", (HttpContext ctx, IConfiguration cfg, IHttpClientFactory http, Db db, long? projectId) =>
            Forward(ctx, cfg, http, db, HttpMethod.Get, projectId is long p ? $"/sessions?projectId={p}" : "/sessions"));
        api.MapGet("/ai/sessions/{id:guid}", (Guid id, HttpContext ctx, IConfiguration cfg, IHttpClientFactory http, Db db) =>
            Forward(ctx, cfg, http, db, HttpMethod.Get, $"/sessions/{id}"));
        api.MapPatch("/ai/sessions/{id:guid}", (Guid id, HttpContext ctx, IConfiguration cfg, IHttpClientFactory http, Db db) =>
            Forward(ctx, cfg, http, db, HttpMethod.Patch, $"/sessions/{id}"));
        api.MapDelete("/ai/sessions/{id:guid}", (Guid id, HttpContext ctx, IConfiguration cfg, IHttpClientFactory http, Db db) =>
            Forward(ctx, cfg, http, db, HttpMethod.Delete, $"/sessions/{id}"));
        api.MapPost("/ai/feedback", (HttpContext ctx, IConfiguration cfg, IHttpClientFactory http, Db db) =>
            Forward(ctx, cfg, http, db, HttpMethod.Post, "/feedback"));

        // ------------------------------------------------------------------ AI view endpoints (plan §10) — phase 1 only
        api.MapGet("/ai/projects/{id:long}/summary", async (long id, HttpContext ctx, Db db) =>
        {
            await using var c = await db.Open();
            var me = await RequireAi(ctx, c);
            var s = await Access.Project(c, null, me, id, "viewer");
            return await ProjectSummaryDto(c, id, s.VersionId);
        });

        api.MapGet("/ai/trades/{id:long}/summary", async (long id, HttpContext ctx, Db db) =>
        {
            await using var c = await db.Open();
            var me = await RequireAi(ctx, c);
            await Access.Trade(c, me, id, "viewer");
            return await TradeSummaryDto(c, id);
        });
    }

    /// <summary>
    /// The three AI gates every endpoint here shares: feature.ai is on, the caller's company opted in
    /// (Company.AiEnabled), and the caller has 'ai.use'. A disabled feature/company looks like "not found",
    /// the same convention Access.* uses for things outside a company's reach; a missing capability is 403.
    /// Platform admins (CompanyId = 0) never get the assistant — it would see across every company (plan §11.2).
    /// </summary>
    static async Task<CurrentUser> RequireAi(HttpContext ctx, NpgsqlConnection c)
    {
        var me = ctx.Me();
        if (me.CompanyId == 0 || !me.CompanyAiEnabled) throw ApiException.NotFound("AI chat");
        me.Require("ai.use");
        var on = await c.ExecuteScalarAsync<string?>("SELECT SettingValue::text FROM Setting WHERE SettingKey = 'feature.ai'") == "true";
        if (!on) throw ApiException.NotFound("AI chat");
        return me;
    }

    /// <summary>
    /// Forwards a small JSON request to preconic-ai with the signed user header and returns its JSON reply.
    /// 401/404 from the AI service become this API's normal not-found; 400 keeps its message; anything else is a 502.
    /// </summary>
    static async Task<IResult> Forward(HttpContext ctx, IConfiguration cfg, IHttpClientFactory http, Db db, HttpMethod method, string path)
    {
        await using var c = await db.Open();
        var me = await RequireAi(ctx, c);
        var (baseUrl, secret) = AiServerConfig(cfg);
        using var req = new HttpRequestMessage(method, $"{baseUrl.TrimEnd('/')}{path}");
        req.Headers.TryAddWithoutValidation("X-Preconic-User", AiAuth.Header(me, secret));
        if (method == HttpMethod.Post || method == HttpMethod.Patch)
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync(ctx.RequestAborted);
            if (body.Length > 20_000) throw ApiException.Bad("Request is too large.");
            req.Content = new StringContent(body.Length == 0 ? "{}" : body, System.Text.Encoding.UTF8, "application/json");
        }
        var client = http.CreateClient("preconic-ai");
        HttpResponseMessage res;
        try { res = await client.SendAsync(req, ctx.RequestAborted); }
        catch (HttpRequestException) { throw new ApiException(503, "Can't reach the AI assistant service right now.", "ai_unreachable"); }
        using (res)
        {
            var text = await res.Content.ReadAsStringAsync(ctx.RequestAborted);
            if (res.IsSuccessStatusCode) return Results.Content(text, "application/json");
            if (res.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Unauthorized) throw ApiException.NotFound("Conversation");
            if (res.StatusCode == System.Net.HttpStatusCode.BadRequest) throw ApiException.Bad(Detail(text) ?? "The AI service rejected the request.");
            throw new ApiException(502, "The AI service returned an error.", "ai_error");
        }
    }

    /// <summary>FastAPI errors look like {"detail": "..."}.</summary>
    static string? Detail(string json)
    {
        try { using var d = System.Text.Json.JsonDocument.Parse(json); return d.RootElement.TryGetProperty("detail", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>Ai:Enabled is the instance-wide switch (docker-compose's Ai__Enabled); BaseUrl/SharedSecret must also be set.</summary>
    static (string baseUrl, string secret) AiServerConfig(IConfiguration cfg)
    {
        if (!cfg.GetValue("Ai:Enabled", false)) throw new ApiException(503, "The AI assistant isn't turned on for this server.", "ai_disabled");
        var baseUrl = cfg["Ai:BaseUrl"];
        var secret = cfg["Ai:SharedSecret"];
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(secret))
            throw new ApiException(503, "The AI assistant isn't fully configured on this server (Ai:BaseUrl / Ai:SharedSecret).", "ai_unconfigured");
        return (baseUrl, secret);
    }

    sealed class ProjectHeadRow
    {
        public long ProjectId { get; set; } public string ProjectNo { get; set; } = ""; public string ProjectName { get; set; } = ""; public string? Stage { get; set; }
        public string? ClientName { get; set; } public string? ProjectType { get; set; } public string? City { get; set; } public string? StateCode { get; set; } public DateOnly? BidDueOn { get; set; }
        public long? VersionId { get; set; } public int? VersionNo { get; set; } public string? VersionLabel { get; set; } public int GrossAreaSf { get; set; }
        public int VersionCount { get; set; } public int TradeCount { get; set; } public int TradesCarriedCount { get; set; } public decimal? TradesTotalUsd { get; set; } public decimal? RollupTotalUsd { get; set; }
    }
    sealed class ProjectDatesRow
    {
        public string? PreconStartOn { get; set; } public string? PreconEndOn { get; set; } public string? BuildStartOn { get; set; } public string? BuildEndOn { get; set; } public string? CloseoutOn { get; set; }
    }

    /// <summary>
    /// Project header, status, key dates, roll-up total, budget and variance, counts, and the top 5 trades by
    /// variance — reshaped from ProjectSummary (the same view /api/projects uses) and TradeEndpoints.LoadTrades
    /// (the same rows Bid board uses), never recomputed. Amounts are in USD, matching the screens exactly.
    /// </summary>
    static async Task<object> ProjectSummaryDto(NpgsqlConnection c, long projectId, long versionId)
    {
        var head = await c.QueryFirstOrDefaultAsync<ProjectHeadRow>("""
            SELECT s.ProjectId, s.ProjectNo, s.ProjectName, s.Stage::text AS Stage, s.ClientName, s.ProjectType, s.City, s.StateCode, s.BidDueOn,
                   s.PrimaryVersionId AS VersionId, s.PrimaryVersionNo AS VersionNo, s.PrimaryVersionLabel AS VersionLabel, coalesce(s.GrossArea, 0) AS GrossAreaSf,
                   s.Versions AS VersionCount, s.Trades AS TradeCount, s.TradesCarried AS TradesCarriedCount, s.TradesTotal AS TradesTotalUsd, s.ContractTotal AS RollupTotalUsd
            FROM ProjectSummary s WHERE s.ProjectId = @projectId
            """, new { projectId }) ?? throw ApiException.NotFound("Project");
        var dates = await c.QueryFirstAsync<ProjectDatesRow>("""
            SELECT to_char(PreconStartOn,'YYYY-MM-DD') AS PreconStartOn, to_char(PreconEndOn,'YYYY-MM-DD') AS PreconEndOn,
                   to_char(BuildStartOn,'YYYY-MM-DD') AS BuildStartOn, to_char(BuildEndOn,'YYYY-MM-DD') AS BuildEndOn, to_char(CloseoutOn,'YYYY-MM-DD') AS CloseoutOn
            FROM Project WHERE ProjectId = @projectId
            """, new { projectId });
        var status = versionId == 0 ? null : await c.ExecuteScalarAsync<string?>("SELECT Status FROM ProjectVersion WHERE VersionId = @versionId", new { versionId });
        var trades = versionId == 0 ? new List<TradeEndpoints.TradeDto>() : await TradeEndpoints.LoadTrades(c, null, versionId);
        var budgetTotalUsd = trades.Sum(t => t.BudgetValue);
        var varianceUsd = trades.Sum(t => t.BudgetDelta);
        var scopeGaps = trades.Count(t => t.CarriedValue is null && t.PlugAmount is null);
        var topVarianceTrades = trades.Where(t => t.BudgetDelta is not null).OrderByDescending(t => Math.Abs(t.BudgetDelta!.Value)).Take(5)
            .Select(t => new { t.TradeId, t.CsiCode, t.TradeName, carriedAmountUsd = t.CarriedValue, budgetAmountUsd = t.BudgetValue, varianceUsd = t.BudgetDelta })
            .ToList();
        return new
        {
            head.ProjectId, head.ProjectNo, head.ProjectName, head.Stage, head.ClientName, head.ProjectType, head.City, head.StateCode,
            version = new { head.VersionId, head.VersionNo, head.VersionLabel, status },
            keyDates = new { head.BidDueOn, dates.PreconStartOn, dates.PreconEndOn, dates.BuildStartOn, dates.BuildEndOn, dates.CloseoutOn },
            grossAreaSf = head.GrossAreaSf,
            rollupTotalUsd = head.RollupTotalUsd,
            budgetAmountUsd = budgetTotalUsd,
            varianceUsd,
            counts = new { versions = head.VersionCount, trades = head.TradeCount, tradesCarried = head.TradesCarriedCount, scopeGaps },
            topVarianceTrades,
        };
    }

    /// <summary>
    /// One trade: every bidder's base/adjustments/total, the lowest bid, the carried bid and a human-readable
    /// carry reason. There's no stored "why was this carried" column, so the reason is derived: the carried
    /// bid is compared to the lowest compliant bid, and a plug amount is called out when there's no carried bid.
    /// Reused data, not new numbers — the same TradeEndpoints.LoadTrades rows Bid board and scope match use.
    /// </summary>
    static async Task<object> TradeSummaryDto(NpgsqlConnection c, long tradeId)
    {
        var t = await TradeEndpoints.One(c, null, tradeId);
        var lowest = t.Bids.Where(b => b.IsPosted && b.State != "disqualified" && b.TotalAmount is not null).OrderBy(b => b.TotalAmount).FirstOrDefault();
        var carried = t.Bids.FirstOrDefault(b => b.IsCarried);
        var who = t.ChangedByName is { Length: > 0 } ? $" (last changed by {t.ChangedByName})" : "";
        var carryReason =
            t.PlugAmount is > 0 && carried is not null ? $"A plug amount of ${t.PlugAmount:N0} is used as the trade value; it replaces the picked bid from {carried.BidderName}." :
            t.PlugAmount is > 0 ? $"No bid carried — a plug amount of ${t.PlugAmount:N0} is used instead." :
            carried is null ? "No bid has been carried yet." :
            lowest is not null && carried.BidId == lowest.BidId ? "Lowest compliant bid." :
            lowest is not null ? $"Manual carry — {carried.BidderName} was picked over the lower bid from {lowest.BidderName}{who}." :
            $"Manual carry — {carried.BidderName}{who}.";
        return new
        {
            tradeId = t.TradeId, t.CsiCode, t.TradeName,
            budgetAmountUsd = t.BudgetValue, varianceUsd = t.BudgetDelta, lowestAmountUsd = t.LowestValue, carriedAmountUsd = t.CarriedValue,
            plugAmountUsd = t.PlugAmount, adjustmentUsd = t.Adjustment,
            buyoutSavingsUsd = t.BuyoutSavings, buyoutPct = t.BuyoutPct, anticipatedContractValueUsd = t.AnticipatedValue,
            carriedBidId = carried?.BidId, carriedBidderName = carried?.BidderName, carryReason,
            bidders = t.Bids.Select(b => new
            {
                bidId = b.BidId, bidderName = b.BidderName, state = b.State, isCarried = b.IsCarried,
                baseAmountUsd = b.BaseAmount, adjustmentsUsd = b.ScopeAdjustments, totalAmountUsd = b.TotalAmount, rank = b.Rank,
                anticipatedBuySavingsUsd = b.BuyoutSavings,
            }),
        };
    }
}
