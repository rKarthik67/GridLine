using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Preconic.Infrastructure;
using Xunit;

namespace Preconic.Tests;

/// <summary>
/// The X-Preconic-User header is the interop contract with the Python preconic-ai service: a JWT-shaped
/// value with no header segment (payload.signature, both base64url without padding). These tests pin the
/// exact byte-for-byte shape so the two sides stay compatible without further coordination.
/// </summary>
public class AiAuthTests
{
    const string Secret = "test-shared-secret-value";

    [Fact]
    public void Header_carries_display_names_only_when_given()
    {
        var with = JsonDocument.Parse(FromBase64Url(AiAuth.Header(
            1,
            1,
            ["ai.use"],
            1_700_000_000,
            Secret,
            "Karthik Raman",
            "Northshore Builders").Split('.')[0])).RootElement;
        Assert.Equal("Karthik Raman", with.GetProperty("name").GetString());
        Assert.Equal("Northshore Builders", with.GetProperty("companyName").GetString());

        var without = JsonDocument.Parse(FromBase64Url(AiAuth.Header(
            1, 1, ["ai.use"], 1_700_000_000, Secret).Split('.')[0])).RootElement;
        Assert.False(without.TryGetProperty("name", out _));
        Assert.False(without.TryGetProperty("companyName", out _));
    }

    [Fact]
    public void Header_signature_matches_a_manual_HMAC_recomputation()
    {
        var header = AiAuth.Header(
            userId: 42,
            companyId: 7,
            capabilities: ["ai.use", "project.edit"],
            exp: 1_700_000_000,
            sharedSecret: Secret);

        var parts = header.Split('.');
        Assert.Equal(2, parts.Length);

        // Python's verify_header() HMACs the base64url *text* of the payload segment (ASCII bytes),
        // not the decoded JSON bytes -- the signature must be computed the same way here.
        var wantSignature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.ASCII.GetBytes(parts[0]));
        var gotSignature = FromBase64Url(parts[1]);
        Assert.Equal(wantSignature, gotSignature);

        // and the payload carries exactly the fields the Python side expects
        var payloadBytes = FromBase64Url(parts[0]);
        var json = JsonDocument.Parse(payloadBytes).RootElement;
        Assert.Equal(42, json.GetProperty("userId").GetInt64());
        Assert.Equal(7, json.GetProperty("companyId").GetInt64());
        Assert.Equal(1_700_000_000, json.GetProperty("exp").GetInt64());
        Assert.Equal(
            ["ai.use", "project.edit"],
            json.GetProperty("capabilities").EnumerateArray().Select(x => x.GetString()!).ToArray());
    }

    [Fact]
    public void A_different_secret_produces_a_different_signature()
    {
        var header = AiAuth.Header(1, 1, ["ai.use"], 1_700_000_000, Secret);
        var signature = header.Split('.')[1];
        var otherHeader = AiAuth.Header(1, 1, ["ai.use"], 1_700_000_000, "a-different-secret");
        Assert.NotEqual(signature, otherHeader.Split('.')[1]);
    }

    [Fact]
    public void Header_has_no_padding_or_unsafe_base64_characters()
    {
        var header = AiAuth.Header(1, 1, ["*"], DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Secret);
        Assert.DoesNotContain('+', header);
        Assert.DoesNotContain('/', header);
        Assert.DoesNotContain('=', header);
    }

    static byte[] FromBase64Url(string s)
    {
        var p = s.Replace('-', '+').Replace('_', '/');
        switch (p.Length % 4) { case 2: p += "==";
        break; case 3: p += "=";
        break; }
        return Convert.FromBase64String(p);
    }
}
