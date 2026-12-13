using System.Text.Json;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Xunit;

namespace Contracts.Tests.DistributionEventHub;

/// <summary>
///     AB#10950: the structured blockers of a <c>CK_UPGRADE_BLOCKED</c> pre-check answer are additive on the wire
///     (System.Text.Json, as the event hub transport): they round-trip with the member names of the REST refusal, and
///     an answer of an older asset repository (no members) reads as empty lists.
/// </summary>
public class CkImportPreCheckResponseBlockersTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static CkImportUpgradeBlocker Blocker() => new()
    {
        Dependent = "Energy-2.1.0", Update = "Basic-3.0.0", Kind = "DependencyPin", Subject = "Basic-[2.0,3.0)",
        Code = "CK_PIN_UNSATISFIED", Message = "Energy-2.1.0 pins Basic-[2.0,3.0).", DependentIsInUpdateSet = false,
        SuggestedDependentUpdate = "Energy-3.0.0", ResolveHint = "Import Energy-3.0.0 in the same set."
    };

    [Fact]
    public void RefuseUpgradeBlocked_RoundTripsUpdateSetAndBlockers()
    {
        var sent = CkImportPreCheckResponse.RefuseUpgradeBlocked("blocked", ["Basic-3.0.0"], [Blocker()],
            ["Energy-2.1.0 [DependencyPin Basic-[2.0,3.0)] by Basic-3.0.0"]);

        var received =
            JsonSerializer.Deserialize<CkImportPreCheckResponse>(JsonSerializer.Serialize(sent, Web), Web);

        Assert.NotNull(received);
        Assert.False(received.Accepted);
        Assert.Equal(CkImportPreCheckResponse.UpgradeBlockedCode, received.ErrorCode);
        Assert.Equal(["Basic-3.0.0"], received.UpdateSet);
        Assert.Equal([Blocker()], received.Blockers);
        Assert.Single(received.Details);
    }

    [Fact]
    public void Blocker_UsesTheMemberNamesOfTheRestRefusal()
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(Blocker(), Web));

        var names = document.RootElement.EnumerateObject().Select(p => p.Name).ToList();

        Assert.Equal(
        [
            "dependent", "update", "kind", "subject", "code", "message", "dependentIsInUpdateSet",
            "suggestedDependentUpdate", "resolveHint"
        ], names);
    }

    [Fact]
    public void AnswerOfAnOlderAssetRepository_ReadsAsEmptyLists()
    {
        const string old = """{"accepted":false,"errorCode":"CK_UPGRADE_BLOCKED","message":"m","details":["d"]}""";

        var received = JsonSerializer.Deserialize<CkImportPreCheckResponse>(old, Web);

        Assert.NotNull(received);
        Assert.Empty(received.UpdateSet);
        Assert.Empty(received.Blockers);
    }
}
