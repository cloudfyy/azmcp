using Azmcp.Server.Authentication;
using Azure.Core;
using Npgsql;

namespace Azmcp.Server.Services;

public sealed class PostgresConnectionFactory(
    IAzureTokenCredentialProvider credentialProvider,
    AzureCloudSettings cloud,
    IsolationSettings settings)
{
    public async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var credential = await credentialProvider.GetCredentialAsync(cancellationToken);
        var token = await credential.GetTokenAsync(
            new TokenRequestContext([cloud.PostgresTokenScope]),
            cancellationToken);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = settings.PostgresHost,
            Database = settings.PostgresDatabase,
            Username = settings.PostgresUsername,
            Password = token.Token,
            SslMode = SslMode.VerifyFull,
            Timeout = 30,
            CommandTimeout = 30,
            Pooling = false,
            ApplicationName = "azmcp-control"
        };
        var connection = new NpgsqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
