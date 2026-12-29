using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Renatus.Host.Data;

namespace Renatus.Test;

[TestFixture]
public sealed class UnionSessionProductionTests
{
    private const string ProductionBaseUrl = "https://skin.hljumc.cn";
    private const string Username = "steve_sensei233";
    private const string Password = "liukexun2004";
    private const string SigningKey = "";

    private const string AuthServerPath = "/api/yggdrasil/authserver/";

    [Test, Explicit("手动运行的生产环境 Union 会话验证")]
    public async Task SignedRequestReturnsAccountAndBoundProfile()
    {
        if (string.IsNullOrWhiteSpace(ProductionBaseUrl) || string.IsNullOrWhiteSpace(Username)
            || string.IsNullOrEmpty(Password) || string.IsNullOrWhiteSpace(SigningKey))
        {
            Assert.Ignore("请在测试文件顶部填写生产站点地址、账号、密码和 Union 中心签名私钥字符串。");
        }

        var site = new Uri(ProductionBaseUrl, UriKind.Absolute);
        Assert.That(site.Scheme, Is.EqualTo(Uri.UriSchemeHttps), "生产地址必须使用 HTTPS。");

        using var signer = RSA.Create();
        signer.ImportFromPem(SigningKey.Replace("\\n", "\n", StringComparison.Ordinal));
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = site,
            Timeout = TimeSpan.FromSeconds(15)
        };

        var clientToken = Guid.NewGuid().ToString("N");
        var login = await PostAuthAsync<AuthenticateResponse>(client, "authenticate",
            new AuthenticateRequest(Username, Password, clientToken, new AgentDto("Minecraft", 1), true));
        var accessToken = login.AccessToken;
        try
        {
            Assert.That(Guid.TryParse(login.User?.Id, out var accountId), Is.True, "登录响应应返回账号 UUID。");
            var profile = login.SelectedProfile ?? login.AvailableProfiles.FirstOrDefault()
                ?? throw new AssertionException("登录账号需要至少一个 Minecraft 角色。");
            if (login.SelectedProfile is null)
            {
                var refresh = await PostAuthAsync<RefreshResponse>(client, "refresh",
                    new RefreshRequest(accessToken, clientToken, profile, false));
                accessToken = refresh.AccessToken;
            }

            await VerifySessionAsync(client, signer, accessToken, accountId, profile);
        }
        finally
        {
            try
            {
                using var response = await client.PostAsJsonAsync(AuthServerPath + "invalidate",
                    new InvalidateRequest(accessToken, clientToken));
                WriteStatus("invalidate", response.StatusCode);
            }
            catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
            {
                TestContext.Progress.WriteLine($"[invalidate] 测试会话清理失败（{exception.GetType().Name}）。");
            }
        }
    }

    private static async Task VerifySessionAsync(
        HttpClient client, RSA signer, string accessToken, Guid expectedAccountId, ProfileDto expectedProfile)
    {
        Assert.That(Guid.TryParse(expectedProfile.Id, out var expectedProfileId), Is.True, "登录角色应包含有效的 Minecraft UUID。");
        var body = JsonSerializer.SerializeToUtf8Bytes(new UnionVerifySessionRequest(accessToken, expectedProfile.Id));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/union/member/session/verify");
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        var requestedAt = DateTimeOffset.UtcNow;
        var timestamp = requestedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var nonce = Guid.NewGuid().ToString("N");
        // Sign the same UTF-8 bytes that are sent over HTTP, followed by the timestamp and nonce.
        var suffix = Encoding.UTF8.GetBytes(timestamp + nonce);
        var signedData = new byte[body.Length + suffix.Length];
        body.CopyTo(signedData, 0);
        suffix.CopyTo(signedData, body.Length);
        var signature = signer.SignData(signedData, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.Headers.Add("X-Message-Timestamp", timestamp);
        request.Headers.Add("X-Message-Nonce", nonce);
        request.Headers.Add("X-Message-Signature", Convert.ToBase64String(signature));

        using var response = await client.SendAsync(request);
        WriteStatus("session/verify", response.StatusCode);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        await using var stream = await response.Content.ReadAsStreamAsync();
        using var document = await JsonDocument.ParseAsync(stream);
        var result = document.RootElement;
        var accountGuid = result.GetProperty("accountGuid").GetString();
        var unionUid = result.GetProperty("unionUid").GetString();
        var profile = result.GetProperty("selectedProfile");
        var profileId = profile.GetProperty("id").GetString();
        var profileName = profile.GetProperty("name").GetString();
        var expiresAt = result.GetProperty("expiresAt");

        TestContext.Progress.WriteLine($"[session/verify] accountGuid={accountGuid}, unionUid={unionUid}");
        TestContext.Progress.WriteLine($"[session/verify] selectedProfile.id={profileId}, selectedProfile.name={profileName}");
        TestContext.Progress.WriteLine($"[session/verify] expiresAt={expiresAt}");

        Assert.That(Guid.TryParseExact(accountGuid, "D", out var accountId) && accountId != Guid.Empty, Is.True);
        Assert.That(accountId, Is.EqualTo(expectedAccountId), "响应的账号 GUID 应与登录账号一致。");
        Assert.That(long.TryParse(unionUid, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) && uid > 0, Is.True);
        Assert.That(Guid.TryParseExact(profileId, "D", out var returnedProfileId), Is.True, "响应角色 UUID 应带连字符。");
        Assert.That(returnedProfileId, Is.EqualTo(expectedProfileId));
        Assert.That(profileName, Is.Not.Null.And.Not.Empty);
        Assert.That(expiresAt.GetString(), Does.EndWith("Z"));
        Assert.That(expiresAt.GetDateTimeOffset(), Is.GreaterThan(requestedAt));
    }

    private static async Task<T> PostAuthAsync<T>(HttpClient client, string endpoint, object request) where T : class
    {
        using var response = await client.PostAsJsonAsync(AuthServerPath + endpoint, request);
        WriteStatus(endpoint, response.StatusCode);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{endpoint} 应返回 HTTP 200。");
        return await response.Content.ReadFromJsonAsync<T>()
            ?? throw new AssertionException($"{endpoint} 应返回 JSON 响应。");
    }

    private static void WriteStatus(string endpoint, HttpStatusCode statusCode) =>
        TestContext.Progress.WriteLine($"[{endpoint}] HTTP {(int)statusCode} {statusCode}");
}
