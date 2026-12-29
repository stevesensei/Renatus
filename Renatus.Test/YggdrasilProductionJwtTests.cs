using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Renatus.Host.Data;
using Renatus.Host.Service;

namespace Renatus.Test;

[TestFixture]
public sealed class YggdrasilProductionJwtTests
{
    private const string ProductionBaseUrl = "https://skin.hljumc.cn";
    private const string Username = "steve_sensei233";
    private const string Password = "liukexun2004";

    [Test, Explicit("手动运行的生产环境联调测试")]
    public async Task LoginAndRefreshUseAccountSubjectAndStableSessionId()
    {
        if (string.IsNullOrWhiteSpace(ProductionBaseUrl) || string.IsNullOrWhiteSpace(Username) || string.IsNullOrEmpty(Password))
            Assert.Ignore("请在测试文件开头填写 ProductionBaseUrl、Username 和 Password。");

        var site = new Uri(ProductionBaseUrl, UriKind.Absolute);
        Assert.That(site.Scheme, Is.EqualTo(Uri.UriSchemeHttps), "生产地址必须使用 HTTPS。");
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(site, "/api/yggdrasil/authserver/"),
            Timeout = TimeSpan.FromSeconds(15)
        };

        var clientToken = Guid.NewGuid().ToString("N");
        var loginRequest = new AuthenticateRequest(Username, Password, clientToken, new AgentDto("Minecraft", 1), true);
        var login = await PostAsync<AuthenticateResponse>(client, "authenticate", loginRequest);
        var activeToken = login.AccessToken;
        try
        {
            TestContext.Progress.WriteLine($"[authenticate] user.id={login.User?.Id ?? "<缺失>"}");
            var issued = ReadClaims(activeToken, "authenticate");
            Assert.That(login.ClientToken == clientToken, Is.True, "登录响应应回传本次测试的 clientToken。");
            Assert.That(Guid.TryParse(login.User?.Id, out var accountId), Is.True, "登录响应应返回账号 UUID。");
            Assert.That(issued.Subject, Is.EqualTo(accountId), "sub 应与登录响应中的 user.id 一致。");
            Assert.That(issued.SessionId, Is.Not.EqualTo(Guid.Empty));
            Assert.That(issued.SessionId, Is.Not.EqualTo(accountId));

            var profile = login.SelectedProfile ?? login.AvailableProfiles.First();
            TestContext.Progress.WriteLine($"[refresh] profile.id={profile.Id}, profile.name={profile.Name}");
            var refreshRequest = new RefreshRequest(activeToken, clientToken, profile, false);
            var refresh = await PostAsync<RefreshResponse>(client, "refresh", refreshRequest);
            activeToken = refresh.AccessToken;
            var refreshed = ReadClaims(activeToken, "refresh");
            Assert.That(refreshed.Subject, Is.EqualTo(accountId));
            Assert.That(refreshed.SessionId, Is.EqualTo(issued.SessionId), "刷新应沿用同一个会话。");
            Assert.That(refreshed.Version, Is.EqualTo(issued.Version + 1));

            using var validation = await client.PostAsJsonAsync("validate", new ValidateRequest(activeToken, clientToken));
            WriteStatus("validate", validation.StatusCode);
            Assert.That(validation.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        }
        finally
        {
            try
            {
                using var response = await client.PostAsJsonAsync("invalidate", new InvalidateRequest(activeToken, clientToken));
                WriteStatus("invalidate", response.StatusCode);
            }
            catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
            {
                TestContext.Progress.WriteLine($"[invalidate] 测试会话清理失败（{exception.GetType().Name}）。");
            }
        }
    }

    private static async Task<T> PostAsync<T>(HttpClient client, string endpoint, object request) where T : class
    {
        using var response = await client.PostAsJsonAsync(endpoint, request);
        WriteStatus(endpoint, response.StatusCode);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{endpoint} 应返回 HTTP 200。");
        return await response.Content.ReadFromJsonAsync<T>()
            ?? throw new AssertionException($"{endpoint} 应返回 JSON 响应。");
    }

    private static void WriteStatus(string endpoint, HttpStatusCode statusCode) =>
        TestContext.Progress.WriteLine($"[{endpoint}] HTTP {(int)statusCode} {statusCode}");

    private static (Guid Subject, Guid SessionId, int Version) ReadClaims(string token, string endpoint)
    {
        var parts = token.Split('.');
        Assert.That(parts.Length, Is.EqualTo(3), "访问令牌应包含三个 JWT 段。");
        using var payload = JsonDocument.Parse(YggdrasilFormat.Base64UrlDecode(parts[1]));
        var claims = payload.RootElement;
        var sub = claims.GetProperty("sub");
        var version = claims.GetProperty("version");
        var hasSessionId = claims.TryGetProperty("sid", out var sid);
        TestContext.Progress.WriteLine($"[{endpoint}] JWT sub={sub}, sid={(hasSessionId ? sid.ToString() : "<缺失>")}, version={version}");
        Assert.That(hasSessionId, Is.True, "JWT 应包含 sid。");
        return (sub.GetGuid(), sid.GetGuid(), version.GetInt32());
    }
}
