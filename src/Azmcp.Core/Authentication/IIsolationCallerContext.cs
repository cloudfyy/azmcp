namespace Azmcp.Server.Authentication;

public interface IIsolationCallerContext
{
    bool HasIsolationPermission();

    string GetRequiredCallerId();
}
