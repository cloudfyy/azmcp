namespace Azmcp.Server.Services.Logging;

public sealed record PostgresLogEntry(
    Guid LogId,
    DateTimeOffset LoggedAt,
    string Level,
    string SourceKind,
    string SourceContext,
    string MessageTemplate,
    string Message,
    string? ExceptionType,
    Guid? OperationId,
    Guid? InvocationId,
    string PropertiesJson,
    string EnvironmentName);
