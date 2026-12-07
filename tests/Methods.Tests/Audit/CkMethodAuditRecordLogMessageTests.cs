using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Services.Methods.Audit;
using Xunit;

namespace Meshmakers.Octo.Services.Methods.Tests.Audit;

/// <summary>
///     The CK method audit event keeps the caller's subject for the stored record, but its service log form
///     (<see cref="AuditEvent.LogMessage" />, written by <c>LoggingAuditEventSink</c>) names only the client.
/// </summary>
public class CkMethodAuditRecordLogMessageTests
{
    private const string Subject = "65a0000000000000000000aa";

    private static CkMethodAuditRecord Record(string? clientId) => new()
    {
        TenantId = "meshtest",
        InvocationId = Guid.NewGuid(),
        MethodId = "System.Communication/Workload-1.Deploy",
        Transport = "gateway",
        Outcome = CkMethodAuditOutcomes.Success,
        CallerSubject = Subject,
        CallerClientId = clientId,
        Duration = TimeSpan.FromMilliseconds(7),
    };

    [Fact]
    public void UserCaller_LogMessageNamesTheClient_StoredMessageKeepsTheSubject()
    {
        var auditEvent = Record("octo-studio").ToAuditEvent();

        Assert.NotNull(auditEvent.LogMessage);
        Assert.Contains("client 'octo-studio'", auditEvent.LogMessage);
        Assert.DoesNotContain(Subject, auditEvent.LogMessage);
        Assert.Contains(Subject, auditEvent.Message);
        Assert.Equal(Subject, auditEvent.Metadata![CkMethodAuditEvent.Keys.CallerSubject]);
    }

    [Fact]
    public void CallerWithoutClientId_LogMessageSaysNone_NeverTheSubject()
    {
        var auditEvent = Record(null).ToAuditEvent();

        Assert.Contains("client 'none'", auditEvent.LogMessage);
        Assert.DoesNotContain(Subject, auditEvent.LogMessage);
    }

    [Fact]
    public void For_TakesTheClientOfTheRequestCaller_WhenNoTrustedClientIsGiven()
    {
        var request = TestData.Request(DateTime.UtcNow.AddMinutes(1)) with
        {
            Caller = new CkMethodCaller { SubjectId = Subject, ClientId = "octo-studio" }
        };

        var auditEvent = CkMethodAuditRecord.For(request, CkMethodAuditOutcomes.Success, "gateway",
            TimeSpan.FromMilliseconds(3)).ToAuditEvent();

        Assert.Contains("client 'octo-studio'", auditEvent.LogMessage);
        Assert.DoesNotContain(Subject, auditEvent.LogMessage);
    }

    [Fact]
    public void For_PrefersTheTrustedClient_OverTheClientTheMessageClaims()
    {
        var request = TestData.Request(DateTime.UtcNow.AddMinutes(1)) with
        {
            Caller = new CkMethodCaller { SubjectId = Subject, ClientId = "forged-client" }
        };

        var auditEvent = CkMethodAuditRecord.For(request, CkMethodAuditOutcomes.Success, "bus",
            TimeSpan.FromMilliseconds(3), callerSubject: Subject, callerClientId: "octo-cli").ToAuditEvent();

        Assert.Contains("client 'octo-cli'", auditEvent.LogMessage);
        Assert.DoesNotContain("forged-client", auditEvent.LogMessage);
        Assert.DoesNotContain(Subject, auditEvent.LogMessage);
    }
}
