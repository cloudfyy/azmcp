# Test the local MCP server with GitHub Copilot

This guide uses VS Code and the local Windows x64 stdio server. Tool discovery does not create
Azure resources. The optional live call creates a real resource group and requires explicit
approval and Azure permissions.

## 1. Prepare the server

1. Enable GitHub Copilot in VS Code and open this repository as a workspace.
2. Publish the self-contained executable from the repository root, or install the Windows
   artifact as described in the [README](../README.md#download-a-build):

   ```powershell
   dotnet publish .\src\Azmcp.Server\Azmcp.Server.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\.work\publish
   ```

3. Confirm that `.\.work\publish\azmcp-quar.exe` exists and that `appsettings.json` is beside
   it. The included [workspace MCP configuration](../.vscode/mcp.json) tells VS Code to run
   that executable. Do not start a separate copy in a terminal for the VS Code test.

## 2. Configure Azure authentication

Authentication is not needed merely to discover the tool. For the optional live call, sign
in to the intended tenant and verify the subscription:

```powershell
az login --tenant <tenant-id>
az account show --query "{subscription:id, tenant:tenantId, name:name}" --output table
```

The server tries environment credentials, managed identity, then Azure CLI. A configured
environment credential or available managed identity may therefore be used instead of the
CLI identity. Ensure the identity actually used has resource-group read/write permissions on
the target subscription; exact subscription-name lookup also needs permission to list
subscriptions. Use a disposable test subscription and a supported region.

For Azure China, first review the effect on your CLI profile: `az cloud set` changes its active
cloud, which may affect other users of that profile. Then run:

```powershell
az cloud set --name AzureChinaCloud
az login --tenant <china-tenant-id>
az account show --query "{subscription:id, tenant:tenantId, name:name}" --output table
```

Add `"env": { "AzureAuth__Cloud": "AzureChina" }` to the `azmcp-resource-quarantine` server entry in
`.vscode\mcp.json`, alongside `command` and `args`, so VS Code passes the setting to the
server. Use a China subscription and region, such as `chinaeast2`. Restart the server after
changing configuration. Avoid committing local identity settings or secrets.

## 3. Start the server and inspect its tools

1. Open [`.vscode/mcp.json`](../.vscode/mcp.json) and select **Start** above `azmcp-resource-quarantine`, if
   shown. Alternatively, use **Chat: Open Customizations** > **MCP Servers** and start the
   workspace server there. Review any workspace or server trust prompt before accepting it.
2. Open Copilot Chat, select the Copilot session target and Agent mode, and open the tools
   picker. Make sure `azmcp-resource-quarantine` and `resourcegroup_create` are available and enabled.
   The exact labels and startup behavior can vary with VS Code and Copilot versions.
3. Inspect the tool description and its three required inputs: `subscription`, `resourceGroup`,
   and `location`. You can also ask Copilot:

   > Describe the `azmcp-resource-quarantine` `resourcegroup_create` tool and its required arguments.
   > Do not call any tools or create resources.

   Inspect the tools picker or server metadata rather than relying solely on the generated
   answer. This step checks discovery, not execution or Azure connectivity.

`--read-only` hides this tool and rejects direct calls. Do not enable it for this discovery
test; use it when the goal is to prevent this server from exposing the write tool.

## 4. Optional: perform a real tool call

Proceed only after reviewing and approving the Azure write. Choose a disposable subscription,
a resource-group name that is not already in use, and a region available to that subscription.
For example, replace the placeholders in this prompt:

> Using the `azmcp-resource-quarantine` `resourcegroup_create` tool, create resource group `<test-rg-name>`
> in subscription `<test-subscription-id>` and region `<test-region>`. Before calling it,
> show me the exact arguments and wait for my approval. Do not use another tool.

Review the proposed tool name and all arguments. If VS Code presents a tool approval prompt,
review and approve only the intended call. Approval behavior depends on the client and its
settings; the server does not itself enforce an interactive confirmation. Azure RBAC still
applies. Do not proceed if the client invokes an unexpected tool or arguments.

Expand the tool call in the chat and confirm it is from `azmcp-resource-quarantine`. A successful result
contains `id`, `name`, `location`, and `created`. `created: true` means a creation request
followed an initial not-found response; `created: false` means the group was already found in
the same region. The read-before-create check is not atomic. A plausible chat answer without
an actual tool call does not prove execution.

The server does not delete the group. After testing, independently verify which resource was
created, review whether it is safe to remove, and delete it manually if appropriate. Never
delete a reused or shared group as automatic cleanup.

## Troubleshooting

- **Server does not start:** verify the EXE path and workspace folder in `mcp.json`, then
  inspect the server output through VS Code's MCP server management view.
- **Tool missing:** check the tools picker, server status, and that `--read-only` is absent.
- **Azure authentication or authorization fails:** check the selected cloud, active CLI cloud,
  tenant, and the actual credential selected from the chain; check its subscription RBAC.
- **China cloud requests fail:** verify the server process has
  `AzureAuth__Cloud=AzureChina`, the CLI is signed in to `AzureChinaCloud`, and the target
  subscription and region are in Azure China.
- **No invocation appears:** explicitly name the server and tool, check that the tool is
  enabled, and inspect the expanded call rather than only the final response.

See the [server configuration guide](configuration.md) for logging and authentication,
and the [VS Code MCP documentation](https://code.visualstudio.com/docs/agent-customization/mcp-servers)
for current client controls.
