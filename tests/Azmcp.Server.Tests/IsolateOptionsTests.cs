using System.Text.Json;
using Azmcp.Server.Models;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class IsolateOptionsTests
{
    private const string ResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Web/sites/app-test";
    private const string VirtualMachineResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Compute/virtualMachines/vm-test";

    [Fact]
    public void PreviewAcceptsBoundedIncidentContext()
    {
        var options = Parse(
            $$"""
            {"action":"preview","target":"20.10.20.30","hostname":"app.example.cn",
             "port":443,"path":"/health","ticket":"INC-42","selectedResourceId":"{{ResourceId}}"}
            """);

        Assert.Equal("preview", options.Action);
        Assert.Equal(443, options.Port);
        Assert.Equal(ResourceId, options.SelectedResourceId);
    }

    [Fact]
    public void PreviewAcceptsDirectResourceId()
    {
        var options = Parse($$"""
            {"action":"preview","target":"{{ResourceId}}","ticket":"INC-42"}
            """);

        Assert.Equal(ResourceId, options.Target);
        Assert.Null(options.SelectedResourceId);
    }

    [Fact]
    public void PreviewAcceptsDirectVirtualMachineResourceId()
    {
        var options = Parse($$"""
            {"action":"preview","target":"{{VirtualMachineResourceId}}","ticket":"INC-42"}
            """);

        Assert.Equal(VirtualMachineResourceId, options.Target);
        Assert.Null(options.NetworkDirection);
    }

    [Theory]
    [InlineData(VirtualMachineIsolationDirection.Inbound)]
    [InlineData(VirtualMachineIsolationDirection.Outbound)]
    [InlineData(VirtualMachineIsolationDirection.Both)]
    public void PreviewAcceptsVirtualMachineNetworkDirection(string networkDirection)
    {
        var options = Parse($$"""
            {"action":"preview","target":"{{VirtualMachineResourceId}}","ticket":"INC-42",
             "networkDirection":"{{networkDirection}}"}
            """);

        Assert.Equal(networkDirection, options.NetworkDirection);
    }

    [Fact]
    public void PreviewRejectsConflictingResourceIds()
    {
        Assert.Throws<ToolInputException>(() => Parse($$"""
            {"action":"preview","target":"{{ResourceId}}","ticket":"INC-42",
             "selectedResourceId":"{{ResourceId}}-other"}
            """));
    }

    [Fact]
    public void ConfirmAcceptsExactUuidAndSha256()
    {
        var options = Parse(
            $$"""
            {"action":"confirm","operationId":"{{Guid.NewGuid():D}}",
             "planDigest":"{{new string('a', 64)}}","confirmation":"APPROVE"}
            """);

        Assert.Equal("confirm", options.Action);
        Assert.Equal(64, options.PlanDigest!.Length);
    }

    [Fact]
    public void ConfirmCanOmitConfirmationForElicitation()
    {
        var options = Parse(
            $$"""
            {"action":"confirm","operationId":"{{Guid.NewGuid():D}}",
             "planDigest":"{{new string('a', 64)}}"}
            """);

        Assert.Null(options.Confirmation);
    }

    [Fact]
    public void StatusAcceptsOnlyOperationId()
    {
        var operationId = Guid.NewGuid();
        var options = Parse($$"""
            {"action":"status","operationId":"{{operationId:D}}"}
            """);

        Assert.Equal("status", options.Action);
        Assert.Equal(operationId, options.OperationId);
    }

    [Fact]
    public void CancelAcceptsOperationIdAndAuditReason()
    {
        var operationId = Guid.NewGuid();
        var options = Parse($$"""
            {"action":"cancel","operationId":"{{operationId:D}}","reason":"Duplicate request"}
            """);

        Assert.Equal("cancel", options.Action);
        Assert.Equal(operationId, options.OperationId);
        Assert.Equal("Duplicate request", options.Reason);
    }

    [Theory]
    [InlineData("20.10.20.30")]
    [InlineData("app.example.cn")]
    public void QueryAcceptsIpOrHostnameTarget(string target)
    {
        var options = Parse($$"""
            {"action":"query","target":"{{target}}","operationStatus":"Queued","limit":25}
            """);

        Assert.Equal(target, options.Target);
        Assert.Equal("Queued", options.OperationStatus);
        Assert.Equal(25, options.Limit);
    }

    [Fact]
    public void QueryAcceptsResourceIdWithDefaultLimit()
    {
        var options = Parse($$"""
            {"action":"query","target":"{{ResourceId}}"}
            """);

        Assert.Equal(ResourceId, options.Target);
        Assert.Equal(20, options.Limit);
        Assert.Null(options.OperationStatus);
    }

    [Theory]
    [InlineData("""{"action":"preview","target":"20.10.20.30","ticket":"INC-42","operationId":"x"}""")]
    [InlineData("""{"action":"confirm","operationId":"11111111-1111-1111-1111-111111111111","planDigest":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","confirmation":"APPROVE","target":"20.10.20.30"}""")]
    [InlineData("""{"action":"preview","target":"not a hostname","ticket":"INC-42"}""")]
    [InlineData("""{"action":"preview","target":"/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg/providers/Microsoft.Web/sites/app/slots/staging","ticket":"INC-42"}""")]
    [InlineData("""{"action":"preview","target":"20.10.20.30","port":0,"ticket":"INC-42"}""")]
    [InlineData("""{"action":"preview","target":"20.10.20.30","path":"admin","ticket":"INC-42"}""")]
    [InlineData("""{"action":"preview","target":"20.10.20.30","ticket":"INC-42","unexpected":true}""")]
    [InlineData("""{"action":"preview","target":"20.10.20.30","ticket":"INC-42","networkDirection":"sideways"}""")]
    [InlineData("""{"action":"status","operationId":"11111111-1111-1111-1111-111111111111","planDigest":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""")]
    [InlineData("""{"action":"cancel","operationId":"11111111-1111-1111-1111-111111111111","confirmation":"APPROVE"}""")]
    [InlineData("""{"action":"cancel","operationId":"11111111-1111-1111-1111-111111111111","reason":" invalid "}""")]
    [InlineData("""{"action":"query","target":"app.example.cn","operationStatus":"Unknown"}""")]
    [InlineData("""{"action":"query","target":"app.example.cn","limit":0}""")]
    [InlineData("""{"action":"query","target":"app.example.cn","limit":101}""")]
    public void InvalidPhaseOrInputIsRejected(string json) =>
        Assert.Throws<ToolInputException>(() => Parse(json));

    [Fact]
    public void QueryAcceptsExpiredStatus()
    {
        var options = Parse("""
            {"action":"query","target":"app.example.cn","operationStatus":"Expired"}
            """);

        Assert.Equal(IsolationOperationStatus.Expired, options.OperationStatus);
    }

    private static IsolateOptions Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return IsolateOptions.Parse(document.RootElement.EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.Clone()));
    }
}
