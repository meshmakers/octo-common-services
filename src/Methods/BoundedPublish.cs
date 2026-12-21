using Meshmakers.Octo.Common.DistributionEventHub.Services;

namespace Meshmakers.Octo.Services.Methods;

/// <summary>
///     A publish with a time limit. Without a broker connection the transport may wait for as long as the outage lasts, and
///     a publish whose confirmation got lost may never complete; nothing that has to go on may await it without a limit.
/// </summary>
internal static class BoundedPublish
{
    /// <summary>
    ///     Publishes the message and waits at most <paramref name="timeLimit" />. A publish that takes longer is cancelled
    ///     and abandoned, also when the transport ignores the cancellation.
    /// </summary>
    /// <exception cref="TimeoutException">The time limit ran out; the message may still have been sent.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was cancelled.</exception>
    public static async Task PublishAsync<T>(IDistributionEventHubService eventHub, T message, TimeSpan timeLimit,
        TimeProvider timeProvider, CancellationToken cancellationToken) where T : class
    {
        using var limit = new CancellationTokenSource(timeLimit, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        var token = linked.Token;

        // Task.Run: a transport that blocks before its first await must not hold the caller either
        var publish = Task.Run(() => eventHub.PublishAsync(message, token), CancellationToken.None);
        try
        {
            await publish.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested &&
                                                 !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{typeof(T).Name} was not sent within {timeLimit}.");
        }
        finally
        {
            // an abandoned publish that fails later must not surface as an unobserved exception
            _ = publish.ContinueWith(static p => _ = p.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
