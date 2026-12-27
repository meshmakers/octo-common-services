using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Services.Methods.Dispatching;

/// <summary>
///     Asks every handler instance to announce itself again after the broker returned a send of a method whose handler
///     the registry still listed (no queue bound, for example while a handler re-binds its queue after a broker
///     reconnect). Live handlers answer within milliseconds instead of with their next heartbeat (up to one heartbeat
///     interval). Fire and forget: <see cref="Request" /> never blocks or fails a call. At most one request is in flight
///     and at most one is published per <see cref="MinInterval" />, so a burst of returned sends or waiting calls
///     publishes one broadcast, not one per call. A call refused before the send because a method whose last entry
///     ended with a returned send has no live handler asks again through <see cref="RequestAfterRefusal" />, at most once
///     per <see cref="RefusalInterval" /> per method, from one interval to <see cref="RefusalWindow" /> after that end
///     (AB#11786).
/// </summary>
internal sealed class CkMethodHandlerDiscoveryRequester(
    IDistributionEventHubService eventHub,
    TimeProvider timeProvider,
    ILogger<CkMethodHandlerDiscoveryRequester> logger)
{
    /// <summary>Minimum time between two discovery requests of this dispatcher.</summary>
    internal static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    ///     Minimum time between two discovery requests that refused calls of the same method ask for
    ///     (<see cref="RequestAfterRefusal" />, AB#11786). A handler that reconnects after the first request answers the
    ///     next one within this time; a hot loop of refused calls asks at most once per interval and method.
    /// </summary>
    internal static readonly TimeSpan RefusalInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     How long after the returned send that ended the last entry of a method its refused calls still ask for
    ///     discovery (AB#11786). A handler that is gone for good (crashed) is asked at most
    ///     <see cref="RefusalWindow" /> / <see cref="RefusalInterval" /> times; after it the calls are refused without a
    ///     request until a handler announces itself.
    /// </summary>
    internal static readonly TimeSpan RefusalWindow = TimeSpan.FromMinutes(5);

    /// <summary>Upper bound of the methods whose last refusal request is remembered (see <see cref="RequestAfterRefusal" />).</summary>
    internal const int MaxTrackedRefusals = 1024;

    /// <summary>
    ///     A publish that takes longer is abandoned (it may still complete), so a publish that waits for a lost broker
    ///     connection cannot block every later request.
    /// </summary>
    internal static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The discovery request of this dispatcher instance (also published at start).</summary>
    internal static CkMethodHandlerDiscoveryRequested CreateMessage(TimeProvider timeProvider) =>
        new(Guid.NewGuid(), timeProvider.GetUtcNow().UtcDateTime)
        {
            RequestingInstanceId = CkMethodDispatcherStartupService.DispatcherInstanceId
        };

    private readonly Lock _lock = new();
    private readonly Dictionary<string, long> _lastRefusalRequest = new(StringComparer.Ordinal);
    private bool _inFlight;
    private long _lastStartedTimestamp;
    private bool _started;

    /// <summary>Number of discovery requests this instance published (tests and diagnostics).</summary>
    internal int Published { get; private set; }

    /// <summary>Whether a publish is in flight (tests).</summary>
    internal bool InFlight
    {
        get
        {
            lock (_lock)
            {
                return _inFlight;
            }
        }
    }

    /// <summary>
    ///     Publishes a discovery request in the background unless one is in flight or the last one started less than
    ///     <see cref="MinInterval" /> ago. Returns <c>true</c> when a request was started.
    /// </summary>
    internal bool Request()
    {
        var now = timeProvider.GetTimestamp();
        lock (_lock)
        {
            if (_inFlight || (_started && timeProvider.GetElapsedTime(_lastStartedTimestamp, now) < MinInterval))
            {
                return false;
            }

            _inFlight = true;
            _started = true;
            _lastStartedTimestamp = now;
        }

        // Task.Run: a publish that waits for the broker connection must not hold the caller's thread
        _ = Task.Run(PublishAsync);
        return true;
    }

    /// <summary>
    ///     A call of <paramref name="methodKey" /> was refused before the send while the method has no live handler:
    ///     asks for discovery (<see cref="Request" />, so also within its <see cref="MinInterval" />) unless refused calls of
    ///     this method already asked less than <see cref="RefusalInterval" /> ago. The caller checks the
    ///     <see cref="RefusalWindow" />. Returns <c>true</c> when the interval of the method allowed a request (the global
    ///     throttle may still have held it back: a request in flight or just published reaches the same handlers).
    /// </summary>
    internal bool RequestAfterRefusal(string methodKey)
    {
        var now = timeProvider.GetTimestamp();
        lock (_lock)
        {
            if (_lastRefusalRequest.TryGetValue(methodKey, out var last) &&
                timeProvider.GetElapsedTime(last, now) < RefusalInterval)
            {
                return false;
            }

            if (_lastRefusalRequest.Count >= MaxTrackedRefusals && !_lastRefusalRequest.ContainsKey(methodKey))
            {
                // the methods come from the registry (announced ones), so this is a safety net: forget the ones whose
                // interval is over, they would be allowed again anyway
                foreach (var key in _lastRefusalRequest
                             .Where(e => timeProvider.GetElapsedTime(e.Value, now) >= RefusalInterval)
                             .Select(e => e.Key).ToList())
                {
                    _lastRefusalRequest.Remove(key);
                }

                if (_lastRefusalRequest.Count >= MaxTrackedRefusals)
                {
                    return false;
                }
            }

            _lastRefusalRequest[methodKey] = now;
        }

        Request();
        return true;
    }

    private async Task PublishAsync()
    {
        try
        {
            await BoundedPublish.PublishAsync(eventHub, CreateMessage(timeProvider), PublishTimeout, timeProvider,
                CancellationToken.None).ConfigureAwait(false);
            lock (_lock)
            {
                Published++;
            }
        }
        catch (Exception e)
        {
            // Not fatal: the handlers announce themselves with their next heartbeat anyway. The type only: nothing of a
            // call is in this message, but keep the log line free of anything a transport may quote.
            logger.LogWarning("Publishing the CK method handler discovery request failed ({ExceptionType})", e.GetType().Name);
        }
        finally
        {
            lock (_lock)
            {
                _inFlight = false;
            }
        }
    }
}
