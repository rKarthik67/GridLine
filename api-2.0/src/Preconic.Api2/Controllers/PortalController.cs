using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Dapper;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Live;
using Preconic.Models;
using Preconic.Services;

namespace Preconic.Controllers;

/// <summary>Bid portal: send a sub a private link; they answer the scope online; the estimator reviews and accepts it
/// into the lane.</summary>
[Tags("Bid portal")]
public sealed class PortalController(Db db, IHubContext<ProjectHub> hub) : ApiControllerBase
{
    [HttpGet("trades/{id:long}/invites")]
    public async Task<IActionResult> GetInvites(long id)
    {
        await using var c = await db.Open();
        await Access.Trade(c, HttpContext.Me(), id);
        return Reply(await PortalService.Invites(c, null, id));
    }

    [HttpPost("trades/{id:long}/invites")]
    public async Task<IActionResult> SendInvite(long id, [FromBody] PortalInviteIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        w.User.Require("invite.send");
        var s = await Access.Trade(w, id);
        var bidId = body.BidId ?? await TradeService.AddBid(
            w, id, new TradeBidIn(body.BidderName, body.PartnerId, null, "invited", body.Email, null), "portal");
        var bid = await w.One<(long partnerId, string? email)>("""
            SELECT b.PartnerId,
              coalesce(pp.Email::text,
                (SELECT x.Email::text FROM PartnerPerson x WHERE x.PartnerId = b.PartnerId AND x.Email IS NOT NULL ORDER BY x.IsPrimary DESC LIMIT 1))
            FROM Bid b
            LEFT JOIN PartnerPerson pp ON pp.PersonId = b.PersonId
            WHERE b.BidId = @bidId AND b.TradeId = @id AND b.ArchivedAt IS NULL
            """, new { bidId, id });
        if (bid.partnerId == 0)
        {
            throw ApiException.Bad("That bid is not on this trade.");
        }
        var email = body.Email?.Trim() ?? bid.email;
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
        {
            throw ApiException.Bad("Enter the sub's email address.");
        }
        var token = Tokens.New();
        var inviteId = await w.Scalar<long>(
            """
            INSERT INTO BidInvite (TradeId, BidId, PartnerId, SentToEmail, TokenHash, Status, Message, SentAt,
              ExpiresAt, SentBy)
            VALUES (@id, @bidId, @p, @email::citext, @h, 'sent', @msg, now(), now() + make_interval(days => @days),
              @u)
            RETURNING InviteId
            """,
            new
            {
                id,
                bidId,
                p = bid.partnerId,
                email,
                h = Tokens.Hash(token),
                msg = body.Message,
                days = Math.Clamp(body.ExpiresDays ?? 21, 1, 120),
                u = w.User.UserId,
            });
        await w.Exec("UPDATE Bid SET State = 'bidding' WHERE BidId = @bidId AND State = 'invited'", new { bidId });
        await w.Log(s.ProjectId, s.VersionId, "invite.send", "invite", inviteId, after: new { email, bidId });
        await w.Commit();
        return Ok(new
        {
            inviteId,
            bidId,
            token,
            link = $"/bid/{token}",
            email,
            invites = await PortalService.Invites(w.C, null, id),
        });
    }

    [HttpPost("invites/{id:long}/resend")]
    public async Task<IActionResult> ResendInvite(long id)
    {
        await using var w = await Work.Begin(HttpContext);
        w.User.Require("invite.send");
        var tradeId = await w.Scalar<long?>("""
            SELECT TradeId
            FROM BidInvite
            WHERE InviteId = @id
            """, new { id }) ?? throw ApiException.NotFound("Invite");
        var s = await Access.Trade(w, tradeId);
        var token = Tokens.New();
        await w.Exec("""
            UPDATE BidInvite
            SET TokenHash = @h, Status = 'sent', SentAt = now(),
              ExpiresAt = greatest(ExpiresAt, now() + interval '14 days'), SentBy = @u
            WHERE InviteId = @id
            """,
            new { id, h = Tokens.Hash(token), u = w.User.UserId });
        await w.Log(s.ProjectId, s.VersionId, "invite.resend", "invite", id);
        await w.Commit();
        return Ok(new { inviteId = id, token, link = $"/bid/{token}" });
    }

    [HttpDelete("invites/{id:long}")]
    public async Task<IActionResult> DeleteInvite(long id)
    {
        await using var w = await Work.Begin(HttpContext);
        var tradeId = await w.Scalar<long?>("""
            SELECT TradeId
            FROM BidInvite
            WHERE InviteId = @id
            """, new { id }) ?? throw ApiException.NotFound("Invite");
        var s = await Access.Trade(w, tradeId);
        await w.Exec("UPDATE BidInvite SET Status = 'withdrawn' WHERE InviteId = @id", new { id });
        await w.Log(s.ProjectId, s.VersionId, "invite.withdraw", "invite", id);
        await w.Commit();
        return NoContent();
    }

    // ------------------------------------------------------------------ public: what the sub sees (no sign-in; the
    // token is the key)
    [AllowAnonymous]
    [HttpGet("portal/{token}")]
    public async Task<IActionResult> GetPortal(string token)
    {
        await using var c = await db.Open();
        var inv = await PortalService.Find(c, token);
        if (inv.Status == "sent")
        {
            await c.ExecuteAsync("""
                UPDATE BidInvite
                SET Status = 'opened', OpenedAt = now()
                WHERE InviteId = @id
                """, new { id = inv.InviteId });
        }
        var lines = await c.QueryAsync("""
            SELECT LineId AS "lineId", Section::text AS "section", IsHeading AS "isHeading", LineText AS "lineText",
              Desired::text AS "desired", Indent AS "indent"
            FROM ScopeLine WHERE TradeId = @t AND ArchivedAt IS NULL AND Section <> 'zone'
            ORDER BY CASE Section WHEN 'baserequirement' THEN 1 ELSE 2 END, SortKey
            """, new { t = inv.TradeId });
        return Ok(new
        {
            inv.ProjectName,
            inv.TradeName,
            inv.CsiCode,
            inv.CompanyName,
            dueOn = inv.BidDueOn,
            inv.Message,
            status = inv.Status == "sent" ? "opened" : inv.Status,
            lines,
            company = inv.Company,
        });
    }

    [AllowAnonymous]
    [HttpPost("portal/{token}")]
    public async Task<IActionResult> SubmitPortal(string token, [FromBody] PortalIn body)
    {
        await using var c = await db.Open();
        await using var t = await c.BeginTransactionAsync();
        var inv = await PortalService.Find(c, token, t);
        if (inv.Status is "submitted")
        {
            throw new ApiException(
                409, "This bid was already submitted. Contact the estimator to change it.", "duplicate");
        }
        if (body.BaseAmount is null or <= 0)
        {
            throw ApiException.Bad("Enter your base bid.");
        }
        var lineIds = (await c.QueryAsync<long>("""
            SELECT LineId
            FROM ScopeLine
            WHERE TradeId = @t AND ArchivedAt IS NULL AND NOT IsHeading
            """, new { t = inv.TradeId }, t)).ToHashSet();
        var answers = (body.Answers ?? []).Where(a => lineIds.Contains(a.LineId) && !string.IsNullOrWhiteSpace(a.Value))
            .Select(a => { var p = Rules.ParseAnswer(a.Value);
            return new
            {
                lineId = a.LineId,
                kind = p.Kind,
                amount = p.Amount,
                text = p.Text ?? (p.Kind == "text" ? a.Value : null),
            }; }).ToList();
        var sid = await c.ExecuteScalarAsync<long>("""
            INSERT INTO BidSubmission (InviteId, BaseAmount, Answers, Notes)
            VALUES (@i, @b, @a::jsonb, @n)
            RETURNING SubmissionId
            """,
            new { i = inv.InviteId, b = body.BaseAmount, a = Jsonb.Text(answers), n = body.Notes }, t);
        await c.ExecuteAsync("""
            UPDATE BidInvite
            SET Status = 'submitted', SubmittedAt = now()
            WHERE InviteId = @id
            """, new { id = inv.InviteId }, t);
        var ev = await c.ExecuteScalarAsync<long>("""
            INSERT INTO ActivityEvent (ProjectId, VersionId, Verb, SubjectType, SubjectKey, AfterState)
            VALUES (@p, @v, 'portal.submit', 'submission', @sid, @a::jsonb)
            RETURNING EventId
            """,
            new
            {
                p = inv.ProjectId,
                v = inv.VersionId,
                sid = sid.ToString(),
                a = Jsonb.Text(new { inv.CompanyName, body.BaseAmount, answers = answers.Count }),
            }, t);
        await t.CommitAsync();
        await hub.Clients.Group(ProjectHub.Group(inv.ProjectId)).SendAsync(
            "changed",
            new ChangeEvent(
                ev, "portal.submit", "submission", sid.ToString(), 0, inv.CompanyName, inv.VersionId, inv.ProjectId));
        return Ok(new { submissionId = sid, received = DateTime.UtcNow });
    }

    // ------------------------------------------------------------------ review a submission
    [HttpGet("submissions/{id:long}")]
    public async Task<IActionResult> GetSubmission(long id)
    {
        await using var c = await db.Open();
        var tradeId = await c.ExecuteScalarAsync<long?>("""
            SELECT i.TradeId
            FROM BidSubmission s
            JOIN BidInvite i ON i.InviteId = s.InviteId
            WHERE s.SubmissionId = @id
            """, new { id }) ?? throw ApiException.NotFound("Submission");
        await Access.Trade(c, HttpContext.Me(), tradeId);
        return Reply(await c.QueryFirstAsync("""
            SELECT s.SubmissionId AS "submissionId", s.BaseAmount AS "baseAmount", s.Answers::text AS "answers",
              s.Notes AS "notes", s.SubmittedAt AS "submittedAt",
                   s.Decision::text AS "decision", i.BidId AS "bidId", tp.CompanyName AS "companyName"
            FROM BidSubmission s
            JOIN BidInvite i ON i.InviteId = s.InviteId
            JOIN TradePartner tp ON tp.PartnerId = i.PartnerId
            WHERE s.SubmissionId = @id
            """, new { id }));
    }

    [HttpPost("submissions/{id:long}/decide")]
    public async Task<IActionResult> DecideSubmission(long id, [FromBody] DecideIn body)
    {
        if (body.Decision is not ("accepted" or "rejected"))
        {
            throw ApiException.Bad("Decision must be accepted or rejected.");
        }
        await using var w = await Work.Begin(HttpContext);
        var sub = await w.One<(long tradeId, long? bidId, decimal? baseAmount, string answers, string decision)>("""
            SELECT i.TradeId, i.BidId, s.BaseAmount, s.Answers::text, s.Decision::text
            FROM BidSubmission s
            JOIN BidInvite i ON i.InviteId = s.InviteId
            WHERE s.SubmissionId = @id FOR UPDATE OF s
            """, new { id });
        if (sub.tradeId == 0)
        {
            throw ApiException.NotFound("Submission");
        }
        var s = await Access.Trade(w, sub.tradeId);
        if (sub.decision != "pending")
        {
            throw new ApiException(409, $"This submission was already {sub.decision}.", "duplicate");
        }
        await w.Exec("""
            UPDATE BidSubmission
            SET Decision = @d::ReviewDecision, DecidedBy = @u, DecidedAt = now()
            WHERE SubmissionId = @id
            """, new { id, d = body.Decision, u = w.User.UserId });
        if (body.Decision == "accepted" && sub.bidId is long bidId)
        {
            await w.Exec("""
                UPDATE Bid
                SET BaseAmount = @b, BaseSource = 'portal', State = 'posted', IsPosted = true, ChangedBy = @u
                WHERE BidId = @bidId
                """, new { b = sub.baseAmount, bidId, u = w.User.UserId });
            await w.Exec("""
                INSERT INTO ScopeAnswer (LineId, BidId, Kind, Amount, AnswerText, Source, ChangedBy)
                SELECT (a->>'lineId')::bigint, @bidId, (a->>'kind')::AnswerKind, (a->>'amount')::numeric, a->>'text',
                  'portal', @u
                FROM jsonb_array_elements(@answers::jsonb) a
                JOIN ScopeLine l ON l.LineId = (a->>'lineId')::bigint AND l.TradeId = @t
                ON CONFLICT (LineId, BidId) DO UPDATE SET Kind = EXCLUDED.Kind, Amount = EXCLUDED.Amount,
                  AnswerText = EXCLUDED.AnswerText, Source = 'portal', ChangedBy = @u
                """, new { bidId, answers = sub.answers, t = sub.tradeId, u = w.User.UserId });
        }
        var (_, sum) = await Recalc.TradeAndSummary(w, sub.tradeId, "portal.decide");
        await w.Log(s.ProjectId, s.VersionId, $"portal.{body.Decision}", "submission", id);
        await w.Commit();
        return Ok(new { trade = await TradeService.One(w.C, null, sub.tradeId), totalsHash = sum.Hash });
    }
}
