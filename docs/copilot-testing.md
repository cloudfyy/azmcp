# Test the HTTP MCP server with VS Code

The MCP server no longer supports stdio. Configure VS Code or another MCP client to connect to
an authenticated HTTP endpoint hosted by the Windows App Service.

## Before testing

1. Publish or deploy the framework-dependent .NET 10 App Service package.
2. Confirm `GET /health` returns success.
3. Confirm the Entra protected-resource metadata endpoint returns the App Service `/mcp` URL.
4. Use a caller token with both:
   - `Mcp.Tools.ReadWrite`
   - `Mcp.Tools.Isolate`
5. Confirm `Isolation__Enabled=true` and all PostgreSQL, protected-resource, and identity settings
   are configured.

No local executable is launched by VS Code in this mode.

## HTTP MCP configuration

Add an HTTP MCP server entry in the client configuration:

```json
{
  "servers": {
    "azmcp-resource-quarantine": {
      "type": "http",
      "url": "https://<control-app>.azurewebsites.cn/mcp"
    }
  }
}
```

Use the authentication flow supported by the client for the server's Entra protected resource.
Do not place bearer tokens or client secrets in `mcp.json`.

## Verify discovery

Start the HTTP server entry in VS Code and list tools. Only `isolate` should be available.
If the caller lacks `Mcp.Tools.Isolate`, or the server is read-only or isolation-disabled, no
tool is returned.

## Preview safely

Run a preview first:

```text
Preview isolation for public target <IP-or-hostname> under ticket <ticket>.
If more than one App Service candidate is returned, do not confirm and ask me to select one.
```

Confirm the response does not change Azure:

- status is `ready-for-confirmation`, `needs-selection`, or `already-isolated`;
- protected Automation Account, PostgreSQL, and control App Service candidates cannot be selected;
- the response includes an operation ID, plan digest, expiry, baseline, and manual restore steps.

## Confirm only with approval

`confirm` is a real Azure write. Supply exactly the operation ID, digest, and confirmation text
returned by preview only after the change has been approved. Do not retry automatically if the
outcome is unknown.

## Troubleshooting

- **401:** invalid audience, issuer, tenant, lifetime, or signature.
- **403:** missing MCP base permission or dedicated isolate permission.
- **Tool absent:** check `--read-only`, `Isolation__Enabled`, protected-resource IDs, and caller
  authorization.
- **Database error:** check the control identity's PostgreSQL grants and
  `isolation.service_logs` audit insert permission.
- **Drift or unknown outcome:** create a new preview or reconcile the original operation; do not
  rerun the old confirmation.
