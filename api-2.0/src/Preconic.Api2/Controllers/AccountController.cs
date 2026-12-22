using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Dapper;
using Preconic.Infrastructure;
using Preconic.Models;
using Preconic.Services;

namespace Preconic.Controllers;

/// <summary>
/// Getting into the product: create a company (sign-up), accept an invitation, forgotten passwords, change password.
/// Links carry a random token; only its hash is stored, and every token has an expiry and single use.
/// </summary>
[Tags("Accounts: sign-up, invitations, passwords")]
public sealed class AccountController(
    Db db,
    IConfiguration cfg,
    IEmailSender mail,
    IHostEnvironment env) : ApiControllerBase
{
    // ------------------------------------------------------------------ sign-up: a new company with its first
    // administrator
    [AllowAnonymous]
    [EnableRateLimiting(Security.AuthPolicy)]
    [HttpPost("auth/signup")]
    public async Task<IActionResult> SignUp([FromBody] SignupIn body)
    {
        if (!cfg.GetValue("Signup:Enabled", true))
        {
            throw ApiException.Forbidden("Sign-up is by invitation only on this server.");
        }
        var company = body.CompanyName?.Trim();
        var email = body.Email?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(company) || company.Length < 2)
        {
            throw ApiException.Bad("Enter your company name.");
        }
        if (string.IsNullOrWhiteSpace(body.GivenName) || string.IsNullOrWhiteSpace(body.FamilyName))
        {
            throw ApiException.Bad("Enter your first and last name.");
        }
        if (email is null || !AccountService.EmailRx.IsMatch(email))
        {
            throw ApiException.Bad("Enter a valid work email address.");
        }
        if (Passwords.Weakness(body.Password) is string weak)
        {
            throw ApiException.Bad(weak);
        }
        var prefix = string.IsNullOrWhiteSpace(body.ProjectNoPrefix)
            ? "EST-"
            : body.ProjectNoPrefix.Trim().ToUpperInvariant();
        if (prefix.Length > 8)
        {
            throw ApiException.Bad("The project number prefix can be at most 8 characters.");
        }

        await using var c = await db.Open();
        await using var t = await c.BeginTransactionAsync();
        if (await c.ExecuteScalarAsync<bool>("""
            SELECT EXISTS (SELECT 1 FROM AppUser WHERE LoginEmail = @e::citext)
            """, new { e = email }, t))
        {
            throw new ApiException(
                409, "There is already an account with that email. Sign in, or reset your password.", "duplicate");
        }
        var slug = await AccountService.FreeSlug(c, t, company);
        var cid = await c.ExecuteScalarAsync<long>("""
            INSERT INTO Company (Slug, DisplayName, LegalName, ProjectNoPrefix, Plan, TrialEndsOn)
            VALUES (@slug, @name, @name, @prefix, 'trial', current_date + 30) RETURNING CompanyId
            """, new { slug, name = company, prefix }, t);
        await c.ExecuteAsync("""
            SELECT CopyCompanyLibrary((SELECT CompanyId FROM Company WHERE IsLibrary), @cid)
            """, new { cid }, t);
        var uid = await c.ExecuteScalarAsync<long>(
            """
            INSERT INTO AppUser (CompanyId, GivenName, FamilyName, LoginEmail, PasswordHash, Colour,
              PasswordChangedAt,
              EmailVerifiedAt)
            VALUES (@cid, @gn, @fn, @e::citext, @h, @colour, now(), NULL) RETURNING UserId
            """,
            new
            {
                cid,
                gn = body.GivenName!.Trim(),
                fn = body.FamilyName!.Trim(),
                e = email,
                h = Passwords.Hash(body.Password!),
                colour = AccountService.Colour(email),
            },
            t);
        await c.ExecuteAsync("""
            INSERT INTO UserRole (UserId, RoleId) SELECT @uid, RoleId
            FROM AccessRole
            WHERE RoleCode = 'admin'
            """, new { uid }, t);
        var token = Tokens.New();
        await c.ExecuteAsync("""
            INSERT INTO LoginToken (UserId, TokenHash, ExpiresAt)
            VALUES (@u, @h, now() + interval '12 hours')
            """, new { u = uid, h = Tokens.Hash(token) }, t);
        await c.ExecuteAsync("""
            INSERT INTO ActivityEvent (UserId, Verb, SubjectType, SubjectKey, AfterState)
            VALUES (@uid, 'company.create', 'company', @cid, @a::jsonb)
            """, new { uid, cid = cid.ToString(), a = Jsonb.Text(new { company, email }) }, t);
        var me = await TokenAuthHandler.Load(c, "u.UserId = @id", new { id = uid }, t);
        await t.CommitAsync();
        return Created("/api/me", new { accessToken = token, me = AuthService.MeDto(me!) });
    }

    // ------------------------------------------------------------------ invitations
    [AllowAnonymous]
    [EnableRateLimiting(Security.PublicPolicy)]
    [HttpGet("auth/invite/{token}")]
    public async Task<IActionResult> GetInvite(string token)
    {
        await using var c = await db.Open();
        var inv = await c.QueryFirstOrDefaultAsync("""
            SELECT i.Email::text AS "email", i.GivenName AS "givenName", i.FamilyName AS "familyName",
              i.RoleCode AS "roleCode", co.DisplayName AS "companyName",
                   (SELECT u.GivenName || ' ' || u.FamilyName FROM AppUser u WHERE u.UserId = i.InvitedBy) AS "invitedBy",
                     i.ExpiresAt AS "expiresAt"
            FROM UserInvite i
            JOIN Company co ON co.CompanyId = i.CompanyId
            WHERE i.TokenHash = @h AND i.AcceptedAt IS NULL AND i.ExpiresAt > now()
            """, new { h = Tokens.Hash(token) }) ?? throw ApiException.NotFound("This invitation");
        return Reply(inv);
    }

    [AllowAnonymous]
    [EnableRateLimiting(Security.AuthPolicy)]
    [HttpPost("auth/invite/accept")]
    public async Task<IActionResult> AcceptInvite([FromBody] AcceptIn body)
    {
        if (string.IsNullOrWhiteSpace(body.Token))
        {
            throw ApiException.Bad("The invitation link is incomplete.");
        }
        if (Passwords.Weakness(body.Password) is string weak)
        {
            throw ApiException.Bad(weak);
        }
        await using var c = await db.Open();
        await using var t = await c.BeginTransactionAsync();
        var inv = await c.QueryFirstOrDefaultAsync<(long id, long cid, string email, string? gn, string? fn, string role)>(
            """
            SELECT InviteId, CompanyId, Email::text, GivenName, FamilyName, RoleCode
            FROM UserInvite
            WHERE TokenHash = @h AND AcceptedAt IS NULL AND ExpiresAt > now() FOR UPDATE
            """, new { h = Tokens.Hash(body.Token) }, t);
        if (inv.id == 0)
        {
            throw ApiException.NotFound("This invitation");
        }
        var gn = body.GivenName?.Trim() is { Length: > 0 } g ? g : inv.gn;
        var fn = body.FamilyName?.Trim() is { Length: > 0 } f ? f : inv.fn;
        if (string.IsNullOrWhiteSpace(gn) || string.IsNullOrWhiteSpace(fn))
        {
            throw ApiException.Bad("Enter your first and last name.");
        }
        var uid = await c.ExecuteScalarAsync<long?>("""
            SELECT UserId
            FROM AppUser
            WHERE LoginEmail = @e::citext
            """, new { e = inv.email }, t);
        if (uid is long existing)
        {
            var sameCompany = await c.ExecuteScalarAsync<bool>("""
                SELECT CompanyId = @cid
                FROM AppUser
                WHERE UserId = @u
                """, new { cid = inv.cid, u = existing }, t);
            if (!sameCompany)
            {
                throw new ApiException(
                    409, "That email already belongs to an account in another company.", "duplicate");
            }
            await c.ExecuteAsync("""
                UPDATE AppUser
                SET PasswordHash = @h, IsActive = true, GivenName = @gn, FamilyName = @fn, PasswordChangedAt = now(),
                  EmailVerifiedAt = coalesce(EmailVerifiedAt, now()), FailedLogins = 0, LockedUntil = NULL
                WHERE UserId = @u
                """,
                new { h = Passwords.Hash(body.Password!), gn, fn, u = existing }, t);
        }
        else
        {
            uid = await c.ExecuteScalarAsync<long>(
                """
                INSERT INTO AppUser (CompanyId, GivenName, FamilyName, LoginEmail, PasswordHash, Colour,
                  PasswordChangedAt, EmailVerifiedAt)
                VALUES (@cid, @gn, @fn, @e::citext, @h, @colour, now(), now()) RETURNING UserId
                """,
                new
                {
                    cid = inv.cid,
                    gn,
                    fn,
                    e = inv.email,
                    h = Passwords.Hash(body.Password!),
                    colour = AccountService.Colour(inv.email),
                },
                t);
        }
        await c.ExecuteAsync("DELETE FROM UserRole WHERE UserId = @u", new { u = uid }, t);
        await c.ExecuteAsync("""
            INSERT INTO UserRole (UserId, RoleId) SELECT @u, RoleId
            FROM AccessRole
            WHERE RoleCode = @role
            """, new { u = uid, role = inv.role }, t);
        await c.ExecuteAsync("""
            UPDATE UserInvite
            SET AcceptedAt = now(), UserId = @u
            WHERE InviteId = @id
            """, new { u = uid, id = inv.id }, t);
        var token = Tokens.New();
        await c.ExecuteAsync("""
            INSERT INTO LoginToken (UserId, TokenHash, ExpiresAt)
            VALUES (@u, @h, now() + interval '12 hours')
            """, new { u = uid, h = Tokens.Hash(token) }, t);
        var me = await TokenAuthHandler.Load(c, "u.UserId = @id", new { id = uid }, t);
        await t.CommitAsync();
        return Ok(new { accessToken = token, me = AuthService.MeDto(me!) });
    }

    // ------------------------------------------------------------------ forgotten password
    [AllowAnonymous]
    [EnableRateLimiting(Security.AuthPolicy)]
    [HttpPost("auth/forgot")]
    public async Task<IActionResult> ForgotPassword([FromBody] ForgotIn body)
    {
        var email = body.Email?.Trim();
        if (string.IsNullOrWhiteSpace(email))
        {
            throw ApiException.Bad("Enter your email address.");
        }
        await using var c = await db.Open();
        var u = await c.QueryFirstOrDefaultAsync<(long id, string name)>("""
            SELECT UserId, GivenName
            FROM AppUser
            WHERE LoginEmail = @e::citext AND IsActive
            """, new { e = email });
        string? devLink = null;
        if (u.id != 0)
        {
            var token = Tokens.New();
            await c.ExecuteAsync("""
                INSERT INTO PasswordReset (UserId, TokenHash, ExpiresAt)
                VALUES (@u, @h, now() + interval '2 hours')
                """, new { u = u.id, h = Tokens.Hash(token) });
            var link = PublicUrl.Of(cfg, HttpContext.Request, $"/reset/{token}");
            await mail.Send(
                email,
                "Reset your PreconicAI password",
                $"Hi {u.name},\n\nSomeone asked to reset the password for this PreconicAI account. Open this link "
                    + $"within 2 hours to choose a new one:\n\n{link}\n\nIf that wasn't you, ignore this email; your "
                    + "password stays the same.");
            if (env.IsDevelopment() && !mail.Configured)
            {
                devLink = link;
            }
        }
        // the same answer whether or not the address exists
        return Ok(new { sent = true, message = "If that email has an account, a reset link is on its way.", devLink });
    }

    [AllowAnonymous]
    [EnableRateLimiting(Security.AuthPolicy)]
    [HttpPost("auth/reset")]
    public async Task<IActionResult> ResetPassword([FromBody] ResetIn body)
    {
        if (string.IsNullOrWhiteSpace(body.Token))
        {
            throw ApiException.Bad("The reset link is incomplete.");
        }
        if (Passwords.Weakness(body.Password) is string weak)
        {
            throw ApiException.Bad(weak);
        }
        await using var c = await db.Open();
        await using var t = await c.BeginTransactionAsync();
        var r = await c.QueryFirstOrDefaultAsync<(long id, long uid)>("""
            SELECT ResetId, UserId
            FROM PasswordReset
            WHERE TokenHash = @h AND UsedAt IS NULL AND ExpiresAt > now() FOR UPDATE
            """, new { h = Tokens.Hash(body.Token) }, t);
        if (r.id == 0)
        {
            throw ApiException.NotFound("This reset link");
        }
        await c.ExecuteAsync("""
            UPDATE AppUser
            SET PasswordHash = @h, PasswordChangedAt = now(), FailedLogins = 0, LockedUntil = NULL
            WHERE UserId = @u
            """, new { h = Passwords.Hash(body.Password!), u = r.uid }, t);
        await c.ExecuteAsync("UPDATE PasswordReset SET UsedAt = now() WHERE ResetId = @id", new { id = r.id }, t);
        // every other session signs out
        await c.ExecuteAsync("""
            UPDATE LoginToken
            SET RevokedAt = now()
            WHERE UserId = @u AND RevokedAt IS NULL
            """, new { u = r.uid }, t);
        await t.CommitAsync();
        Sessions.Invalidate(r.uid);
        return Ok(new { ok = true });
    }

    [HttpPost("auth/change-password")]
    public async Task<IActionResult> ChangePassword([FromBody] ChangeIn body)
    {
        var me = HttpContext.Me();
        if (Passwords.Weakness(body.NewPassword) is string weak)
        {
            throw ApiException.Bad(weak);
        }
        await using var c = await db.Open();
        var hash = await c.ExecuteScalarAsync<string?>("""
            SELECT PasswordHash
            FROM AppUser
            WHERE UserId = @u
            """, new { u = me.UserId });
        if (!Passwords.Verify(body.CurrentPassword ?? "", hash))
        {
            throw ApiException.Bad("Your current password is not right.");
        }
        await c.ExecuteAsync("""
            UPDATE AppUser
            SET PasswordHash = @h, PasswordChangedAt = now()
            WHERE UserId = @u
            """, new { h = Passwords.Hash(body.NewPassword!), u = me.UserId });
        var h = HttpContext.Request.Headers.Authorization.ToString();
        await c.ExecuteAsync("""
            UPDATE LoginToken
            SET RevokedAt = now()
            WHERE UserId = @u AND RevokedAt IS NULL AND TokenHash <> @keep
            """, new { u = me.UserId, keep = Tokens.Hash(h.StartsWith("Bearer ") ? h[7..].Trim() : "") });
        Sessions.Invalidate(me.UserId);
        return Ok(new { ok = true });
    }

    [HttpGet("auth/sessions")]
    public async Task<IActionResult> GetSessions()
    {
        await using var c = await db.Open();
        return Ok(await c.QueryAsync("""
            SELECT TokenId AS "tokenId", IssuedAt AS "issuedAt", ExpiresAt AS "expiresAt", LastUsedAt AS "lastUsedAt",
              UserAgent AS "userAgent"
            FROM LoginToken
            WHERE UserId = @u AND RevokedAt IS NULL AND ExpiresAt > now()
            ORDER BY IssuedAt DESC
            """, new { u = HttpContext.Me().UserId }));
    }

    [HttpPost("auth/sessions/revoke-others")]
    public async Task<IActionResult> RevokeOtherSessions()
    {
        await using var c = await db.Open();
        var h = HttpContext.Request.Headers.Authorization.ToString();
        var n = await c.ExecuteAsync("""
            UPDATE LoginToken
            SET RevokedAt = now()
            WHERE UserId = @u AND RevokedAt IS NULL AND TokenHash <> @keep
            """, new { u = HttpContext.Me().UserId, keep = Tokens.Hash(h.StartsWith("Bearer ") ? h[7..].Trim() : "") });
        Sessions.Invalidate(HttpContext.Me().UserId);
        return Ok(new { revoked = n });
    }
}
