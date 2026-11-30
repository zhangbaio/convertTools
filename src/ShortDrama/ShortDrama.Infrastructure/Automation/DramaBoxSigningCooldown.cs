using ShortDrama.Core.Models;

namespace ShortDrama.Infrastructure.Automation;

internal sealed class DramaBoxSigningCooldown(TimeProvider clock)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DramaDownloadRateLimit? _limit;
    private int _consecutiveLimits;

    public async Task<T> SendAsync<T>(
        Func<Task<T>> send,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_limit is { } limit && limit.RetryAt > clock.GetUtcNow())
                throw new DramaDownloadRateLimitException(limit);

            try
            {
                var response = await send().ConfigureAwait(false);
                _limit = null;
                _consecutiveLimits = 0;
                return response;
            }
            catch (DramaDownloadRateLimitException ex)
            {
                var now = clock.GetUtcNow();
                var delay = TimeSpan.FromSeconds(15 * (1 << Math.Min(_consecutiveLimits, 3)));
                _consecutiveLimits = Math.Min(_consecutiveLimits + 1, 4);
                var fallbackUntil = now + delay;
                var retryAt = ex.Limit.RetryAt > fallbackUntil ? ex.Limit.RetryAt : fallbackUntil;
                _limit = ex.Limit with { RetryAt = retryAt };
                throw new DramaDownloadRateLimitException(_limit);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
