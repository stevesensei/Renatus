using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Renatus.Host.Data;
using Renatus.Host.Data.Config;
using Renatus.Host.Entity;
using Renatus.Host.Service;
using Renatus.Host.Service.Cache;
using Renatus.Host.Utils;

namespace Renatus.Tests;

[TestFixture]
public sealed class PasswordResetTests
{
    [Test]
    public async Task Active_user_receives_reset_code_and_code_is_single_use()
    {
        var fixture = await PasswordResetFixture.CreateAsync();
        await fixture.AddUserAsync("alice", "Alice@External.org", isDisabled: false);

        var response = await fixture.PasswordReset.SendAsync(
            "  alice@external.org ", IPAddress.Parse("198.51.100.10"), CancellationToken.None);

        Assert.That(response.ResendAfterSeconds, Is.EqualTo(60));
        Assert.That(response.ExpiresAt, Is.GreaterThan(DateTimeOffset.UtcNow.AddMinutes(9)));
        Assert.That(fixture.Mail.Sent, Has.Count.EqualTo(1));

        var sent = fixture.Mail.Sent[0];
        Assert.That(sent.Recipient, Is.EqualTo("Alice@External.org"));
        Assert.That(sent.Type, Is.EqualTo(MailType.PasswordReset));
        Assert.That(sent.Variables["SiteName"], Is.EqualTo("TestSite"));
        Assert.That(sent.Variables["ExpiresInMinutes"], Is.EqualTo("10"));
        Assert.That(sent.Variables["VerificationCode"], Does.Match("^[0-9]{6}$"));

        await fixture.PasswordReset.VerifyAndConsumeAsync(
            "alice@external.org", sent.Variables["VerificationCode"], CancellationToken.None);

        var replay = Assert.ThrowsAsync<AuthException>(() =>
            fixture.PasswordReset.VerifyAndConsumeAsync(
                "alice@external.org", sent.Variables["VerificationCode"], CancellationToken.None));
        Assert.That(replay!.StatusCode, Is.EqualTo(400));
    }

    [Test]
    public async Task Unknown_and_disabled_emails_return_success_without_sending_mail_and_respect_cooldown()
    {
        var fixture = await PasswordResetFixture.CreateAsync();
        await fixture.AddUserAsync("banned", "banned@example.com", isDisabled: true);

        var unknownResponse = await fixture.PasswordReset.SendAsync(
            "nobody@example.com", IPAddress.Parse("198.51.100.20"), CancellationToken.None);
        var disabledResponse = await fixture.PasswordReset.SendAsync(
            "banned@example.com", IPAddress.Parse("198.51.100.20"), CancellationToken.None);

        Assert.That(unknownResponse.ResendAfterSeconds, Is.EqualTo(60));
        Assert.That(disabledResponse.ResendAfterSeconds, Is.EqualTo(60));
        Assert.That(fixture.Mail.Sent, Is.Empty);

        var cooldownError = Assert.ThrowsAsync<AuthException>(() =>
            fixture.PasswordReset.SendAsync("nobody@example.com", IPAddress.Parse("198.51.100.20"), CancellationToken.None));
        Assert.That(cooldownError!.StatusCode, Is.EqualTo(429));

        var verifyError = Assert.ThrowsAsync<AuthException>(() =>
            fixture.PasswordReset.VerifyAndConsumeAsync("nobody@example.com", "123456", CancellationToken.None));
        Assert.That(verifyError!.StatusCode, Is.EqualTo(400));
    }

    [Test]
    public async Task Reset_codes_and_registration_codes_are_isolated_by_namespace()
    {
        var fixture = await PasswordResetFixture.CreateAsync(restrictDomains: false);
        await fixture.AddUserAsync("bob", "bob@example.com", isDisabled: false);

        await fixture.Registration.SendAsync("bob@example.com", IPAddress.Parse("198.51.100.30"), CancellationToken.None);
        var regCode = fixture.Mail.Sent[^1].Variables["VerificationCode"];

        var wrongNamespace = Assert.ThrowsAsync<AuthException>(() =>
            fixture.PasswordReset.VerifyAndConsumeAsync("bob@example.com", regCode, CancellationToken.None));
        Assert.That(wrongNamespace!.StatusCode, Is.EqualTo(400));

        await fixture.PasswordReset.SendAsync("bob@example.com", IPAddress.Parse("198.51.100.30"), CancellationToken.None);
        var resetCode = fixture.Mail.Sent[^1].Variables["VerificationCode"];

        var reverseWrongNamespace = Assert.ThrowsAsync<AuthException>(() =>
            fixture.Registration.VerifyAndConsumeAsync("bob@example.com", resetCode, CancellationToken.None));
        Assert.That(reverseWrongNamespace!.StatusCode, Is.EqualTo(400));

        // Original reset code still works in its own namespace.
        await fixture.PasswordReset.VerifyAndConsumeAsync("bob@example.com", resetCode, CancellationToken.None);
    }

    [Test]
    public async Task Wrong_attempts_exhaust_code_and_invalidate_it()
    {
        var fixture = await PasswordResetFixture.CreateAsync(maxAttempts: 2);
        await fixture.AddUserAsync("charlie", "charlie@example.com", isDisabled: false);

        await fixture.PasswordReset.SendAsync("charlie@example.com", IPAddress.Parse("198.51.100.40"), CancellationToken.None);
        var realCode = fixture.Mail.Sent[0].Variables["VerificationCode"];
        var wrongCode = realCode == "000000" ? "111111" : "000000";

        Assert.ThrowsAsync<AuthException>(() =>
            fixture.PasswordReset.VerifyAndConsumeAsync("charlie@example.com", wrongCode, CancellationToken.None));
        Assert.ThrowsAsync<AuthException>(() =>
            fixture.PasswordReset.VerifyAndConsumeAsync("charlie@example.com", wrongCode, CancellationToken.None));

        // Exhausted: even the real code is now rejected.
        var exhausted = Assert.ThrowsAsync<AuthException>(() =>
            fixture.PasswordReset.VerifyAndConsumeAsync("charlie@example.com", realCode, CancellationToken.None));
        Assert.That(exhausted!.StatusCode, Is.EqualTo(400));
    }

    [Test]
    public async Task Ip_quota_and_ipv4_mapped_ipv6_normalization_are_enforced()
    {
        var fixture = await PasswordResetFixture.CreateAsync(ipMaxRequests: 2);
        await fixture.AddUserAsync("u1", "u1@example.com", isDisabled: false);
        await fixture.AddUserAsync("u2", "u2@example.com", isDisabled: false);
        await fixture.AddUserAsync("u3", "u3@example.com", isDisabled: false);

        await fixture.PasswordReset.SendAsync("u1@example.com", IPAddress.Parse("203.0.113.5"), CancellationToken.None);
        await fixture.PasswordReset.SendAsync("u2@example.com", IPAddress.Parse("::ffff:203.0.113.5"), CancellationToken.None);

        var rateLimited = Assert.ThrowsAsync<AuthException>(() =>
            fixture.PasswordReset.SendAsync("u3@example.com", IPAddress.Parse("203.0.113.5"), CancellationToken.None));
        Assert.That(rateLimited!.StatusCode, Is.EqualTo(429));
    }

    [Test]
    public async Task Mail_failure_releases_email_reservation_so_user_can_retry()
    {
        var fixture = await PasswordResetFixture.CreateAsync();
        await fixture.AddUserAsync("dave", "dave@example.com", isDisabled: false);
        fixture.Mail.FailNext = true;

        var failed = Assert.ThrowsAsync<AuthException>(() =>
            fixture.PasswordReset.SendAsync("dave@example.com", IPAddress.Parse("198.51.100.50"), CancellationToken.None));
        Assert.That(failed!.StatusCode, Is.EqualTo(503));

        fixture.Mail.FailNext = false;
        var retried = await fixture.PasswordReset.SendAsync(
            "dave@example.com", IPAddress.Parse("198.51.100.50"), CancellationToken.None);
        Assert.That(retried.ResendAfterSeconds, Is.EqualTo(60));
        Assert.That(fixture.Mail.Sent, Has.Count.EqualTo(1));
    }

    [Test]
    public void Password_reset_mail_template_exists_and_validates_required_placeholders()
    {
        var hostDir = Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "Renatus.Host"));
        var mailService = new MailService(
            Options.Create(new SmtpOptions()),
            new TestHostEnvironment(hostDir));

        var error = Assert.ThrowsAsync<MailException>(() =>
            mailService.SendAsync(
                "user@example.com",
                MailType.PasswordReset,
                new Dictionary<string, string> { ["SiteName"] = "Renatus" },
                CancellationToken.None));

        Assert.That(error!.StatusCode, Is.EqualTo(400));
        Assert.That(error.Message, Does.Contain("VerificationCode"));
        Assert.That(error.Message, Does.Contain("ExpiresInMinutes"));
        Assert.That(error.Message, Does.Contain("Year"));
    }

    private sealed class PasswordResetFixture
    {
        private readonly DbFactory _dbFactory;
        internal FakeMailService Mail { get; } = new();
        internal InMemoryVerificationCodeStore Store { get; } = new();
        internal RegistrationVerificationService Registration { get; }
        internal PasswordResetVerificationService PasswordReset { get; }

        private PasswordResetFixture(DbFactory dbFactory, IOptions<AuthOptions> authOptions)
        {
            _dbFactory = dbFactory;
            var configService = new AppConfigurationService(dbFactory, new NoOpCacheService());
            Registration = new RegistrationVerificationService(
                Store, authOptions, configService, Mail, NullLogger<RegistrationVerificationService>.Instance);
            PasswordReset = new PasswordResetVerificationService(
                dbFactory, Store, authOptions, configService, Mail, NullLogger<PasswordResetVerificationService>.Instance);
        }

        internal static async Task<PasswordResetFixture> CreateAsync(
            bool restrictDomains = true,
            int maxAttempts = 5,
            int ipMaxRequests = 10)
        {
            var dbFactory = new DbFactory(Guid.NewGuid().ToString("N"));
            await using (var db = dbFactory.CreateDbContext())
            {
                db.AppConfigurations.Add(new AppConfiguration
                {
                    Key = AppConfigurationKeys.Site,
                    Value = """{"title":"TestSite","description":"","heroImage":"","publicBaseUrl":"https://example.com/"}"""
                });
                await db.SaveChangesAsync();
            }

            var authOptions = Options.Create(new AuthOptions
            {
                RegistrationEmailDomains = new RegistrationEmailDomainOptions
                {
                    Enabled = restrictDomains,
                    Mode = EmailDomainListMode.Whitelist,
                    Domains = ["hlju.edu.cn"],
                },
                RegistrationVerification = new RegistrationVerificationOptions
                {
                    CodeTtlMinutes = 5,
                    EmailCooldownSeconds = 60,
                    IpWindowSeconds = 3600,
                    IpMaxRequests = ipMaxRequests,
                    MaxVerificationAttempts = maxAttempts,
                },
                PasswordReset = new PasswordResetVerificationOptions
                {
                    CodeTtlMinutes = 10,
                    EmailCooldownSeconds = 60,
                    IpWindowSeconds = 3600,
                    IpMaxRequests = ipMaxRequests,
                    MaxVerificationAttempts = maxAttempts,
                }
            });

            return new PasswordResetFixture(dbFactory, authOptions);
        }

        internal async Task AddUserAsync(string username, string email, bool isDisabled)
        {
            await using var db = _dbFactory.CreateDbContext();
            db.Users.Add(new User
            {
                Id = Guid.NewGuid(),
                UserName = username,
                NormalizedUserName = YggdrasilFormat.Normalize(username),
                NickName = username,
                Email = email,
                NormalizedEmail = YggdrasilFormat.Normalize(email),
                IsDisabled = isDisabled,
                Role = UserRole.Player,
            });
            await db.SaveChangesAsync();
        }
    }

    private sealed class DbFactory(string dbName) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options);
    }

    private sealed class NoOpCacheService : ICacheService
    {
        public Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult<T?>(default);

        public Task SetAsync<T>(string key, T value, TimeSpan expiry, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed record SentMail(string Recipient, MailType Type, Dictionary<string, string> Variables);

    private sealed class FakeMailService : IMailService
    {
        internal List<SentMail> Sent { get; } = [];
        internal bool FailNext { get; set; }

        public Task SendAsync(
            string recipientEmail,
            MailType mailType,
            IReadOnlyDictionary<string, string> variables,
            CancellationToken cancellationToken = default)
        {
            if (FailNext)
            {
                throw new InvalidOperationException("Simulated SMTP outage.");
            }

            Sent.Add(new SentMail(recipientEmail, mailType, new Dictionary<string, string>(variables)));
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryVerificationCodeStore : IVerificationCodeStore
    {
        private readonly Dictionary<string, int> _ipCounts = new();
        private readonly Dictionary<string, string> _sendLeases = new();
        private readonly Dictionary<string, (string Hash, int Attempts)> _codes = new();

        public Task<long> AcquireSendAsync(
            string ipKey, string sendKey, int ipMaxRequests, int ipWindowSeconds, int leaseSeconds, string lease,
            CancellationToken cancellationToken)
        {
            if (_sendLeases.ContainsKey(sendKey)) return Task.FromResult(-1L);
            var count = _ipCounts.GetValueOrDefault(ipKey);
            if (count >= ipMaxRequests) return Task.FromResult(-2L);
            _ipCounts[ipKey] = count + 1;
            _sendLeases[sendKey] = lease;
            return Task.FromResult(1L);
        }

        public Task<long> CompleteSendAsync(
            string sendKey, string codeKey, string lease, string codeHash, int maxAttempts, int codeTtlSeconds,
            int emailCooldownSeconds, CancellationToken cancellationToken)
        {
            if (!_sendLeases.TryGetValue(sendKey, out var current) || current != lease) return Task.FromResult(0L);
            _codes[codeKey] = (codeHash, maxAttempts);
            return Task.FromResult(1L);
        }

        public Task<long> CompleteNoopSendAsync(
            string sendKey, string lease, int emailCooldownSeconds, CancellationToken cancellationToken)
        {
            if (!_sendLeases.TryGetValue(sendKey, out var current) || current != lease) return Task.FromResult(0L);
            return Task.FromResult(1L);
        }

        public Task ReleaseSendAsync(string sendKey, string lease, CancellationToken cancellationToken)
        {
            if (_sendLeases.TryGetValue(sendKey, out var current) && current == lease)
            {
                _sendLeases.Remove(sendKey);
            }

            return Task.CompletedTask;
        }

        public Task<long> ConsumeCodeAsync(string codeKey, string codeHash, CancellationToken cancellationToken)
        {
            if (!_codes.TryGetValue(codeKey, out var entry)) return Task.FromResult(-1L);
            if (!string.Equals(entry.Hash, codeHash, StringComparison.Ordinal))
            {
                var remaining = entry.Attempts - 1;
                if (remaining <= 0) _codes.Remove(codeKey);
                else _codes[codeKey] = (entry.Hash, remaining);
                return Task.FromResult(0L);
            }

            _codes.Remove(codeKey);
            return Task.FromResult(1L);
        }
    }

    private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "Renatus.Host";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
