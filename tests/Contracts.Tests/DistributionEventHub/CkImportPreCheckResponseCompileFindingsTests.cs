using System.Text.Json;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Xunit;

namespace Contracts.Tests.DistributionEventHub;

/// <summary>
///     AB#10950: the compile findings of a <c>CK_MODEL_COMPILE_FAILED</c> pre-check answer are additive on the wire
///     (System.Text.Json, as the event hub transport): they round-trip with the member names of the REST refusal's
///     <c>errors</c>/<c>warnings</c>, and an answer of an older asset repository reads as empty lists.
/// </summary>
public class CkImportPreCheckResponseCompileFindingsTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static CkImportCompileFinding Finding(string level) => new()
    {
        MessageNumber = 42, Level = level, File = "types/pump.yaml", ElementPath = "MyModel/Pump-1.FlowRate",
        Message = "Attribute 'FlowRate' is not defined.",
        Parameters = new Dictionary<string, string> { ["attribute"] = "FlowRate" }
    };

    [Fact]
    public void RefuseCompileFailed_RoundTripsFileNameErrorsAndWarnings()
    {
        var sent = CkImportPreCheckResponse.RefuseCompileFailed("does not compile", "draft.zip",
            [Finding("Error")], [Finding("Warning")], ["[42] Attribute 'FlowRate' is not defined."]);

        var received =
            JsonSerializer.Deserialize<CkImportPreCheckResponse>(JsonSerializer.Serialize(sent, Web), Web);

        Assert.NotNull(received);
        Assert.False(received.Accepted);
        Assert.Equal(CkImportPreCheckResponse.CompileFailedCode, received.ErrorCode);
        Assert.Equal("draft.zip", received.FileName);
        var error = Assert.Single(received.CompileErrors);
        Assert.Equal(42, error.MessageNumber);
        Assert.Equal("Error", error.Level);
        Assert.Equal("types/pump.yaml", error.File);
        Assert.Equal("MyModel/Pump-1.FlowRate", error.ElementPath);
        Assert.Equal("Attribute 'FlowRate' is not defined.", error.Message);
        Assert.Equal("FlowRate", error.Parameters["attribute"]);
        Assert.Equal("Warning", Assert.Single(received.CompileWarnings).Level);
        Assert.Single(received.Details);
    }

    [Fact]
    public void Finding_UsesTheMemberNamesOfTheRestRefusal()
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(Finding("Error"), Web));

        var names = document.RootElement.EnumerateObject().Select(p => p.Name).ToList();

        Assert.Equal(["messageNumber", "level", "file", "elementPath", "message", "parameters"], names);
    }

    [Fact]
    public void AnswerOfAnOlderAssetRepository_ReadsAsEmptyLists()
    {
        const string old =
            """{"accepted":false,"errorCode":"CK_MODEL_COMPILE_FAILED","message":"m","details":["[42] x"]}""";

        var received = JsonSerializer.Deserialize<CkImportPreCheckResponse>(old, Web);

        Assert.NotNull(received);
        Assert.Null(received.FileName);
        Assert.Empty(received.CompileErrors);
        Assert.Empty(received.CompileWarnings);
    }
}
