using Azmcp.Server.Hosting;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class McpServerOptionsSetupTests
{
    [Fact]
    public void InstructionsDescribeGatewaySubnetIsolation()
    {
        Assert.Contains("whole Standard_v2 or WAF_v2 gateway", McpServerOptionsSetup.Instructions,
            StringComparison.Ordinal);
        Assert.Contains("operation-specific NSG", McpServerOptionsSetup.Instructions,
            StringComparison.Ordinal);
        Assert.Contains("dedicated gateway subnet", McpServerOptionsSetup.Instructions,
            StringComparison.Ordinal);
        Assert.Contains("approval digest", McpServerOptionsSetup.Instructions,
            StringComparison.Ordinal);
        Assert.DoesNotContain("hostname isolation", McpServerOptionsSetup.Instructions,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("WAF v2 policies", McpServerOptionsSetup.Instructions,
            StringComparison.OrdinalIgnoreCase);
    }
}
