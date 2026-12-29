using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Renatus.Host.Data;
using Renatus.Host.Data.Config;
using Renatus.Host.Service.Cache;
using Renatus.Host.Utils;
using StackExchange.Redis;

namespace Renatus.Host.Service;

public sealed class PasswordResetVerificationService(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IVerificationCodeStore codeStore,
    IOptions<AuthOptions> options,
    AppConfigurationService configurationService,
    IMailService mailService,
    ILogger<PasswordResetVerificationService> logger)
{
    private const string KeyPrefix = "auth:password-reset";

    public static string EnsureEmailFormat(string? email)
    {
        var value = email?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || !new EmailAddressAttribute().IsValid(value))
        {
            throw new AuthException(StatusCodes.Status400BadRequest, "A valid email address is required.");
        }

        return value;
    }

    public static void EnsureCodeFormat(string? code)
    {
        if (code is null || code.Length != 6 || code.Any(character => character is < '0' or > '9'))
        {
            throw new AuthException(StatusCodes.Status400BadRequest, "A six-digit password reset code is required.");
        }
    }

    public async Task<PasswordResetCodeResponse> SendAsync(
        string? email,
        IPAddress? clientIp,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var recipient = EnsureEmailFormat(email);
        if (clientIp is null)
        {
            throw new AuthException(StatusCodes.Status400BadRequest, "Unable to determine the client IP address.");
        }

        var settings = options.Value.PasswordReset;
        if (settings.CodeTtlMinutes <= 0 || settings.EmailCooldownSeconds <= 0
            || settings.IpWindowSeconds <= 0 || settings.IpMaxRequests <= 0
            || settings.MaxVerificationAttempts <= 0)
        {
            throw new AuthException(StatusCodes.Status500InternalServerError,
                "Password reset verification settings must be positive.");
        }

        var address = clientIp.IsIPv4MappedToIPv6 ? clientIp.MapToIPv4() : clientIp;
        var normalizedEmail = YggdrasilFormat.Normalize(recipient);
        var ipKey = $"{KeyPrefix}:ip:{Hash(address.ToString())}";
        var emailHash = Hash(normalizedEmail);
        var sendKey = $"{KeyPrefix}:send:{emailHash}";
        var codeKey = $"{KeyPrefix}:code:{emailHash}";
        var lease = Guid.NewGuid().ToString("N");

        // Reserve the email while SMTP is in progress; MailKit's default timeout is 120 seconds.
        var acquired = await ExecuteStoreAsync(
            () => codeStore.AcquireSendAsync(
                ipKey,
                sendKey,
                settings.IpMaxRequests,
                settings.IpWindowSeconds,
                Math.Max(180, settings.EmailCooldownSeconds),
                lease,
                cancellationToken));
        if (acquired != 1)
        {
            throw new AuthException(StatusCodes.Status429TooManyRequests, acquired == -1
                ? "A password reset email was recently requested for this address. Please try again later."
                : "Too many password reset email requests from this IP address. Please try again later.");
        }

        try
        {
            await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var user = await dbContext.Users
                .AsNoTracking()
                .Where(entity => entity.NormalizedEmail == normalizedEmail && !entity.IsDisabled)
                .Select(entity => new { entity.Email })
                .FirstOrDefaultAsync(cancellationToken);

            var expiresAt = DateTimeOffset.UtcNow.AddMinutes(settings.CodeTtlMinutes);
            if (user is null)
            {
                // Anti-enumeration: apply normal cooldown and return identical shape without sending mail.
                await ExecuteStoreAsync(() =>
                    codeStore.CompleteNoopSendAsync(sendKey, lease, settings.EmailCooldownSeconds, cancellationToken));
                return new PasswordResetCodeResponse(expiresAt, settings.EmailCooldownSeconds);
            }

            var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            var site = await configurationService.GetSiteOptionsAsync(cancellationToken);
            await mailService.SendAsync(user.Email, MailType.PasswordReset, new Dictionary<string, string>
            {
                ["SiteName"] = site.Title,
                ["VerificationCode"] = code,
                ["ExpiresInMinutes"] = settings.CodeTtlMinutes.ToString(CultureInfo.InvariantCulture),
                ["Year"] = DateTimeOffset.UtcNow.Year.ToString(CultureInfo.InvariantCulture),
            }, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            expiresAt = DateTimeOffset.UtcNow.AddMinutes(settings.CodeTtlMinutes);
            var completed = await ExecuteStoreAsync(() => codeStore.CompleteSendAsync(
                sendKey,
                codeKey,
                lease,
                CodeHash(normalizedEmail, code),
                settings.MaxVerificationAttempts,
                checked(settings.CodeTtlMinutes * 60),
                settings.EmailCooldownSeconds,
                cancellationToken));
            if (completed != 1)
            {
                throw new InvalidOperationException("The password reset email send reservation has expired.");
            }

            return new PasswordResetCodeResponse(expiresAt, settings.EmailCooldownSeconds);
        }
        catch (Exception exception)
        {
            try
            {
                await codeStore.ReleaseSendAsync(sendKey, lease, CancellationToken.None);
            }
            catch (RedisException)
            {
                logger.LogWarning("Unable to release a password reset email reservation; it will expire automatically.");
            }

            if (exception is OperationCanceledException or AuthException) throw;
            logger.LogError(exception, "Unable to send a password reset email.");
            throw new AuthException(StatusCodes.Status503ServiceUnavailable,
                "Unable to send the password reset email. Please try again later.");
        }
    }

    public async Task VerifyAndConsumeAsync(string email, string? code, CancellationToken cancellationToken)
    {
        var recipient = EnsureEmailFormat(email);
        EnsureCodeFormat(code);
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedEmail = YggdrasilFormat.Normalize(recipient);
        var key = $"{KeyPrefix}:code:{Hash(normalizedEmail)}";
        var result = await ExecuteStoreAsync(() =>
            codeStore.ConsumeCodeAsync(key, CodeHash(normalizedEmail, code!), cancellationToken));
        if (result != 1)
        {
            throw new AuthException(StatusCodes.Status400BadRequest,
                "The password reset code is invalid or has expired. Please request a new code.");
        }
    }

    private static string CodeHash(string normalizedEmail, string code) =>
        Hash($"password-reset:{normalizedEmail}:{code}");

    private async Task<long> ExecuteStoreAsync(Func<Task<long>> action)
    {
        try
        {
            return await action();
        }
        catch (RedisException exception)
        {
            logger.LogError(exception, "Password reset verification cache is unavailable.");
            throw new AuthException(StatusCodes.Status503ServiceUnavailable,
                "Password reset is temporarily unavailable. Please try again later.");
        }
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
