# Test the HTTP MCP server with VS Code

The MCP server no longer supports stdio. Configure VS Code or another MCP client to connect to
an authenticated HTTP endpoint hosted by the Windows App Service.

End users should begin with the Chinese [MCP user guide](mcp-user-getting-started.md). To exercise
all user-visible actions and safety branches with fictional resources, use the
[chat SOP](mcp-chat-sop.md).

## Before testing

1. Publish or deploy the framework-dependent .NET 10 App Service package.
2. Confirm `GET /health` returns success.
3. Confirm the Entra protected-resource metadata endpoint returns the App Service `/mcp` URL.
4. Use a caller token with both:
   - `Mcp.Tools.Basic`
   - `Mcp.Tools.Isolate`
5. Confirm `Isolation__Enabled=true` and all PostgreSQL, protected-resource, and identity settings
   are configured.

No local executable is launched by VS Code in this mode.
The client does not need to download the server DLL or EXE.

## Authorize the Copilot client

Microsoft Entra doesn't support dynamic MCP client registration. Use an approved desktop
public client in the target tenant. Its application registration must accept the exact
callback pattern sent by the Copilot or VS Code runtime being tested. Check the scheme,
host, path, and port-matching behavior. Do not assume that a built-in VS Code client ID or
the `ChinaCloud` setting makes a generic MCP OAuth callback compatible.

VS Code 1.143.1 desktop's generic OAuth flow tries a loopback callback first. When the user
accepts **URL Handler** as the fallback, VS Code sends `https://vscode.dev/redirect` instead,
then receives the authorization code through its application URI handler and redeems it with
PKCE. This does not change the Client ID, delegated permissions, or MCP URL. An existing
approved client need not be replaced if its URL Handler callback and authenticated
`tools/list` both pass. Test a first sign-in as an approved user, not only a cached session.

For a client approved for both scopes, reconcile its preauthorization on the MCP Server app:

```powershell
az cloud set --name AzureChinaCloud
az login --tenant '<tenant-id>'

& .\scripts\Configure-McpEntraServerApp.ps1 `
  -ApplicationId '<server-application-client-id>' `
  -VisualStudioCodeClientId '<approved-mcp-client-id>' `
  -SetEnvironmentVariable
```

The script configures the **server API**; it does not register or change the desktop client's
redirect URIs. It preserves existing scopes and app roles and preauthorizes the specified client for:

- `Mcp.Tools.Basic`
- `Mcp.Tools.Isolate`

## HTTP MCP configuration

For the Copilot harness, create the workspace-root `.mcp.json` or open **Chat: Open
Customizations** > **MCP Servers** > **Add Server**:

```json
{
  "mcpServers": {
    "azmcp-resource-quarantine": {
      "type": "http",
      "url": "https://<control-app-host>/mcp",
      "oauthClientId": "<approved-mcp-client-id>",
      "tools": ["*"]
    }
  }
}
```

For a personal configuration, use the same `mcpServers` shape in
`$COPILOT_HOME/mcp-config.json` or `~/.copilot/mcp-config.json`. The deprecated editor-managed
`.vscode/mcp.json` format uses `servers` instead of `mcpServers`; prefer the native Copilot
configuration above.

When connecting from Azure China, set the VS Code user setting and reload the window:

```json
{
  "microsoft-sovereign-cloud.environment": "ChinaCloud"
}
```

Start the server and choose **Authenticate** when prompted. VS Code opens the Azure China Entra
login flow and caches the token. Do not place bearer tokens or client secrets in `mcp.json`.

In Azure China, the server advertises the Entra `oauth21/2026-08` authorization-server profile
on `login.partner.microsoftonline.cn`. That profile advertises `S256` PKCE. The server still
validates tokens against the separate `/v2.0` issuer, not the OAuth profile identifier. The
legacy `login.chinacloudapi.cn` token issuer is also accepted. The public-cloud authorization
server and token issuer remain `login.microsoftonline.com`.

## Verify discovery

Start the HTTP server entry in VS Code and list tools. Both `isolate_web_or_function_app` and
`isolate_virtual_machine` should be available.
If the caller lacks `Mcp.Tools.Isolate`, or the server is read-only or isolation-disabled, no
tool is returned.

In Copilot Agent mode, first verify with a read-only prompt:

```text
Use the azmcp-resource-quarantine MCP tools to list the available tools.
Do not call either isolation tool and do not change any Azure resource.
```

Then run the `preview` flow before any `confirm`:

```text
Use azmcp-resource-quarantine to preview isolation for resource ID
<approved-test-resource-id> under ticket <approved-test-ticket>.
Do not confirm, queue, or execute an Azure write.
```

For a VM, state the direction explicitly when the test is not the default inbound case:

```text
Use azmcp-resource-quarantine to preview outbound-only isolation for VM resource ID
<approved-test-vm-resource-id> under ticket <approved-test-ticket>.
Confirm that the plan contains no inbound deny rule. Do not confirm yet.
```

The VM tool's `networkDirection` defaults to `inbound`; `outbound` is egress-only, and `both`
must be used only after an explicit request for all traffic or full isolation.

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

## Confirm through Elicitation or explicit fallback

Copilot clients support form Elicitation. Call `confirm` with only the operation ID and plan digest;
the Copilot UI can render the bound approval form. Accepting it queues the PostgreSQL worker task.
Declining or canceling does not queue.

If the client does not support MRTR/Elicitation, the call returns `ApprovalRequired`. Supply the
exact operation ID, digest, and `APPROVE ...` text returned by preview only after separate approval.

`confirm` is idempotent. Reusing the same operation returns the original `Queued`, `Running`, or
terminal status.

## Query and cancel operations

Query the caller's operations by IP address, hostname, or exact resource ID:

```text
Use azmcp-resource-quarantine to query operations for:
<IP-hostname-or-resource-ID>

Return no more than 20 newest operations and show them as a table with operation ID, target,
resource ID, ticket, status, cancellable, created time, and completed time.
Do not modify any resource or operation.
```

To cancel a task that is still `PendingApproval` or `Queued`:

```text
Use azmcp-resource-quarantine to cancel operation <operation-id>.
Use reason: <audit-reason>.
Do not repeat the cancellation if the result is already Cancelled.
```

Do not attempt cancellation after the preview expires or `Running` begins. Terminal operations,
including `Expired` and `Isolated`, cannot be cancelled. The Worker persists `Expired` on its next
poll; `status` and `query` display the effective expired state immediately.

## Observe the worker

Call the same resource-specific tool with `action=status` and the operation ID. Polling is read-only and
does not rerun the Azure write. Do not automatically retry an operation in `ManualRequired`.

## Troubleshooting

- **`AADSTS50011`:** Entra rejected the client's `redirect_uri` before issuing a token.
  Compare the callback and Client ID in the error with the **client** application registration.
  Do not add the callback to the MCP server API registration or hardcode a port from one launch.
  On desktop, if the rejected callback was loopback, try VS Code's **URL Handler** when
  offered. If that callback is unavailable or also fails, use a supported callback/runtime
  combination or an approved tenant-owned desktop registration.
- **401:** invalid audience, issuer, tenant, lifetime, or signature.
- **Sign-in before a token is issued:** inspect the `authorization_servers` value in
  `/.well-known/oauth-protected-resource/mcp`, then append `/.well-known/openid-configuration`
  to that value. The Azure China profile must advertise `S256`. If sign-in still fails, copy the
  full VS Code MCP error (the toast may truncate it) before retrying.
- **MCP 403:** missing MCP base permission or dedicated isolation permission.
- **MCP tool 403 from Azure:** the dedicated isolation identity lacks the organization-governed
  resource-specific role for the target type. Check the role assignment deployment in
  [organization-rbac.md](organization-rbac.md), not the caller's personal Azure RBAC.
- **Tool absent:** check `--read-only`, `Isolation__Enabled`, protected-resource IDs, and caller
  authorization.
- **Database error:** check the control identity's PostgreSQL grants and
  `isolation.service_logs` audit insert permission.
- **Drift or unknown outcome:** create a new preview or reconcile the original operation; do not
  rerun the old confirmation.
