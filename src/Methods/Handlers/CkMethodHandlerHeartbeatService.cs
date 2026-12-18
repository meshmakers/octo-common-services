using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Services.Methods.Handlers;

/// <summary>
///     Re-announces the handler instance every <see cref="CkMethodHandlerOptions.HeartbeatInterval" />, sooner after an
///     announcement that could not be sent, and, on graceful shutdown, publishes <c>CkMethodHandlerWithdrawn</c> before
///     removing the method endpoints. The bus is still running at that point: common-services never stops it (contract
///     C12). Every step has a time limit: without a broker neither the loop nor the shutdown waits for its return.
/// </summary>
internal sealed class CkMethodHandlerHeartbeatService(
    CkMethodHandlerInstance instance,
    CkMethodAnnouncementPublisher publisher,
    IOptions<CkMethodHandlerOptions> options,
    TimeProvider timeProvider,
    ILogger<CkMethodHandlerHeartbeatService> logger) : IHostedService, IAsyncDisposable
{
    /// <summary>Time for removing all method endpoints; what is left is removed with the process.</summary>
    internal static readonly TimeSpan RemoveEndpointsTimeLimit = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _stopping = new();
    private Task? _loop;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _loop = Task.Run(() => RunAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_loop != null)
        {
            try
            {
                await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // host shutdown timeout
            }
        }

        if (!instance.Started.Task.IsCompletedSuccessfully)
        {
            return;
        }

        instance.MarkWithdrawn();
        if (await publisher.WithdrawAsync(instance.CreateWithdrawal(), cancellationToken).ConfigureAwait(false))
        {
            logger.LogInformation("CK method handler {ServiceName}@{InstanceId} withdrawn", instance.ServiceName,
                instance.InstanceId);
        }

        using var limit = new CancellationTokenSource(RemoveEndpointsTimeLimit, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        foreach (var handle in instance.TakeEndpointHandles())
        {
            try
            {
                await handle.DisposeAsync().AsTask().WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Removing a CK method endpoint failed");
            }
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await instance.Started.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            // startup failed; it is logged by the initializer
            return;
        }

        var interval = options.Value.HeartbeatInterval;
        var retryDelay = interval < CkMethodAnnouncementPublisher.RetryDelay
            ? interval
            : CkMethodAnnouncementPublisher.RetryDelay;
        try
        {
            // FailingSince: the first announcement, sent by the startup service, may have failed already
            var sent = publisher.FailingSince == null;
            while (true)
            {
                await Task.Delay(sent ? interval : retryDelay, timeProvider, cancellationToken).ConfigureAwait(false);
                if (instance.Withdrawn)
                {
                    return;
                }

                sent = await publisher.AnnounceAsync(instance.CreateAnnouncement(), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // stopping
        }
    }

    // Not disposed: the host may dispose this service before StopAsync runs, which must still cancel it.
    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
    }
}
