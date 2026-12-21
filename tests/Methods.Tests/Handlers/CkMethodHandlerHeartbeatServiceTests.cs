using FakeItEasy;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Meshmakers.Octo.Services.Methods.Handlers;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Xunit;

namespace Meshmakers.Octo.Services.Methods.Tests.Handlers;

/// <summary>
///     A host that is disposed while it stops (a test host torn down from two sides) may dispose the service before its
///     <c>StopAsync</c> runs; the stop must still complete and withdraw the handler.
/// </summary>
public class CkMethodHandlerHeartbeatServiceTests
{
    [Fact]
    public async Task StopAsync_AfterDispose_CompletesAndWithdraws()
    {
        var host = HostFixture.With(new ChangePasswordHandler(), TestData.Definition());
        host.Instance.Started.SetResult();
        var eventHub = A.Fake<IDistributionEventHubService>();
        var heartbeat = new CkMethodHandlerHeartbeatService(host.Instance, host.Publisher(eventHub),
            Options.Create(new CkMethodHandlerOptions()), host.Time,
            new FakeLogger<CkMethodHandlerHeartbeatService>(host.Logs));
        var cancellationToken = TestContext.Current.CancellationToken;

        await heartbeat.StartAsync(cancellationToken);
        await heartbeat.DisposeAsync();
        var stopping = Record.ExceptionAsync(() => heartbeat.StopAsync(cancellationToken));

        Assert.Null(await stopping);
        A.CallTo(() => eventHub.PublishAsync(A<CkMethodHandlerWithdrawn>._, A<CancellationToken?>._))
            .MustHaveHappenedOnceExactly();
    }
}
