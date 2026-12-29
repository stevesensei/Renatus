using StackExchange.Redis;

namespace Renatus.Host.Service.Cache;

public interface IVerificationCodeStore
{
    Task<long> AcquireSendAsync(
        string ipKey,
        string sendKey,
        int ipMaxRequests,
        int ipWindowSeconds,
        int leaseSeconds,
        string lease,
        CancellationToken cancellationToken);

    Task<long> CompleteSendAsync(
        string sendKey,
        string codeKey,
        string lease,
        string codeHash,
        int maxAttempts,
        int codeTtlSeconds,
        int emailCooldownSeconds,
        CancellationToken cancellationToken);

    Task<long> CompleteNoopSendAsync(
        string sendKey,
        string lease,
        int emailCooldownSeconds,
        CancellationToken cancellationToken);

    Task ReleaseSendAsync(string sendKey, string lease, CancellationToken cancellationToken);

    Task<long> ConsumeCodeAsync(string codeKey, string codeHash, CancellationToken cancellationToken);
}

public sealed class RedisVerificationCodeStore(IConnectionMultiplexer connectionMultiplexer) : IVerificationCodeStore
{
    private readonly IDatabase _database = connectionMultiplexer.GetDatabase();

    public async Task<long> AcquireSendAsync(
        string ipKey,
        string sendKey,
        int ipMaxRequests,
        int ipWindowSeconds,
        int leaseSeconds,
        string lease,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return (long)await _database.ScriptEvaluateAsync(
            RegistrationVerificationScripts.AcquireSend,
            [ipKey, sendKey],
            [ipMaxRequests, ipWindowSeconds, leaseSeconds, lease]);
    }

    public async Task<long> CompleteSendAsync(
        string sendKey,
        string codeKey,
        string lease,
        string codeHash,
        int maxAttempts,
        int codeTtlSeconds,
        int emailCooldownSeconds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return (long)await _database.ScriptEvaluateAsync(
            RegistrationVerificationScripts.CompleteSend,
            [sendKey, codeKey],
            [lease, codeHash, maxAttempts, codeTtlSeconds, emailCooldownSeconds]);
    }

    public async Task<long> CompleteNoopSendAsync(
        string sendKey,
        string lease,
        int emailCooldownSeconds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return (long)await _database.ScriptEvaluateAsync(
            RegistrationVerificationScripts.CompleteNoopSend,
            [sendKey],
            [lease, emailCooldownSeconds]);
    }

    public async Task ReleaseSendAsync(string sendKey, string lease, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _database.ScriptEvaluateAsync(RegistrationVerificationScripts.ReleaseSend, [sendKey], [lease]);
    }

    public async Task<long> ConsumeCodeAsync(string codeKey, string codeHash, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return (long)await _database.ScriptEvaluateAsync(
            RegistrationVerificationScripts.ConsumeCode,
            [codeKey],
            [codeHash]);
    }
}
