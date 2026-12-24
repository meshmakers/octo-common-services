using System.Collections.Concurrent;
using Meshmakers.Octo.Common.DistributionEventHub;
using Meshmakers.Octo.Common.DistributionEventHub.Configuration.Options;
using Meshmakers.Octo.Common.DistributionEventHub.Consumers;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Meshmakers.Octo.Services.Infrastructure.Initialization;
using Meshmakers.Octo.Services.Methods.Authorization;
using Meshmakers.Octo.Services.Methods.Handlers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Meshmakers.Octo.Services.Methods.IntegrationTests;

/// <summary>
///     The announcements of a handler host after an outage of the broker, each test against a broker of its own: the host
///     must announce its methods again without a restart, whatever ended the connection and whenever it ended.
/// </summary>
[Trait("Category", "Integration")]
public sealed class CkMethodHandlerOutageTests : IAsyncLifetime
{
    private const string MethodId = "Sample.Accounts/Account.ChangePassword-1";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    /// <summary>Reconnecting takes MassTransit up to about 40 s; the announcement must follow it.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(90);

    private readonly string _prefix = $"outage-{Guid.NewGuid():N}";
    private readonly AnnouncementSends _sends = new();
    private readonly Announcements _received = new();
    private ThrowawayRabbitMq _broker = null!;
    private ServiceProvider _handler = null!;
    private ServiceProvider _caller = null!;
    private IHostedService _heartbeat = null!;

    public async ValueTask InitializeAsync()
    {
        _broker = await ThrowawayRabbitMq.StartAsync();

        var caller = BaseServices("guest", "guest");
        caller.AddSingleton(_received);
        caller.AddDistributionEventHub(c =>
        {
            c.UniqueServiceAddress = "Caller";
            c.AutomaticallyStartBusDuringStartup = false;
            c.AddBroadcastEventConsumer<AnnouncementCapture, CkMethodHandlerAnnounced>();
        });
        _caller = caller.BuildServiceProvider();
        await StartBusAsync(_caller);

        var handler = BaseServices(ThrowawayRabbitMq.VictimUser, ThrowawayRabbitMq.VictimPassword);
        handler.AddDistributionEventHub(c =>
        {
            c.UniqueServiceAddress = "Handler";
            c.AutomaticallyStartBusDuringStartup = false;
            c.AddCkMethodHandlerDiscovery();
        });
        handler.AddSingleton<ICkMethodDefinitionSource, NoDefinitions>(); // no CK cache in this host
        _sends.DecorateEventHubService(handler);
        handler.AddSingleton<ICkMethodAuthorizationEvaluator, AllowAnyCallerEvaluator>();
        handler.AddCkMethodHandlers("Handler", m => m.Handle<Handler>(MethodId));
        handler.Configure<CkMethodHandlerOptions>(o =>
        {
            o.HeartbeatInterval = Interval;
            o.Ttl = Interval * 3;
            o.ValidateRegistrations = false;
        });
        _handler = handler.BuildServiceProvider();
        await StartBusAsync(_handler);
        _heartbeat = _handler.GetServices<IHostedService>().OfType<CkMethodHandlerHeartbeatService>().Single();
        await _heartbeat.StartAsync(CancellationToken.None);
        await WaitForNewAnnouncementAsync("before the outage");
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        foreach (var provider in new[] { _handler, _caller })
        {
            if (provider == null)
            {
                continue;
            }

            try
            {
                if (provider == _handler)
                {
                    await _heartbeat.StopAsync(timeout.Token);
                }

                await provider.GetRequiredService<IEventHubControl>().StopAsync(timeout.Token);
            }
            catch
            {
                // The broker may be gone; the container is removed anyway.
            }

            await provider.DisposeAsync();
        }

        await _broker.DisposeAsync();
    }

    [Fact]
    public async Task BrokerRestartedBetweenTwoHeartbeats_IsAnnouncedAgain()
    {
        await _broker.StopBrokerAsync();
        await _broker.StartBrokerAsync();

        await WaitForNewAnnouncementAsync("after the restart");
    }

    [Fact]
    public async Task BrokerStopsWhileAHeartbeatIsSent_IsAnnouncedAgain()
    {
        await _sends.InterceptNextAsync(_broker.StopBrokerAsync);
        await Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await _broker.StartBrokerAsync();

        await WaitForNewAnnouncementAsync("after the restart");
    }

    [Fact]
    public async Task BrokerFreezesWhileAHeartbeatIsSentAndIsRestarted_IsAnnouncedAgain()
    {
        await _sends.InterceptNextAsync(_broker.FreezeAsync);
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await _broker.UnfreezeAsync();
        await _broker.StopBrokerAsync();
        await _broker.StartBrokerAsync();

        await WaitForNewAnnouncementAsync("after the restart");
    }

    /// <summary>
    ///     The moment of the fault seen in a dump of a hanging service: the broker closes the channel (320) while an
    ///     announcement waits for its publisher confirm. RabbitMQ.Client 7.2 disposes such a channel without failing the
    ///     open confirm, so that publish never returns by itself; the heartbeat must not wait for it, and the abandoned wait
    ///     must end too.
    /// </summary>
    [Fact]
    public async Task BrokerClosesTheChannelWhileAnAnnouncementWaitsForItsConfirm_IsAnnouncedAgain()
    {
        // The alarm is raised before the announcement leaves: the broker does not read it, so its confirm cannot come.
        await _sends.InterceptNextAsync(_broker.BlockPublishersAsync);
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal("not completed", _sends.InterceptedState);

        await _broker.CloseAllConnectionsAsync("confirm pending test");
        await _broker.UnblockPublishersAsync();

        await WaitForNewAnnouncementAsync("after the channel was closed under a pending confirm");

        // The abandoned publish was cancelled: no wait of it is left behind.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (_sends.InterceptedState == "not completed" && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.NotEqual("not completed", _sends.InterceptedState);
    }

    [Fact]
    public async Task BrokerIsAwayForManyHeartbeats_IsAnnouncedAgain()
    {
        await _broker.StopBrokerAsync();
        var gone = DateTime.UtcNow;
        await Task.Delay(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        var back = DateTime.UtcNow;
        await _broker.StartBrokerAsync();

        await WaitForNewAnnouncementAsync("after the long outage");

        // What was abandoned during the outage must not arrive in a burst afterwards.
        await Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var late = _received.Messages.Count(m => m.Timestamp > gone && m.Timestamp < back);
        Assert.True(late <= 1, $"{late} announcements of the outage arrived after it. {_sends.Describe()}");
    }

    [Fact]
    public async Task BrokerRefusesTheLogin_IsAnnouncedAgain()
    {
        await _broker.RefuseVictimLoginsAsync();
        await Task.Delay(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await _broker.AcceptVictimLoginsAsync();

        await WaitForNewAnnouncementAsync("after the login works again");
    }

    private async Task WaitForNewAnnouncementAsync(string when)
    {
        // Announcements written before this moment do not count, however late they arrive.
        var since = DateTime.UtcNow;
        var deadline = since + Patience;
        while (!_received.Messages.Any(m => m.Timestamp > since))
        {
            Assert.True(DateTime.UtcNow < deadline,
                $"No announcement {when} within {Patience}. Sends of the handler host: {_sends.Describe()}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Announced {when} after {(DateTime.UtcNow - since).TotalSeconds:F1} s. {_sends.Describe()}");
    }

    private ServiceCollection BaseServices(string user, string password)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.Configure<DistributionEventHubOptions>(o =>
        {
            o.InstancePrefix = _prefix;
            o.BrokerHost = _broker.Host;
            o.BrokerPort = (ushort)_broker.Port;
            o.BrokerUser = user;
            o.BrokerPassword = password;
        });
        return services;
    }

    private static async Task StartBusAsync(ServiceProvider provider)
    {
        await provider.GetRequiredService<IEventHubControl>().StartAsync();
        using var scope = provider.CreateScope();
        foreach (var service in scope.ServiceProvider.GetServices<IAsyncInitializationService>().OrderBy(s => s.Order))
        {
            await service.InitializeAsync();
        }
    }

    public sealed record Parameters
    {
        public required string NewPassword { get; init; }
    }

    private sealed class Handler : ICkMethodHandler<Parameters>
    {
        public Task<CkMethodOutcome> HandleAsync(CkMethodContext<Parameters> context,
            CancellationToken cancellationToken) => Task.FromResult(CkMethodOutcome.Ok());
    }

    private sealed class NoDefinitions : ICkMethodDefinitionSource
    {
        public IReadOnlyList<string> TenantIds { get; } = ["octosystem"];

        public CkMethodDto? Find(string qualifiedMethodId) => null;
    }

    private sealed class Announcements
    {
        public ConcurrentQueue<CkMethodHandlerAnnounced> Messages { get; } = new();
    }

    private sealed class AnnouncementCapture(Announcements announcements) : IDistributedConsumer<CkMethodHandlerAnnounced>
    {
        public Task ConsumeAsync(IDistributedContext<CkMethodHandlerAnnounced> context)
        {
            announcements.Messages.Enqueue(context.Message);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    ///     Follows every announcement on its way to the broker and can break the broker right before one leaves. It sits in
    ///     front of the event hub service of the handler host, so it sees the announcement whatever transport carries it.
    /// </summary>
    private sealed class AnnouncementSends : IDistributionEventHubService
    {
        private readonly ConcurrentDictionary<Guid, (DateTime Started, string State)> _sends = new();
        private IDistributionEventHubService _inner = null!;
        private Func<Task>? _interception;
        private Guid? _interceptedId;
        private TaskCompletionSource _intercepted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Puts this observer in front of the hub service the registration of the host created.</summary>
        public void DecorateEventHubService(ServiceCollection services)
        {
            var descriptor = services.Last(d => d.ServiceType == typeof(IDistributionEventHubService));
            services.Remove(descriptor);
            services.AddSingleton<IDistributionEventHubService>(provider =>
            {
                _inner = (IDistributionEventHubService)ActivatorUtilities.CreateInstance(provider,
                    descriptor.ImplementationType!);
                return this;
            });
        }

        /// <summary>Completes when <paramref name="action" /> has run and the send goes on.</summary>
        public Task InterceptNextAsync(Func<Task> action)
        {
            _intercepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _interception, action);
            return _intercepted.Task;
        }

        /// <summary>The state of the send that was intercepted last, <c>null</c> before one was.</summary>
        public string? InterceptedState =>
            _interceptedId is { } id && _sends.TryGetValue(id, out var send) ? send.State : null;

        public string Describe()
        {
            var sends = _sends.Values.OrderBy(s => s.Started).ToList();
            return $"{sends.Count} started, {sends.Count(s => s.State == "sent")} sent; " +
                   string.Join("; ", sends.TakeLast(3).Select(s =>
                       $"started {(DateTime.UtcNow - s.Started).TotalSeconds:F0} s ago: {s.State}"));
        }

        public async Task PublishAsync<T>(T message, CancellationToken? cancellationToken = null) where T : class
        {
            if (message is not CkMethodHandlerAnnounced announcement)
            {
                await _inner.PublishAsync(message, cancellationToken).ConfigureAwait(false);
                return;
            }

            var id = announcement.CorrelationId;
            _sends[id] = (DateTime.UtcNow, "not completed");
            try
            {
                if (Interlocked.Exchange(ref _interception, null) is { } action)
                {
                    _interceptedId = id;
                    await action().ConfigureAwait(false);
                    _intercepted.TrySetResult();
                }

                await _inner.PublishAsync(message, cancellationToken).ConfigureAwait(false);
                End(id, "sent");
            }
            catch (Exception e)
            {
                End(id, $"failed ({e.GetType().Name})");
                throw;
            }
        }

        private void End(Guid id, string state) => _sends[id] = _sends[id] with { State = state };

        public Task<Task> SendAsync<T>(Uri address, T message, CancellationToken? cancellationToken = null)
            where T : class => _inner.SendAsync(address, message, cancellationToken);

        public Task ScheduleRecurringSendAsync<T>(T message, string destinationQueueAddress,
            RecurringSchedulingOptions recurringSchedulingOptions) where T : class =>
            _inner.ScheduleRecurringSendAsync(message, destinationQueueAddress, recurringSchedulingOptions);

        public Task CancelScheduledRecurringSendAsync(string scheduleId, string scheduleGroup) =>
            _inner.CancelScheduledRecurringSendAsync(scheduleId, scheduleGroup);

        public Task SendToExchangeAsync<T>(string exchangeName, string routingKey, T message,
            CancellationToken? cancellationToken = null) where T : class =>
            _inner.SendToExchangeAsync(exchangeName, routingKey, message, cancellationToken);

        public Task<TResponse> GetCommandResponseAsync<TRequest, TResponse>(string commandAddress, TRequest request,
            CancellationToken cancellationToken = default, TimeSpan? timeout = default)
            where TRequest : class where TResponse : class =>
            _inner.GetCommandResponseAsync<TRequest, TResponse>(commandAddress, request, cancellationToken, timeout);

        public Task<TResponse> GetCommandResponseAsync<TRequest, TResponse>(string commandAddress, TRequest request,
            CommandSendOptions options, CancellationToken cancellationToken = default)
            where TRequest : class where TResponse : class =>
            _inner.GetCommandResponseAsync<TRequest, TResponse>(commandAddress, request, options, cancellationToken);
    }
}
