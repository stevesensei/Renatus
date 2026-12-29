using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Renatus.Host.Data;
using Renatus.Host.Utils;

namespace Renatus.Tests;

[TestFixture]
public sealed class UnionOAuthTests
{
    [Test]
    public async Task Default_grant_targets_the_frontend_consent_route()
    {
        await using var fixture = await UnionOAuthFixture.CreateAsync();
        var grant = await fixture.GrantAsync();
        Assert.That(grant.Location.AbsolutePath, Is.EqualTo("/oauth/union/consent"));
    }

    [Test]
    public async Task Approval_matches_the_plugin_wire_contract_and_cannot_be_replayed()
    {
        // Given an untrusted attempt to override generated fields and a Unicode user.
        await using var fixture = await UnionOAuthFixture.CreateAsync();
        var grant = await fixture.GrantAsync(
            "?client_id=forum&backend=member&state=a%2Bb%26c&userInfoToken=attacker&error=attacker");
        var discovery = await fixture.Service.GetPublicKeyAsync(CancellationToken.None);

        // When the authenticated user approves.
        var response = await fixture.Service.CompleteInteractionAsync(fixture.UserId, grant.Id,
            new UnionOAuthCompleteRequest(true), CancellationToken.None);

        // Then independently decrypt and verify each PHP-compatible protocol layer.
        var uri = new Uri(response.RedirectUri);
        var query = QueryHelpers.ParseQuery(uri.Query);
        Assert.That(uri.GetLeftPart(UriPartial.Path), Is.EqualTo("http://127.0.0.1/api/union/oauth2/continue"));
        Assert.That(query["backend"].ToString(), Is.EqualTo("member"));
        Assert.That(query["state"].ToString(), Is.EqualTo("a+b&c"));
        Assert.That(query.ContainsKey("error"), Is.False);
        var ciphertext = Convert.FromBase64String(query["userInfoToken"].ToString());
        using var plaintext = new MemoryStream();
        var blockSize = fixture.EncryptionKey.KeySize / 8;
        Assert.That(ciphertext.Length / blockSize, Is.GreaterThan(1));
        for (var offset = 0; offset < ciphertext.Length; offset += blockSize)
            plaintext.Write(fixture.EncryptionKey.Decrypt(ciphertext.AsSpan(offset, blockSize).ToArray(),
                RSAEncryptionPadding.Pkcs1));
        using var token = JsonDocument.Parse(plaintext.ToArray());
        var userInfo = token.RootElement.GetProperty("userInfo").GetString()!;
        var mac = token.RootElement.GetProperty("mac").GetString()!;
        Assert.That(mac, Is.EqualTo(Convert.ToHexString(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(fixture.Options.MemberKey), Encoding.UTF8.GetBytes(userInfo))).ToLowerInvariant()));
        using var publicKey = RSA.Create();
        publicKey.ImportFromPem(discovery.SignaturePublicKey);
        Assert.That(publicKey.VerifyData(Encoding.UTF8.GetBytes($"{userInfo}.{mac}"),
            Convert.FromBase64String(token.RootElement.GetProperty("signature").GetString()!),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Is.True);
        using var identity = JsonDocument.Parse(Convert.FromBase64String(userInfo));
        Assert.That(identity.RootElement.GetProperty("uid").GetInt64(), Is.EqualTo(42));
        Assert.That(identity.RootElement.GetProperty("nickname").GetString(), Is.EqualTo("测试用户🎮"));
        Assert.That(identity.RootElement.GetProperty("email").GetString(), Is.EqualTo("test@example.com"));
        Assert.That(identity.RootElement.GetProperty("expires_at").GetInt64(),
            Is.InRange(DateTimeOffset.UtcNow.AddMinutes(9).ToUnixTimeSeconds(),
                DateTimeOffset.UtcNow.AddMinutes(11).ToUnixTimeSeconds()));
        Assert.ThrowsAsync<UnionException>(() => fixture.Service.CompleteInteractionAsync(fixture.UserId, grant.Id,
            new UnionOAuthCompleteRequest(true), CancellationToken.None));
    }

    [Test]
    public async Task Center_failure_allows_retry_after_recovery()
    {
        await using var fixture = await UnionOAuthFixture.CreateAsync();
        var grant = await fixture.GrantAsync();
        fixture.BackendStatus = 503;
        Assert.ThrowsAsync<UnionException>(() => fixture.Service.CompleteInteractionAsync(fixture.UserId, grant.Id,
            new UnionOAuthCompleteRequest(true), CancellationToken.None));
        fixture.BackendStatus = 200;
        var response = await fixture.Service.CompleteInteractionAsync(fixture.UserId, grant.Id,
            new UnionOAuthCompleteRequest(true), CancellationToken.None);
        Assert.That(QueryHelpers.ParseQuery(new Uri(response.RedirectUri).Query).ContainsKey("userInfoToken"), Is.True);
    }

    [TestCase("invalid PEM")]
    [TestCase("")]
    public async Task Invalid_center_key_returns_a_protocol_error(string publicKey)
    {
        await using var fixture = await UnionOAuthFixture.CreateAsync();
        fixture.BackendKeyOverride = publicKey;
        var grant = await fixture.GrantAsync();
        var error = Assert.ThrowsAsync<UnionException>(() =>
            fixture.Service.CompleteInteractionAsync(fixture.UserId, grant.Id, new UnionOAuthCompleteRequest(true),
                CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(502));
    }

    [Test]
    public async Task Invalid_member_key_material_returns_a_protocol_error()
    {
        await using var fixture = await UnionOAuthFixture.CreateAsync();
        fixture.Options.OAuth2SigningPrivateKeyPem = "invalid PEM";
        await fixture.SaveOptionsAsync();
        var error = Assert.ThrowsAsync<UnionException>(() => fixture.Service.GetPublicKeyAsync(CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(503));
    }

    [Test]
    public async Task Changing_center_does_not_disclose_an_existing_interaction_to_the_new_center()
    {
        await using var fixture = await UnionOAuthFixture.CreateAsync();
        var grant = await fixture.GrantAsync();
        fixture.Options.ApiRoot = "http://127.0.0.2/api/union";
        await fixture.SaveOptionsAsync();
        Assert.ThrowsAsync<UnionException>(() => fixture.Service.CompleteInteractionAsync(fixture.UserId, grant.Id,
            new UnionOAuthCompleteRequest(true), CancellationToken.None));
        Assert.That(fixture.BackendRequests, Is.Zero);
    }

    [Test]
    public async Task Denial_does_not_fetch_the_center_key_and_is_one_time()
    {
        await using var fixture = await UnionOAuthFixture.CreateAsync();
        var grant = await fixture.GrantAsync();
        var response = await fixture.Service.CompleteInteractionAsync(fixture.UserId, grant.Id,
            new UnionOAuthCompleteRequest(false), CancellationToken.None);
        var query = QueryHelpers.ParseQuery(new Uri(response.RedirectUri).Query);
        Assert.That(query["error"].ToString(), Is.EqualTo("access_denied"));
        Assert.That(query.ContainsKey("userInfoToken"), Is.False);
        Assert.That(fixture.BackendRequests, Is.Zero);
        Assert.ThrowsAsync<UnionException>(() => fixture.Service.CompleteInteractionAsync(fixture.UserId, grant.Id,
            new UnionOAuthCompleteRequest(true), CancellationToken.None));
    }

    [Test]
    public async Task Concurrent_decisions_only_return_one_success()
    {
        await using var fixture = await UnionOAuthFixture.CreateAsync();
        var grant = await fixture.GrantAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async index =>
        {
            try
            {
                await fixture.Service.CompleteInteractionAsync(fixture.UserId, grant.Id,
                    new UnionOAuthCompleteRequest(index % 2 == 0), CancellationToken.None);
                return true;
            }
            catch (UnionException)
            {
                return false;
            }
        }));
        Assert.That(results.Count(success => success), Is.EqualTo(1));
    }

    [Test]
    public async Task Disabled_account_cannot_approve()
    {
        await using var fixture = await UnionOAuthFixture.CreateAsync();
        var grant = await fixture.GrantAsync();
        await using var db = fixture.CreateDb();
        (await db.Users.FindAsync(fixture.UserId))!.IsDisabled = true;
        await db.SaveChangesAsync();
        var error = Assert.ThrowsAsync<UnionException>(() =>
            fixture.Service.CompleteInteractionAsync(fixture.UserId, grant.Id, new UnionOAuthCompleteRequest(true),
                CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(403));
        Assert.That(fixture.BackendRequests, Is.Zero);
    }

    [Test]
    public async Task Expired_interaction_cannot_approve()
    {
        await using var fixture = await UnionOAuthFixture.CreateAsync();
        var grant = await fixture.GrantAsync();
        await fixture.Redis.GetDatabase().KeyDeleteAsync($"union:oauth-interaction:{grant.Id:N}");
        var error = Assert.ThrowsAsync<UnionException>(() =>
            fixture.Service.CompleteInteractionAsync(fixture.UserId, grant.Id, new UnionOAuthCompleteRequest(true),
                CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(400));
        Assert.That(fixture.BackendRequests, Is.Zero);
    }

    [Test]
    public async Task Disabled_oauth_does_not_admit_grants_or_publish_keys()
    {
        await using var fixture = await UnionOAuthFixture.CreateAsync();
        fixture.Options.OAuth2Enabled = false;
        await fixture.SaveOptionsAsync();
        Assert.ThrowsAsync<UnionException>(async () => await fixture.GrantAsync());
        var error = Assert.ThrowsAsync<UnionException>(() => fixture.Service.GetPublicKeyAsync(CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(503));
    }
}