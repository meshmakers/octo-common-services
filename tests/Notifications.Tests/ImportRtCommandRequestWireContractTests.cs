using System.Text.Json;
using MassTransit.Serialization;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Xunit;

namespace Notifications.Tests;

/// <summary>
///     Pins the wire contract of <see cref="ImportRtCommandRequest" /> for the optional, additive
///     <see cref="ImportRtCommandRequest.InitiatedBySubjectId" /> (AB#6392): the initiating caller travels with the
///     message, and a message of an older producer (no such field) still deserializes, with a null caller. The same holds
///     for the later additive members (principal kind, roles, AB#10592 client id).
/// </summary>
public class ImportRtCommandRequestWireContractTests
{
    private static readonly JsonSerializerOptions Options = SystemTextJsonMessageSerializer.Options;

    [Fact]
    public void InitiatedBySubjectId_RoundTrips()
    {
        var request = new ImportRtCommandRequest("tenant-1", ImportStrategy.Upsert, "cache-key")
        {
            InitiatedBySubjectId = "user-sub-1"
        };

        var json = JsonSerializer.Serialize(request, Options);
        var back = JsonSerializer.Deserialize<ImportRtCommandRequest>(json, Options);

        Assert.NotNull(back);
        Assert.Equal("tenant-1", back.TenantId);
        Assert.Equal(ImportStrategy.Upsert, back.ImportStrategy);
        Assert.Equal("cache-key", back.CacheFileKey);
        Assert.Equal("user-sub-1", back.InitiatedBySubjectId);
    }

    [Fact]
    public void MessageOfAnOlderProducer_DeserializesWithoutACaller()
    {
        // exactly what the previous contract serialized: no initiatedBySubjectId member
        var older = JsonSerializer.Serialize(
            new PreviousImportRtCommandRequest("tenant-1", ImportStrategy.Insert, "cache-key"), Options);

        var back = JsonSerializer.Deserialize<ImportRtCommandRequest>(older, Options);

        Assert.NotNull(back);
        Assert.Equal("tenant-1", back.TenantId);
        Assert.Null(back.InitiatedBySubjectId);
        // AB#8705: no principal kind on an older message reads as Unknown (restricted types refuse it)
        Assert.Equal(RtPrincipalKind.Unknown, back.InitiatedByPrincipalKind);
        // AB#10108: no roles on an older message read as null (the engine then fails closed on protected types)
        Assert.Null(back.InitiatedByRoleNames);
        // AB#10592: no client id on an older message reads as null (the import's log lines name the client 'none')
        Assert.Null(back.InitiatedByClientId);
    }

    [Fact]
    public void InitiatedByClientId_RoundTrips()
    {
        var request = new ImportRtCommandRequest("tenant-1", ImportStrategy.Upsert, "cache-key")
        {
            InitiatedBySubjectId = "user-sub-1", InitiatedByClientId = "ci-deploy"
        };

        var back = JsonSerializer.Deserialize<ImportRtCommandRequest>(JsonSerializer.Serialize(request, Options),
            Options);

        Assert.Equal("ci-deploy", back!.InitiatedByClientId);
        Assert.Equal("user-sub-1", back.InitiatedBySubjectId);
    }

    [Fact]
    public void InitiatedByRoleNames_RoundTrips_AndAnEmptyListStaysEmpty()
    {
        var withRoles = new ImportRtCommandRequest("tenant-1", ImportStrategy.Upsert, "cache-key")
        {
            InitiatedBySubjectId = "user-sub-1", InitiatedByRoleNames = ["NoteOwner", "Reader"]
        };
        var withoutRoles = withRoles with { InitiatedByRoleNames = [] };

        var back = JsonSerializer.Deserialize<ImportRtCommandRequest>(JsonSerializer.Serialize(withRoles, Options),
            Options);
        var backEmpty = JsonSerializer.Deserialize<ImportRtCommandRequest>(
            JsonSerializer.Serialize(withoutRoles, Options), Options);

        Assert.Equal(["NoteOwner", "Reader"], back!.InitiatedByRoleNames);
        Assert.NotNull(backEmpty!.InitiatedByRoleNames);
        Assert.Empty(backEmpty.InitiatedByRoleNames);
    }

    [Theory]
    [InlineData(RtPrincipalKind.Interactive)]
    [InlineData(RtPrincipalKind.Client)]
    [InlineData(RtPrincipalKind.Unknown)]
    public void InitiatedByPrincipalKind_RoundTrips(RtPrincipalKind kind)
    {
        var request = new ImportRtCommandRequest("tenant-1", ImportStrategy.Upsert, "cache-key")
        {
            InitiatedBySubjectId = "user-sub-1",
            InitiatedByPrincipalKind = kind
        };

        var json = JsonSerializer.Serialize(request, Options);
        var back = JsonSerializer.Deserialize<ImportRtCommandRequest>(json, Options);

        Assert.NotNull(back);
        Assert.Equal(kind, back.InitiatedByPrincipalKind);
    }

    // The contract as an older consumer compiled it: no InitiatedBySubjectId.
    private sealed record PreviousImportRtCommandRequest(string TenantId, ImportStrategy ImportStrategy,
        string CacheFileKey);

    [Fact]
    public void AnOlderConsumer_IgnoresTheNewField()
    {
        var request = new ImportRtCommandRequest("tenant-1", ImportStrategy.Upsert, "cache-key")
        {
            InitiatedBySubjectId = "user-sub-1",
            InitiatedByPrincipalKind = RtPrincipalKind.Client,
            InitiatedByRoleNames = ["NoteOwner"],
            InitiatedByClientId = "ci-deploy"
        };
        var json = JsonSerializer.Serialize(request, Options);

        var previous = JsonSerializer.Deserialize<PreviousImportRtCommandRequest>(json, Options);

        Assert.Equal(new PreviousImportRtCommandRequest("tenant-1", ImportStrategy.Upsert, "cache-key"), previous);
    }
}
