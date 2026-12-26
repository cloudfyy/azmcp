namespace Azmcp.Server.Models;

public sealed record GatewaySubnetIsolationBaseline(
    Guid OperationId,
    string GatewayId,
    string SubnetId,
    string Location,
    string GatewayETag,
    string SubnetETag,
    string? ExistingNetworkSecurityGroupId,
    string? ExistingNetworkSecurityGroupETag,
    string IsolationNetworkSecurityGroupId,
    string[] OriginalOutboundSecurityRules,
    string SubnetContentHash,
    string IsolationNetworkSecurityGroupHash,
    bool IsIsolated)
{
    public string Field => $"{SubnetId}/properties.networkSecurityGroup.id";

    public string CurrentValue => ExistingNetworkSecurityGroupId ?? "No network security group";

    public string ProposedValue =>
        $"Attach operation-specific inbound deny-all NSG {IsolationNetworkSecurityGroupId} to the dedicated Application Gateway subnet";
}