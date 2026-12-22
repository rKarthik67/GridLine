using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Preconic.Infrastructure;

/// <summary>
/// Builds the <c>X-Preconic-User</c> header the .NET API sends to the preconic-ai Python service on every
/// forwarded request: a JWT-shaped value with no header segment — just
/// <c>base64url(payload-json) + "." + base64url(HMAC-SHA256(payload-json bytes, Ai:SharedSecret))</c>.
/// Python verifies the signature with the same shared secret and checks <c>exp</c> before trusting
/// userId/companyId/capabilities (see docs/08-preconic-ai-rag-plan.md §11.1). Short-lived (minutes),
/// built fresh for every proxied request — it is not a session token.
/// </summary>
public static class AiAuth
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    public sealed record Payload(
        [property: JsonPropertyName("userId")] long UserId,
        [property: JsonPropertyName("companyId")] long CompanyId,
        [property: JsonPropertyName("capabilities")] string[] Capabilities,
        [property: JsonPropertyName("exp")] long Exp,
        [property: JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
        [property: JsonPropertyName("companyName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CompanyName = null);

    /// <summary>The header value for this signed-in person, expiring <see cref="Lifetime"/> from now.</summary>
    public static string Header(CurrentUser user, string sharedSecret) =>
        Header(user.UserId, user.CompanyId, user.Capabilities, DateTimeOffset.UtcNow.Add(Lifetime)
            .ToUnixTimeSeconds(), sharedSecret,
               user.Name, user.CompanyName);

    /// <summary>Pure function (payload fields + secret → header value), so it's easy to unit test without a
    /// CurrentUser.</summary>
    /// <remarks>name/companyName are optional display text for the assistant's system prompt ("who you're talking
    /// to").</remarks>
    public static string Header(long userId, long companyId, string[] capabilities, long exp, string sharedSecret,
                                string? name = null, string? companyName = null)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Payload(
            userId,
            companyId,
            capabilities,
            exp,
            string.IsNullOrWhiteSpace(name) ? null : name,
            string.IsNullOrWhiteSpace(companyName) ? null : companyName));
        var payloadB64 = Tokens.Base64Url(payload);
        // Signed over the base64url *text* (ASCII bytes), not the raw JSON bytes -- this must match
        // Python's auth.py verify_header()/sign_header(), which HMACs the encoded segment, not the decoded payload.
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(sharedSecret), Encoding.ASCII.GetBytes(payloadB64));
        return $"{payloadB64}.{Tokens.Base64Url(signature)}";
    }
}
