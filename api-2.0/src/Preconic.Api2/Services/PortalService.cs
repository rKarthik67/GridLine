using Microsoft.AspNetCore.SignalR;
using Dapper;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Live;
using Preconic.Models;

namespace Preconic.Services;

/// <summary>Queries and helpers shared by the portal endpoints and other parts of the API.</summary>
public static class PortalService
{
    internal static async Task<object> Invites(
        Npgsql.NpgsqlConnection c,
        Npgsql.NpgsqlTransaction? t,
        long tradeId) => await c.QueryAsync("""
            SELECT i.InviteId AS "inviteId", i.BidId AS "bidId", i.PartnerId AS "partnerId",
              tp.CompanyName AS "companyName", i.SentToEmail::text AS "email",
                   i.Status::text AS "status", i.Message AS "message", i.SentAt AS "sentAt", i.OpenedAt AS "openedAt",
                     i.SubmittedAt AS "submittedAt", i.ExpiresAt AS "expiresAt",
                   (SELECT s.SubmissionId FROM BidSubmission s WHERE s.InviteId = i.InviteId ORDER BY s.SubmissionId DESC LIMIT 1) AS "submissionId",
                   (SELECT s.Decision::text FROM BidSubmission s WHERE s.InviteId = i.InviteId ORDER BY s.SubmissionId DESC LIMIT 1) AS "decision"
            FROM BidInvite i
            JOIN TradePartner tp ON tp.PartnerId = i.PartnerId
            WHERE i.TradeId = @tradeId
            ORDER BY i.InviteId
            """, new { tradeId }, t);

    internal static async Task<InviteRow> Find(
        Npgsql.NpgsqlConnection c,
        string token,
        Npgsql.NpgsqlTransaction? t = null)
    {
        var inv = await c.QueryFirstOrDefaultAsync<InviteRow>("""
            SELECT i.InviteId, i.TradeId, tr.ProjectId, tr.VersionId, i.Status::text AS Status, p.ProjectName,
              tr.TradeName, tr.CsiCode, tp.CompanyName,
                   coalesce(tr.BidDueOn, p.BidDueOn) AS BidDueOn, i.Message, co.DisplayName AS Company
            FROM BidInvite i
            JOIN Trade tr ON tr.TradeId = i.TradeId
            JOIN Project p ON p.ProjectId = tr.ProjectId
            JOIN Company co ON co.CompanyId = p.CompanyId
            JOIN TradePartner tp ON tp.PartnerId = i.PartnerId
            WHERE i.TokenHash = @h AND i.ExpiresAt > now()
              AND i.Status NOT IN ('withdrawn','expired','declined') AND tr.ArchivedAt IS NULL
            """, new { h = Tokens.Hash(token) }, t);
        return inv ?? throw ApiException.NotFound("This bid link");
    }
}
