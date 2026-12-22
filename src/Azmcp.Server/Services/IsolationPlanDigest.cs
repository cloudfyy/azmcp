using System.Security.Cryptography;
using System.Text;
using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

internal static class IsolationPlanDigest
{
    public static string Compute(
        Guid operationId,
        Guid? inventoryGenerationId,
        string actorId,
        string target,
        string? hostname,
        int? port,
        string? requestPath,
        string ticket,
        string resourceId,
        string field,
        string baselineHash,
        string? baselineETag,
        string proposedValue,
        DateTimeOffset expiresAt) =>
        Hash(
            operationId,
            inventoryGenerationId,
            actorId,
            target,
            hostname,
            port,
            requestPath,
            ticket,
            resourceId,
            field,
            baselineHash,
            baselineETag,
            proposedValue,
            expiresAt);

    public static string Compute(IsolationOperation operation) =>
        Compute(
            operation.OperationId,
            operation.InventoryGenerationId,
            operation.ActorId,
            operation.Target,
            operation.Hostname,
            operation.Port,
            operation.RequestPath,
            operation.Ticket,
            operation.ResourceId,
            "properties.publicNetworkAccess",
            operation.BaselineHash,
            operation.BaselineETag,
            "Disabled",
            operation.ExpiresAt);

    private static string Hash(params object?[] values)
    {
        using var stream = new MemoryStream();
        foreach (var value in values)
        {
            var bytes = Encoding.UTF8.GetBytes(value switch
            {
                null => string.Empty,
                DateTimeOffset offset => offset.ToUnixTimeMilliseconds().ToString(),
                IFormattable formattable => formattable.ToString(
                    null,
                    System.Globalization.CultureInfo.InvariantCulture),
                _ => value.ToString() ?? string.Empty
            });
            stream.Write(BitConverter.GetBytes(bytes.Length));
            stream.Write(bytes);
        }

        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }
}
