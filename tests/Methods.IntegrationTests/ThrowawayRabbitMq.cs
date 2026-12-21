using System.Net;
using System.Net.Sockets;
using Testcontainers.RabbitMq;

namespace Meshmakers.Octo.Services.Methods.IntegrationTests;

/// <summary>
///     A RabbitMQ container of one single test that breaks it: refused logins, closed connections, a stopped broker.
///     Never the broker of <see cref="RabbitMqCollection" />, which the other tests share.
/// </summary>
public sealed class ThrowawayRabbitMq : IAsyncDisposable
{
    /// <summary>The user whose login a test refuses. The other side of a test connects as <c>guest</c>.</summary>
    public const string VictimUser = "heartbeat-it-user";

    public const string VictimPassword = "heartbeat-it-throwaway";

    private readonly RabbitMqContainer _container;

    private ThrowawayRabbitMq(int port)
    {
        Port = port;
        // A fixed host port, chosen free: Docker assigns a new random one when a container is stopped and started.
        _container = new RabbitMqBuilder("rabbitmq:3-management")
            .WithUsername("guest")
            .WithPassword("guest")
            .WithPortBinding(port, 5672)
            .Build();
    }

    public string Host => _container.Hostname;

    public int Port { get; }

    public static async Task<ThrowawayRabbitMq> StartAsync()
    {
        var broker = new ThrowawayRabbitMq(GetFreePort());
        try
        {
            await broker._container.StartAsync();
            await broker.ControlAsync("add_user", VictimUser, VictimPassword);
            await broker.ControlAsync("set_permissions", "-p", "/", VictimUser, ".*", ".*", ".*");
            return broker;
        }
        catch
        {
            await broker.DisposeAsync();
            throw;
        }
    }

    /// <summary>The broker stays reachable but refuses every login of the victim with ACCESS_REFUSED.</summary>
    public async Task RefuseVictimLoginsAsync()
    {
        await ControlAsync("change_password", VictimUser, "another-password");
        await ControlAsync("close_all_connections", "refused login test");
    }

    public Task AcceptVictimLoginsAsync() => ControlAsync("change_password", VictimUser, VictimPassword);

    /// <summary>
    ///     The broker raises its memory alarm: it stops reading from every connection that publishes, so a message that is
    ///     on its way is neither routed nor confirmed. Connections stay open and the broker still closes them.
    /// </summary>
    public Task BlockPublishersAsync() => ControlAsync("set_vm_memory_high_watermark", "0");

    public Task UnblockPublishersAsync() => ControlAsync("set_vm_memory_high_watermark", "0.4");

    /// <summary>The broker closes every connection with CONNECTION_FORCED (320), as at its own shutdown.</summary>
    public Task CloseAllConnectionsAsync(string reason) => ControlAsync("close_all_connections", reason);

    /// <summary>The broker freezes: connections stay open, nothing is answered or confirmed.</summary>
    public Task FreezeAsync() => _container.PauseAsync();

    public Task UnfreezeAsync() => _container.UnpauseAsync();

    public Task StopBrokerAsync() => _container.StopAsync();

    public async Task StartBrokerAsync()
    {
        await _container.StartAsync();
        await ControlAsync("await_startup");
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    private async Task ControlAsync(params string[] arguments)
    {
        var result = await _container.ExecAsync(["rabbitmqctl", .. arguments]);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"'rabbitmqctl {arguments[0]}' failed in the broker container (exit {result.ExitCode}): {result.Stderr}");
        }
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
