using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using NUnit.Framework;

namespace Renatus.Tests;

[TestFixture]
public sealed class UnionOAuthHttpTests
{
    [Test]
    public async Task Http_grant_requires_frontend_authentication_before_decision_and_disables_caching()
    {
        // Given the real member controller, real JWT middleware, and a Redis-backed grant.
        await using var fixture = await UnionOAuthFixture.CreateAsync();
        await using var app = await fixture.CreateMemberAppAsync();
        using var client = app.GetTestClient();
        using var discovery = await client.GetAsync("/api/union/member/oauth2");
        Assert.That(discovery.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(discovery.Headers.CacheControl?.NoStore, Is.True);
        using var publicBody = JsonDocument.Parse(await discovery.Content.ReadAsStringAsync());
        Assert.That(publicBody.RootElement.EnumerateObject().Select(property => property.Name), Is.EqualTo(new[] { "signaturePublicKey" }));

        // When an anonymous browser enters via the center's grant URL.
        using var grant = await client.GetAsync("/api/union/member/oauth2/grant?backend=member&state=browser-state");
        var location = grant.Headers.Location!;
        var id = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(location.Query)["interaction"].ToString();
        var path = "/api/union/oauth2/interactions/" + id;
        Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        Assert.That(location.AbsolutePath, Is.EqualTo("/oauth/union/consent"));
        Assert.That(grant.Headers.CacheControl?.NoStore, Is.True);
        using var anonymous = await client.PostAsJsonAsync(path, new { approve = true });
        Assert.That(anonymous.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        // Then the frontend's own Bearer JWT can load and deny the interaction exactly once.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BearerToken);
        using var detail = await client.GetAsync(path);
        Assert.That(detail.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var decision = await client.PostAsJsonAsync(path, new { approve = false });
        using var body = JsonDocument.Parse(await decision.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.GetProperty("code").GetInt32(), Is.EqualTo(10000));
        Assert.That(decision.Headers.CacheControl?.NoStore, Is.True);
        Assert.That(body.RootElement.GetProperty("data").GetProperty("redirectUri").GetString(), Does.Contain("error=access_denied"));
        using var replay = await client.PostAsJsonAsync(path, new { approve = true });
        using var replayBody = JsonDocument.Parse(await replay.Content.ReadAsStringAsync());
        Assert.That(replayBody.RootElement.GetProperty("code").GetInt32(), Is.EqualTo(10001));
    }
}
