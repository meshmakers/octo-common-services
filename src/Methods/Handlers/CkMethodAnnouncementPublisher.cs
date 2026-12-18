using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Services.Methods.Handlers;

/// <summary>
///     Sends the announcements and withdrawals of a CK method handler host with a time limit, so a broker outage costs
///     single announcements and never the loop that repeats them. Follows the outage: one warning when announcements
///     begin to fail, one information when they are sent again, and the state for <see cref="CkMethodAnnouncementHealthCheck" />.
///     Register it with <c>AddCkMethodAnnouncements</c>; <c>AddCkMethodHandlers</c> includes it.
/// </summary>
public sealed class CkMethodAnnouncementPublisher(
    IDistributionEventHubService eventHub,
    TimeProvider timeProvider,
    ILogger<CkMethodAnnouncementPublisher> logger)
{
    /// <summary>An announcement that takes longer is cancelled and counts as failed.</summary>
    public static readonly TimeSpan AnnounceTimeLimit = TimeSpan.FromSeconds(10);

    /// <summary>A withdrawal that takes longer is cancelled, so it cannot use up the shutdown time of the host.</summary>
    public static readonly TimeSpan WithdrawTimeLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     Pause before a failed announcement is repeated; a host does not wait for its next regular heartbeat.
    /// </summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    private readonly Lock _lock = new();
    private DateTimeOffset? _failingSince;

    /// <summary>Since when announcements fail; <c>null</c> when the last one was sent.</summary>
    public DateTimeOffset? FailingSince
    {
        get
        {
            lock (_lock)
            {
                return _failingSince;
            }
        }
    }

    /// <summary>
    ///     Announces the methods. Returns <c>false</c> when the announcement could not be sent; the caller repeats it after
    ///     <see cref="RetryDelay" />. Throws only when <paramref name="cancellationToken" /> was cancelled.
    /// </summary>
    public async Task<bool> AnnounceAsync(CkMethodHandlerAnnounced announcement,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(announcement);
        try
        {
            await BoundedPublish.PublishAsync(eventHub, announcement, AnnounceTimeLimit, timeProvider, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            OnFailed(e);
            return false;
        }

        OnSent();
        return true;
    }

    /// <summary>Withdraws the methods. Never throws; returns <c>false</c> when the withdrawal could not be sent.</summary>
    public async Task<bool> WithdrawAsync(CkMethodHandlerWithdrawn withdrawal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(withdrawal);
        try
        {
            await BoundedPublish.PublishAsync(eventHub, withdrawal, WithdrawTimeLimit, timeProvider, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Publishing the CK method handler withdrawal failed");
            return false;
        }
    }

    private void OnFailed(Exception exception)
    {
        lock (_lock)
        {
            if (_failingSince != null)
            {
                return;
            }

            _failingSince = timeProvider.GetUtcNow();
        }

        logger.LogWarning(exception,
            "CK method announcements fail; callers get METHOD_HANDLER_NOT_AVAILABLE until they are sent again");
    }

    private void OnSent()
    {
        TimeSpan duration;
        lock (_lock)
        {
            if (_failingSince is not { } since)
            {
                return;
            }

            duration = timeProvider.GetUtcNow() - since;
            _failingSince = null;
        }

        logger.LogInformation("CK method announcements recovered after {Duration}", duration);
    }
}
