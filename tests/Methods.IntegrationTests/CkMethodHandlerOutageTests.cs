using System.Collections.Concurrent;
using MassTransit;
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
        handler.AddSingleton<ICkMethodAuthorizationEvaluator, AllowAnyCallerEvaluator>();
        handler.AddCkMethodHandlers("Handler", m => m.Handle<Handler>(MethodId));
        handler.Configure<CkMethodHandlerOptions>(o =>
        {
            o.HeartbeatInterval = Interval;
            o.Ttl = Interval * 3;
            o.ValidateRegistrations = false;
        });
        _handler = handler.BuildServiceProvider();
        _handler.GetRequiredService<IBusControl>().ConnectSendObserver(_sends);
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

    /// <summary>Follows every announcement on its way to the broker and can break the broker right before one leaves.</summary>
    private sealed class AnnouncementSends : ISendObserver
    {
        private readonly ConcurrentDictionary<Guid, (DateTime Started, string State)> _sends = new();
        private Func<Task>? _interception;
        private TaskCompletionSource _intercepted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when <paramref name="action" /> has run and the send goes on.</summary>
        public Task InterceptNextAsync(Func<Task> action)
        {
            _intercepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _interception, action);
            return _intercepted.Task;
        }

        public string Describe()
        {
            var sends = _sends.Values.OrderBy(s => s.Started).ToList();
            return $"{sends.Count} started, {sends.Count(s => s.State == "sent")} sent; " +
                   string.Join("; ", sends.TakeLast(3).Select(s =>
                       $"started {(DateTime.UtcNow - s.Started).TotalSeconds:F0} s ago: {s.State}"));
        }

        public async Task PreSend<T>(SendContext<T> context) where T : class
        {
            if (context.Message is not CkMethodHandlerAnnounced)
            {
                return;
            }

            _sends[context.MessageId!.Value] = (DateTime.UtcNow, "not completed");
            if (Interlocked.Exchange(ref _interception, null) is { } action)
            {
                await action();
                _intercepted.TrySetResult();
            }
        }

        public Task PostSend<T>(SendContext<T> context) where T : class => EndAsync(context, "sent");

        public Task SendFault<T>(SendContext<T> context, Exception exception) where T : class =>
            EndAsync(context, $"failed ({exception.GetType().Name})");

        private Task EndAsync<T>(SendContext<T> context, string state) where T : class
        {
            if (context.Message is CkMethodHandlerAnnounced)
            {
                _sends[context.MessageId!.Value] = _sends[context.MessageId!.Value] with { State = state };
            }

            return Task.CompletedTask;
        }
    }
}
