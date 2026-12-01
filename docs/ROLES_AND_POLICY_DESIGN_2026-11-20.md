# Roles and per-principal policy: design note (2026-11-20)

## Implementation update (2026-12-01)

The original design below is historical. Operator/Viewer per-device and browser-session roles, owner-only management and role.set auditing already existed before this pass. Current source extends that mechanism, without replacing authentication or weakening the existing route allowlists.

- **Standard:** legacy Operator default for unassigned authenticated devices/browser sessions; explicit Viewer and Blocked are supported. A malformed, oversized, unreadable or structurally invalid existing policy fails closed for device/browser principals in both editions.
- **Corporate:** unassigned device/browser principals default to Blocked. Operator must be granted explicitly and retains only the permissions already allowed by the transport and endpoint gates. Viewer is restricted to basic health/session/runtime status, not conversation, memory or RAG data. A blocked browser can sign out through the existing authenticated CSRF-protected route.
- The owner-only `GET /api/v2/roles/policy` exposes the effective default and policy health; Settings shows the three roles and refreshes from Core if a write fails. The file is atomically replaced, flushed, size-bounded and restricted to the current OS user. Invalid originals are preserved; restore a reviewed valid file and restart Core before editing roles.
- A role downgrade cancels the affected principal's admitted HTTP requests using the existing revocation registry. It does not roll back completed side effects or guarantee termination of a detached job. Role changes are recorded best-effort in the existing local audit log.
- No separate user accounts or per-user data isolation, SSO, IT directory integration, policy distribution, or API-key role assignment is introduced. Browser-session grants are accepted through the existing owner API; the desktop selector manages paired devices only. Existing Corporate network restrictions remain independent of RBAC.

Source and regression tests integrated; native build, xUnit, live authorization pipeline and UI acceptance remain pending.

---

Status: **design only, nothing built.** Corporate roles, per-user policy and an audit trail are listed MISSING in the execution plan. The
audit trail now exists (hash-chained local log); this note covers the rest. Written from the code as it is, not from competitor docs.

## What exists today

Every request is classified in `Program.cs` into one **principal**, stored in `HttpContext.Items["PaRuXOwner"]`:

| Principal | Value | Reached by |
|---|---|---|
| Desktop owner | `desktop` | loopback with the app's own token |
| Browser session | `web:<sessionId>` | passphrase portal over the LAN |
| Paired device | `device:<deviceId>` | mobile pairing |
| API key | `apikey:<keyId>` | OpenAI-compatible clients |

Authorisation is two lists, both reviewed by tests: `RequireDesktopOwner()` on 435 call sites, and
`web-session-route-decisions.txt` (every route has ALLOW or DENY for a browser session); paired devices have
`PairedDeviceEndpointPolicy`. So the model is already "owner can do everything, everyone else gets a fixed allow-list". What is missing is
a way for the owner to **choose** what each non-desktop principal may do.

## Goal

The owner gives each browser session, paired device and API key a **role**, and PaRuX enforces it in one place. No new accounts, no cloud,
no passwords stored beyond what pairing already has. "Multi-user" here means several principals with different rights on one PC or one
LAN, not separate user profiles with separate data.

## Roles

| Role | May | May not |
|---|---|---|
| `owner` | everything (the desktop principal only; cannot be given to others) | n/a |
| `operator` | chat, documents, Create, Model Hub reads, start and cancel jobs | change settings, install anything, plugins, webhooks, API keys, pairing, Internet policy, file system paths |
| `viewer` | read chats it created, read job status, read library | anything that changes state or costs compute |
| `api-chat` | the OpenAI-compatible chat, completions, embeddings, models routes only | everything else |

Defaults preserve today's behaviour: an existing paired device becomes `operator`, an existing API key becomes `api-chat`, a browser
session becomes `operator`. Nothing gets more rights than it has now.

## Enforcement

One endpoint filter, `RoleGate`, runs after principal classification and before the handler. For each route it needs one of three
labels: `owner-only`, `operator`, `read`, or `api`. Labels come from a single table extending `web-session-route-decisions.txt`
(a new column), and a unit test fails when a registered route has no label, the same way the existing test does. The existing
`RequireDesktopOwner()` calls become the `owner-only` label, so nothing is weakened by the migration.

## Data

`principal-roles.json` in the state directory: `{ principalId, role, grantedUtc }`, atomic write, size bounded, damaged file means
"defaults" (never "more rights"). Granting or changing a role writes an audit entry (`role.grant`, `role.revoke`).

## Tests that must exist before this ships

1. Every route has a label; unlabeled route fails the build.
2. Matrix test: for each role and each label, the expected 200 or 403, on the real pipeline.
3. Downgrade test: changing a device from `operator` to `viewer` takes effect on its next request and cancels its in-flight jobs.
4. Migration test: an installation with existing devices and keys keeps exactly its present rights.
5. Audit test: every grant, change and revoke is in the hash-chained log.

## Risks

* 435 `RequireDesktopOwner()` call sites and the route-decision file must be re-reviewed once; a mislabeled route is a privilege bug.
  Mitigation: the matrix test plus a review of every route that is not `owner-only`.
* Streaming and long jobs outlive a role change; the gate must also check at job start and on cancel.
* The Store edition and Corporate Lite share the code; roles must default to off in the Store edition (no LAN features there).

## Not in this design

Separate data per user, SSO, an admin console, remote policy distribution. They need a different threat model.
