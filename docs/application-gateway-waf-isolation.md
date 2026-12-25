# Application Gateway hostname isolation with WAF

`isolate_application_gateway_hostname` uses the existing authenticated `/mcp` endpoint, PostgreSQL
operation store, approval flow, and worker. It blocks new HTTP(S) requests for one exact `Host`
through the selected Application Gateway. It neither stops nor writes to the gateway. It does not
block a source IP, isolate one path or port, terminate existing connections, or cover alternate
hostnames, other ingress paths, or direct backend access.

**Production enablement is blocked until the real-cloud stale-ETag test below passes.** The worker
sends `If-Match` on the full WAF policy PUT, but this precondition is not explicitly documented for
the WAF provider's create-or-update operation. Sending the header or passing offline tests does
not prove Azure enforces it. The Azure China lab result below qualifies the tested API and topology
only; it does not enable production or certify the production hosting identity and queue.

## Supported topology and refusal conditions

- The gateway must be running, provisioned (`Succeeded`), and `WAF_v2`. Its exact global
  `Microsoft.Network/ApplicationGatewayWebApplicationFirewallPolicies` policy ID must be on the
  allowlist. The policy must be provisioned, enabled, and in `Prevention` mode; `Detection` is not
  sufficient.
- The policy must explicitly reference only this gateway, at global scope. Shared policies and any
  listener, path, or Application Gateway for Containers attachment of this policy are refused.
  Forward references on the gateway are checked as well as policy backlinks. A different policy
  overriding any target listener is also refused.
- Every gateway HTTP listener must have explicit, valid exact DNS hostnames and use HTTP(S). Any
  catch-all, wildcard, or conflicting hostname declaration is refused, even on a non-target
  listener. Layer-4 and unsupported advanced routing are refused. Every listener matching the
  target must have one stable `Basic` route to a local backend pool and HTTP(S) settings, with no
  redirect, path map, rewrite, or load-distribution policy on the target route. An exact listener
  may list other exact hostnames; the rule still matches only the selected host.
- Both resources must return exact, unambiguous ETags. Preserve the quoted value, including `W/`
  when present; never strip the qualifier or use `If-Match: *`. Unsupported policy shapes, rule name
  collisions, and lack of a free priority before every rule whose action is neither `Log` nor
  `Block` are refused. Protected gateway or policy IDs are not eligible. Do not weaken an existing
  route or security policy to make preview pass.

The rule name is `AzmcpHost` plus the first 20 lowercase hexadecimal characters of the SHA-256 of
the lowercase ASCII hostname. The rule is an enabled `MatchRule` with action `Block`; it uses a
`Lowercase` transform and an anchored regex on `RequestHeaders` with selector `Host` (for example,
`^target\.example\.test\.?(?::[0-9]{1,5})?\z`). The optional trailing dot and numeric port suffix
are accepted in the request header, not in the MCP hostname input. The worker picks the first free
eligible priority in `1`–`100`, does not reorder existing rules, and preserves the policy's
writable settings. An earlier `Block` can still deny the request independently of this rule.

## Database and rollout

Follow the [PostgreSQL initialization guide](postgres-control-principal.md) and the
[WAF rollout SOP](waf-008-rollout-sop.zh-CN.md). As the database administrator, choose one route:
run [`upgrade-to-current.sql`](../infra/postgres/upgrade-to-current.sql) for a fresh or supported
existing database, or apply the numbered [008](../infra/postgres/008-application-gateway-waf.sql)
only after verifying [007](../infra/postgres/007-vm-isolation-baseline.sql). Do not run both routes
or replay 007 on an 008 database. `008` expands `isolation.operations`'s `target_resource_type` **CHECK**
constraint from `AppService` and `VirtualMachine` to also accept `ApplicationGateway`. It is not a
PostgreSQL enum type change. It also adds `waf_write_reconciled_at` (nullable). Existing rows,
privileges, and `baseline_state` JSON are preserved. **Apply `008` before deploying this worker,
even if the WAF allowlist is empty**, because the queue query reads the new column.

Run the entire chosen file on one application-database connection (for psql, `-X -v ON_ERROR_STOP=1 -f`),
without an outer transaction. For catch-up, require `verified_version=008`,
`waf_check_validated=true`, `control_can_update_waf_reconciliation=false`, and `UPGRADED` or
`UP_TO_DATE`. Independently verify that the validated type CHECK includes all three values and the
control role cannot update the reconciliation column. Installation commits before validation;
if validation fails, inspect the actual state before retrying. Catch-up recognizes `008_unvalidated`.
Do not put credentials in command history or evidence.

Keep the WAF allowlist empty during rollout. Before enabling it, verify that every process that
can claim from the same database queue runs a WAF-capable build with consistent settings,
including deployment slots, canaries, and old replicas. Worker claims are not routed by feature
version. Do not mix WAF-capable and older workers on a queue with WAF work.

Before **rolling back the application version**, remove the WAF allowlist from all MCP and worker
instances, verify it is off everywhere, and keep the WAF-capable fleet in place while draining.
Disabling new work does not cancel a write already in flight or remove any existing Host block.
Cancel unexpired pending/queued operations where appropriate, let running/verifying operations
settle, and reconcile ambiguous or expired-lease work with ARM. Use an authorized database audit
across all callers, not an individual caller's MCP query, to check there is no remaining
`PendingApproval`, `Queued`, `Running`, or `Verifying` WAF work before restoring older binaries.
Let uncancelled pending previews expire and verify that the worker has persisted their terminal
status. Keep `008` and historical rows; check that the rollback build can handle retained history
before switching it in. Removing a deployed block is a separate change (see below).

## Configuration and least privilege

Use the [MCP isolation configuration and Entra setup](isolation-mcp.md). Isolation requires
`AzureAuth__Strategy=HostingEnvironmentIdentity`, MCP Basic and Isolate permissions, and a
non-read-only server. Run a WAF-capable worker against the same database. Add exact, approved
policy resource IDs via `Isolation__GatewayWafPolicyIds__0`, `Isolation__GatewayWafPolicyIds__1`,
and so on. For example, on the isolated lab deployment only:

```text
Isolation__Enabled=true
Isolation__WorkerEnabled=true
Isolation__GatewayWafPolicyIds__0=/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Network/ApplicationGatewayWebApplicationFirewallPolicies/<lab-policy>
Isolation__GatewayWafArmApiVersion=2024-05-01
```

With no configured policy IDs, the WAF tool is omitted from discovery and `preview` and `confirm`
are disabled. Remove all indexed settings and clear any allowlist supplied by another configuration
source. Authorized callers can still explicitly call `status`, `query`, and `cancel` for their
own WAF operations while the base isolation service stays enabled.

Use the ARM endpoint and token audience for the selected cloud (for Azure China, the ARM endpoint
is `management.chinacloudapi.cn`). `2024-05-01` is the repository default, not a guarantee of
regional support. Verify the same pinned version for both resource types and the real policy PUT
in the destination cloud and region. Do not assume Azure China has the latest public-cloud API.
The WAF API setting is independent of `Isolation__NetworkArmApiVersion` for VM networking.
Repeat the live gate before changing the qualified cloud, region, API version, or effective write path.

Assign only the incremental permissions below to the dedicated hosting managed identity (use its
principal object ID for role assignment). Reuse an existing applicable Reader grant if it already
covers the gateway; otherwise scope the read grant to the exact gateway resource ID.

| Assignment scope | Role / allowed actions |
| --- | --- |
| Exact Application Gateway ID | Existing built-in `Reader`, or a narrower custom role with `Microsoft.Network/applicationGateways/read` |
| Exact approved WAF policy ID | Custom role with `Microsoft.Network/ApplicationGatewayWebApplicationFirewallPolicies/read` and `Microsoft.Network/ApplicationGatewayWebApplicationFirewallPolicies/write` only |

Define the custom role with a supported assignable scope (for example, the policy's resource
group); **assign** it at the policy resource ID, not at the definition's assignable scope. Leave
`NotActions`, `DataActions`, and `NotDataActions` empty. Repeat the resource-scoped assignments
only for explicitly approved pairs. Audit inherited permissions and group membership separately.
No gateway write, policy delete, role-assignment write, or broad Network Contributor grant is
needed for this feature. Azure RBAC cannot limit policy `write` to one named rule; the allowlist
and topology validation are application controls, not RBAC restrictions. Use a separately
authorized operator for manual rollback.

## MCP operation

Use `tools/list`, then `tools/call` on `/mcp` using the deployment's supported MCP framing (see
[MCP testing](copilot-testing.md)). The following is the `tools/call` `params` payload, excluding
transport metadata:

```json
{
  "name": "isolate_application_gateway_hostname",
  "arguments": {
    "action": "preview",
    "target": "/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Network/applicationGateways/<lab-gateway>",
    "hostname": "target.example.test",
    "ticket": "LAB-WAF-0042"
  }
}
```

An exact gateway ID uses direct ARM reads without an inventory prerequisite. An IP or hostname
lookup needs a fresh, complete inventory generation. An IP only locates the gateway and must be
paired with explicit `hostname`; a DNS `target` is itself the hostname, and an explicit `hostname`
must agree. Use lowercase ASCII DNS labels without a port or trailing dot. If multiple gateway
candidates are returned (`needs-selection`), inspect the evidence and issue a new preview with
`selectedResourceId`; do not choose automatically. Do not supply `port`, `path`, or
`networkDirection`.

Preview performs no Azure write. `already-isolated` means that the exact rule is already present
in ARM; there is no plan to approve in that case. For `ready-for-confirmation`, review the exact
gateway, hostname, policy, proposed rule, ticket, expiry, and rollback instructions. After explicit
approval, call the same tool with `action=confirm`, the returned `operationId` and `planDigest`, and
either the supported elicitation flow or `confirmation` equal to the returned
`APPROVE <operationId> <planDigest>` text. Confirmation queues the work; the response can already
reflect worker progress. If the confirmation response is uncertain, check the original operation
with `action=status`; do not repeat `confirm`.

The worker re-reads the gateway and policy before applying the approved plan. Only the policy PUT
has the atomic precondition; these checks are not a transaction across both resources. Freeze
independent gateway and policy changes during the approved operation window. Only a first claim
can issue the PUT; a reclaimed operation may verify an existing exact block, but cannot replay
the write. The worker performs bounded ARM readback (up to 21 reads of the gateway/policy pair,
three seconds between unsuccessful checks, bounded by the lease), including after an ambiguous write. `Isolated`
means ARM verified the exact enabled rule at the approved policy and priority under the supported
topology and the digest of remaining writable settings still matches the preview. The service
sends **no automatic traffic probes** and makes no claim that traffic has
converged. For `ManualRequired`, `Failed`, or an unresolved timeout, inspect ARM and the operation
record before any new action; do not resend the original write.

`ManualRequired` after entering `Verifying` blocks new queue claims for the same gateway. After
an authorized operator confirms that the provider operation is terminal, reconciles the policy
and data-plane result, and records the incident evidence, a database administrator can set
`waf_write_reconciled_at = now()` on **that operation ID only**, with guards for the exact gateway
ID, `target_resource_type = 'ApplicationGateway'`, `status = 'ManualRequired'`,
`verifying_at IS NOT NULL`, and `waf_write_reconciled_at IS NULL`. Verify one updated row; this
does not change the historical terminal status or retry the PUT. Review or cancel queued work
before releasing the hold. The service principal does not receive this column's UPDATE grant.

`status` uses the original `operationId`; `query` uses an exact `target` (optionally
`operationStatus` and `limit`). `cancel` uses the original `operationId` and only stops unexpired
`PendingApproval` or `Queued` work, not an in-flight update or a deployed block.

## Manual rule rollback (separate approval)

1. Use the operation's `manualRollbackSteps` to identify the exact policy and named rule. Under a
   separate approved change, GET the current gateway and policy from the pinned ARM endpoint and
  capture a **fresh** exact policy ETag, including `W/` when supplied. Verify attachment and rule ownership, name, priority,
   action, state, and exact Host match. If the rule is missing, verify state without writing; if it
   has changed or ownership is uncertain, stop and reconcile.
2. Build a full writable policy body from that GET, removing **only** the exact named rule from
   `properties.customRules`. Preserve location, tags, settings, managed rule sets, exclusions,
   and all other custom rules; omit response-only fields. Review the diff before sending a single
   full PUT to the policy with `If-Match: <fresh-policy-etag>` on the proven API version. Never
   restore a pre-isolation snapshot or fall back to an unconditional PUT. On `412` or an ambiguous
   result, read back and reconcile; any further write requires a fresh baseline and review.
3. Verify the named rule is absent, the remaining writable policy and gateway bindings are intact,
   and the target and control serve their expected responses. Record the rollback separately;
   the original operation's historical `Isolated` result does not change. The service never runs
   this rollback.

## Lab acceptance and production gate

Use a disposable, separately approved gateway and exclusive policy in the intended cloud and
region. Configure two exact HTTPS listeners on the **same** frontend (`target` and `control`), each
with a `Basic` route and a known `/health` response of `200`. Provide valid certificates for both
names, healthy backends, a stable frontend IP, and no other writer during testing except the
deliberate marker writer. Use an otherwise valid policy with an available priority. Record resource
IDs, cloud/region, API version, build, ticket, UTC timings, and sanitized request/correlation IDs.

### 1. Prove stale policy PUT rejection in real Azure

Use direct authenticated ARM requests from an approved lab operator, not MCP. A preview drift
refusal before the write cannot test provider enforcement. Use the exact same resource URL for
every GET/PUT (`<ARM endpoint><policy ID>?api-version=<pinned-version>`), `Content-Type:
application/json`, and the exact quoted ETag, including any `W/` qualifier, in `If-Match`. Capture the raw HTTP status and
headers (no tokens); do not let a CLI swallow or translate the status.

1. GET the stable policy. Save ETag `E0` and a valid full **writable** body `B0`, excluding the
   response-only envelope/provisioning/backlink and computed fields as the
   [executor](../src/Azmcp.Azure/Services/GatewayWafIsolationExecutor.cs) does. Confirm the unique
   lab marker tag (for example `azmcp-waf-etag-test`) is absent in `B0`.
2. PUT `B0` plus only the marker tag and a unique run value with `If-Match: E0`. Wait for successful
  provisioning. Independently GET the policy; require the marker and a new ETag `E1`
   different from `E0`, with the rest of the writable policy unchanged. This is the positive
   control for the endpoint and payload shape.
3. Send exactly one otherwise valid full PUT of `B0` (without the marker) with stale
   `If-Match: E0`. Require actual HTTP **412 Precondition Failed**. Independently GET again and
   require the marker/value, `E1`, and the post-marker writable policy to remain intact. After
   a short observation window, recheck that no delayed overwrite occurred. Do not substitute
   `409`, an auth/validation error, timeout, or a mock result. A `2xx`, marker loss, or ambiguous
   evidence fails the gate; leave the production allowlist empty and reconcile the lab policy.
4. Under the lab cleanup approval, remove only the marker from a fresh policy GET using its fresh
   ETag. Wait for `Succeeded`, then verify the marker is gone and the original writable content
   and attachments are intact. Do not use `B0` as the cleanup body.

### 2. Prove target and control behavior end to end

From an approved test client, pin DNS to the frontend IP while preserving Host and TLS SNI. Run a
pair of probes for every sample; use real lab names (the `.test` names are placeholders):

```powershell
$FrontendIp = '<lab-frontend-ip>'
$TargetName = 'target.example.test'
$ControlName = 'control.example.test'
foreach ($Name in @($TargetName, $ControlName)) {
  curl.exe --silent --show-error --noproxy '*' --connect-timeout 5 --max-time 10 `
    --resolve "${Name}:443:${FrontendIp}" --output NUL `
    --write-out "%{http_code} %{remote_ip} %{time_total}s\n" "https://${Name}/health"
  if ($LASTEXITCODE -ne 0) { throw "Probe transport failed for $Name" }
}
```

Do not skip certificate verification, follow redirects, or treat DNS/TLS/transport failure as a
block. Run this independently of the MCP server:

| Checkpoint | Target | Control | Additional evidence |
| --- | --- | --- | --- |
| Before preview and again before confirm | `200` | `200` | Stable baseline, known backend response, no named isolation rule and no preview-induced ARM write |
| After approved confirm and propagation | `403` | `200` | `status=Isolated`, independent ARM readback of the exact rule; correlate the target denial with that rule in WAF logs when available |
| After separately approved rule removal and propagation | `200` | `200` | Named rule absent; other rules, settings and bindings retained |

Start paired probes before confirmation and keep sampling through rollback, including the
transitions. For example, use a 5-second interval when requests complete promptly, require three
consecutive expected pairs at each stable checkpoint, and pre-agree a bounded window (for example,
10 minutes per change). Poll MCP `status` about every 2–5 seconds with backoff if throttled. Record
approve-to-start, approve-to-ARM-verification, ARM-verification-to-stable-`403`, and
rollback-PUT-to-stable-`200` separately; these are measurements, not service guarantees. Any
non-`200` control sample, unresolved target result, or unexpected policy change fails acceptance.
Finite sampling only demonstrates the sampled paths and times.

Also run negative previews on disposable configurations (catch-all/wildcard, L4, target redirect,
path map or rewrite, target policy override or shared policy, Detection, and no safe priority).
Verify refusal and no policy write. Test multiple inventory recommendations: an ambiguous lookup
must return `needs-selection` without a plan, then preview with the deliberately selected exact
gateway ID in `selectedResourceId`. Verify empty allowlist discovery and explicit write-action
refusal, and test a preview made stale by a separately approved policy change; its refusal is
useful workflow evidence but does not replace the direct stale-ETag test. Prefer a direct gateway
ID for the primary traffic test to separate inventory issues from WAF behavior.

Keep the production allowlist empty until both live tests pass, lab cleanup is verified, and the
topology, resource-level grants, evidence, and rollout/rollback plan have been reviewed. Configure
only individually approved policy IDs after that gate.

### Azure China lab result — 2026-12-24

In `chinanorth3` using ARM `2024-05-01`, a disposable WAF v2 gateway had two exact HTTPS
listeners, Basic routes, and one exclusively bound, global Prevention policy. Azure returned weak
ETags for both resources. On the attached policy, the fresh conditional marker PUT returned
`200`, the stale PUT returned `412 PreconditionFailed`, and independent reads before and after
an observation interval verified the marker and baseline remained intact. The fresh marker
rollback returned `200`. Azure also adds `skippedManagedRuleSets: []` in the custom-rule response;
the executor tolerates that exact empty array and continues to refuse populated or malformed values.

The opt-in `GatewayWafLiveMcpAppliesExactHostnameBlock` test used the real MCP HTTP pipeline,
operation processor, WAF executor and 21V ARM, with a local test caller, in-memory queue and a
short-lived lab operator ARM token. The successful operation reached `Isolated` on attempt 1.
Independent HTTPS probes pinned Host/SNI to the same frontend and verified the lab certificate:

| Checkpoint | Target | Control |
| --- | ---: | ---: |
| Baseline, three pairs | 200 | 200 |
| After exact block, three pairs | 403 | 200 |
| After exact-rule rollback, three stable pairs | 200 | 200 |

Only the named rule changed; ARM verified the rollback retained the other writable policy
settings and the exclusive gateway binding. Two earlier test operations required reconciliation
and were restored without replaying either original write. These runs exposed the provider's
empty response default and its propagation delay. The disposable resource group was deleted
and verified absent in ARM after rollback.

The offline .NET suite passed 310 tests, and the offline inventory Runbook tests passed.
Separately, a disposable local PostgreSQL 17 database accepted `007` followed by two runs
of `008`. The validated type constraint preserved both legacy target types and rejected unknown
types. The control role could read but not update the reconciliation column, and the worker's
claim SELECT kept an unreconciled gateway on hold while another gateway remained eligible.

The live run did not exercise a deployed
App Service managed identity, production PostgreSQL connection, production traffic, or a second
client network. Verify those deployment-specific prerequisites separately and apply `008` before
rolling out the worker; do not infer a service timing guarantee from the lab.
