using System.Security.Cryptography;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using Renatus.Host.Data;
using Renatus.Host.Data.Config;
using Renatus.Host.Entity;
using Renatus.Host.Service;
using Renatus.Host.Service.Cache;
using Renatus.Host.Service.Union;
using Renatus.Host.Controller.Union;
using StackExchange.Redis;

namespace Renatus.Tests;

internal sealed class UnionOAuthFixture : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string databaseName = Guid.NewGuid().ToString("N");
    private readonly List<Guid> interactions = [];
    private readonly WebApplication center;
    internal ConnectionMultiplexer Redis { get; }
    internal RSA SigningKey { get; } = RSA.Create(2048);
    internal RSA EncryptionKey { get; } = RSA.Create(2048);
    internal Guid UserId { get; } = Guid.NewGuid();
    internal UnionOptions Options { get; }
    internal string? BackendKeyOverride { get; set; }
    internal int BackendStatus { get; set; } = 200;
    internal int BackendRequests { get; private set; }
    internal UnionOAuthService Service => new(new Factory(this),
        new AppConfigurationService(new Factory(this), new NoCache()),
        new UnionCenterClient(null, new TestEnvironment()), Redis);
    private const string JwtKey = "isolated-member-tests-only-signing-key-2026";

    internal string BearerToken => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        claims: [new Claim(ClaimTypes.NameIdentifier, UserId.ToString())],
        expires: DateTime.UtcNow.AddMinutes(10),
        signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtKey)), SecurityAlgorithms.HmacSha256)));

    internal async Task<WebApplication> CreateMemberAppAsync()
    {
        var builder = WebApplication.CreateBuilder();
        //builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Service);
        builder.Services.AddControllers().AddApplicationPart(typeof(UnionOAuthController).Assembly);
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = false, ValidateAudience = false,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtKey))
            });
        builder.Services.AddAuthorization();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private UnionOAuthFixture(ConnectionMultiplexer redis, WebApplication center)
    {
        Redis = redis;
        this.center = center;
        Options = new UnionOptions
        {
            Enabled = true, OAuth2Enabled = true, MemberKey = "test-member-key",
            ApiRoot = "http://127.0.0.1/api/union", OAuth2SigningPrivateKeyPem = SigningKey.ExportPkcs8PrivateKeyPem()
        };
    }

    internal static async Task<UnionOAuthFixture> CreateAsync()
    {
        var connection = Environment.GetEnvironmentVariable("RENATUS_TEST_REDIS");
        if (string.IsNullOrWhiteSpace(connection)) Assert.Ignore("Set RENATUS_TEST_REDIS to a disposable Redis instance.");
        var redis = await ConnectionMultiplexer.ConnectAsync(connection!);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var center = builder.Build();
        var fixture = new UnionOAuthFixture(redis, center);
        center.MapGet("/api/union/oauth2/backend", () =>
        {
            fixture.BackendRequests++;
            return fixture.BackendStatus == 200
                ? Microsoft.AspNetCore.Http.Results.Json(new { publicKey = fixture.BackendKeyOverride ?? fixture.EncryptionKey.ExportSubjectPublicKeyInfoPem() })
                : Microsoft.AspNetCore.Http.Results.StatusCode(fixture.BackendStatus);
        });
        await center.StartAsync();
        await using var db = fixture.CreateDb();
        db.Users.Add(new User
        {
            Id = fixture.UserId, UnionUserId = 42, UserName = "test", NormalizedUserName = "TEST",
            NickName = "测试用户🎮", Email = "test@example.com", NormalizedEmail = "TEST@EXAMPLE.COM"
        });
        db.AppConfigurations.Add(new AppConfiguration
        {
            Key = AppConfigurationKeys.Site,
            Value = JsonSerializer.Serialize(new SiteOptions { PublicBaseUrl = "https://member.example/" }, JsonOptions)
        });
        await db.SaveChangesAsync();
        await fixture.SaveOptionsAsync();
        return fixture;
    }

    internal AppDbContext CreateDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(databaseName).Options);

    internal async Task SaveOptionsAsync()
    {
        await using var db = CreateDb();
        var row = await db.AppConfigurations.FindAsync(AppConfigurationKeys.Union);
        if (row is null)
        {
            row = new AppConfiguration { Key = AppConfigurationKeys.Union };
            db.AppConfigurations.Add(row);
        }
        row.Value = JsonSerializer.Serialize(Options, JsonOptions);
        await db.SaveChangesAsync();
    }

    internal async Task<(Guid Id, Uri Location)> GrantAsync(string query = "?client_id=forum&backend=member&state=test-state&response_type=code")
    {
        var location = new Uri(await Service.CreateInteractionAsync(
            Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query), CancellationToken.None));
        var id = Guid.Parse(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(location.Query)["interaction"].ToString());
        interactions.Add(id);
        return (id, location);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in interactions) await Redis.GetDatabase().KeyDeleteAsync($"union:oauth-interaction:{id:N}");
        await center.DisposeAsync();
        await using var db = CreateDb();
        await db.Database.EnsureDeletedAsync();
        await Redis.DisposeAsync();
        SigningKey.Dispose();
        EncryptionKey.Dispose();
    }

    private sealed class Factory(UnionOAuthFixture fixture) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => fixture.CreateDb();
    }

    private sealed class NoCache : ICacheService
    {
        public Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken) => Task.FromResult<T?>(default);
        public Task SetAsync<T>(string key, T value, TimeSpan ttl, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RemoveAsync(string key, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "Renatus.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
