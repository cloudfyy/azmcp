using Azmcp.Server.Models;

namespace Azmcp.Server.Authentication;

public interface IIsolationCallerContext
{
    bool HasIsolationPermission();

    string GetRequiredCallerId();
}

public sealed class HttpIsolationCallerContext(
    IHttpContextAccessor httpContextAccessor) : IIsolationCallerContext
{
    public bool HasIsolationPermission()
    {
        var user = httpContextAccessor.HttpContext?.User;
        return user?.Identity?.IsAuthenticated == true
            && EntraSettings.HasIsolationPermission(user);
    }

    public string GetRequiredCallerId()
    {
        var user = httpContextAccessor.HttpContext?.User
            ?? throw new UnauthorizedAccessException("Resource isolation requires an authenticated HTTP caller.");
        if (user.Identity?.IsAuthenticated != true)
        {
            throw new UnauthorizedAccessException("Resource isolation requires an authenticated HTTP caller.");
        }

        if (!EntraSettings.HasIsolationPermission(user))
        {
            throw new ToolInputException(
                $"Resource isolation requires the {EntraSettings.RequiredIsolationScope} scope or {EntraSettings.RequiredIsolationRole} role.",
                403);
        }

        var tenant = user.FindFirst("tid")?.Value;
        var objectId = user.FindFirst("oid")?.Value ?? user.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(objectId))
        {
            throw new UnauthorizedAccessException("The caller token must contain tenant and object identifiers.");
        }

        return $"{tenant}:{objectId}";
    }
}
