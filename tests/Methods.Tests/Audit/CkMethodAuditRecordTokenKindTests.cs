using System.Text.Json;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Services.Methods.Audit;
using Xunit;

namespace Meshmakers.Octo.Services.Methods.Tests.Audit;

/// <summary>
///     AB#10054: the optional token kind of the audit record is additive. A record without it serializes, deserializes and
///     becomes an event exactly as before; a record with it round-trips and writes the <c>tokenKind</c> key.
/// </summary>
public class CkMethodAuditRecordTokenKindTests
{
    private static readonly string[] KeysBeforeTokenKind =
    [
        CkMethodAuditEvent.Keys.InvocationId, CkMethodAuditEvent.Keys.MethodId, CkMethodAuditEvent.Keys.CkTypeId,
        CkMethodAuditEvent.Keys.TargetRtId, CkMethodAuditEvent.Keys.CallerSubject, CkMethodAuditEvent.Keys.CallerName,
        CkMethodAuditEvent.Keys.Transport, CkMethodAuditEvent.Keys.HandlerInstanceId, CkMethodAuditEvent.Keys.Outcome,
        CkMethodAuditEvent.Keys.DurationMs, CkMethodAuditEvent.Keys.ReplayOf,
    ];

    private static CkMethodAuditRecord Record(string? tokenKind = null) => new()
    {
        TenantId = "meshtest",
        InvocationId = Guid.Parse("6f1c2a0e-1d2b-4c3d-8e4f-5a6b7c8d9e0f"),
        MethodId = "System.Communication/Workload-1.Deploy",
        CkTypeId = "System.Communication/Workload-1",
        TargetRtId = "65a000000000000000000001",
        Transport = "fallback",
        Outcome = CkMethodAuditOutcomes.Success,
        CallerSubject = "ci-deploy-test-2",
        Duration = TimeSpan.FromMilliseconds(42),
        TokenKind = tokenKind,
    };

    [Fact]
    public void RecordWithoutTokenKind_RoundTripsUnchanged()
    {
        var record = Record();

        var json = JsonSerializer.Serialize(record);
        var back = JsonSerializer.Deserialize<CkMethodAuditRecord>(json);

        Assert.Equal(record, back);
        Assert.Null(back!.TokenKind);
    }

    [Fact]
    public void OldRecordJson_WithoutTheMember_Deserializes_WithNullTokenKind()
    {
        // the shape a producer without AB#10054 writes: no TokenKind property at all
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(Record()));
        var oldJson = JsonSerializer.Serialize(document.RootElement.EnumerateObject()
            .Where(p => p.Name != nameof(CkMethodAuditRecord.TokenKind))
            .ToDictionary(p => p.Name, p => p.Value));
        Assert.DoesNotContain(nameof(CkMethodAuditRecord.TokenKind), oldJson, StringComparison.Ordinal);

        var back = JsonSerializer.Deserialize<CkMethodAuditRecord>(oldJson);

        Assert.Equal(Record(), back);
    }

    [Theory]
    [InlineData(CkMethodAuditTokenKinds.User)]
    [InlineData(CkMethodAuditTokenKinds.Service)]
    public void RecordWithTokenKind_RoundTrips(string tokenKind)
    {
        var record = Record(tokenKind);

        var back = JsonSerializer.Deserialize<CkMethodAuditRecord>(JsonSerializer.Serialize(record));

        Assert.Equal(record, back);
        Assert.Equal(tokenKind, back!.TokenKind);
    }

    [Fact]
    public void EventWithoutTokenKind_HasExactlyTheKeysOfBefore()
    {
        var e = Record().ToAuditEvent();

        Assert.Equal(KeysBeforeTokenKind.Order(StringComparer.Ordinal),
            e.Metadata!.Keys.Order(StringComparer.Ordinal));
        Assert.False(e.Metadata.ContainsKey(CkMethodAuditEvent.Keys.TokenKind));
        Assert.DoesNotContain("tokenKind", JsonSerializer.Serialize(e.Metadata), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void EmptyTokenKind_WritesNoKey(string? tokenKind)
    {
        var e = Record(tokenKind).ToAuditEvent();

        Assert.False(e.Metadata!.ContainsKey(CkMethodAuditEvent.Keys.TokenKind));
    }

    [Theory]
    [InlineData(CkMethodAuditTokenKinds.User)]
    [InlineData(CkMethodAuditTokenKinds.Service)]
    public void EventWithTokenKind_WritesTheKey_AndKeepsEverythingElse(string tokenKind)
    {
        var before = Record().ToAuditEvent();
        var e = Record(tokenKind).ToAuditEvent();

        Assert.Equal("tokenKind", CkMethodAuditEvent.Keys.TokenKind);
        Assert.Equal(tokenKind, e.Metadata![CkMethodAuditEvent.Keys.TokenKind]);
        Assert.Equal(KeysBeforeTokenKind.Length + 1, e.Metadata.Count);
        foreach (var key in KeysBeforeTokenKind)
        {
            Assert.Equal(before.Metadata![key], e.Metadata[key]);
        }

        Assert.Equal(before.Message, e.Message);
        Assert.Equal(before.Level, e.Level);
        Assert.Equal(before.Category, e.Category);
    }

    [Fact]
    public void TokenKind_IsCleanedLikeEveryOtherText()
    {
        var e = Record("service\nforged").ToAuditEvent();

        Assert.Equal("service forged", e.Metadata![CkMethodAuditEvent.Keys.TokenKind]);
    }

    [Fact]
    public void EventMetadata_WithAndWithoutTokenKind_DeserializesAsADictionary()
    {
        foreach (var record in new[] { Record(), Record(CkMethodAuditTokenKinds.Service) })
        {
            var e = record.ToAuditEvent();
            var json = JsonSerializer.Serialize(e.Metadata);

            var back = JsonSerializer.Deserialize<Dictionary<string, string?>>(json);

            Assert.Equal(e.Metadata!.Count, back!.Count);
            Assert.Equal(record.TokenKind is null, !back.ContainsKey(CkMethodAuditEvent.Keys.TokenKind));
        }
    }

    [Fact]
    public void AuditEventLevel_IsUnchangedByTokenKind()
    {
        Assert.Equal(AuditEventLevel.Information, Record(CkMethodAuditTokenKinds.User).ToAuditEvent().Level);
    }
}
