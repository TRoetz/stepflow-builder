# StepFlow Identity & Authorization

Ports Windshift's account and authorization model into StepFlow Builder, giving it the same
user / group / role / permission mechanics, session + PAT authentication, and fail-closed
permission resolution — in two modes: a self-contained **standalone** copy, or
**Windshift-as-master** integration.

Source: `StepFunctionsApp/Identity/` · Config: appsettings `Identity` section.

## Dual operation modes

| Mode | `Identity:Mode` | Behavior |
|---|---|---|
| Standalone | `standalone` (default) | Local SQLite copy of the Windshift model (`identity.db`). StepFlow is the identity authority. |
| Windshift | `windshift` | Windshift is the identity master. Credentials are validated against Windshift (`POST /api/auth/login` → `GET /api/auth/me`); StepFlow provisions a local *shadow user* so its grants, groups and roles hang off that record. |

```mermaid
flowchart LR
  subgraph standalone [standalone mode]
    A[Client] -->|login| B[StepFlow identity.db]
  end
  subgraph windshift [windshift mode]
    C[Client] -->|login| D[StepFlow shadow user]
    D -->|validate credentials| E[Windshift master]
  end
```

In both modes the wire shape, permission resolution and enforcement are identical — only where
credentials are validated differs.

## Data model

16 tables (ported from Windshift's `users.sql` + `permissions.sql`), created idempotently by
`IdentitySchema.EnsureSchema` and seeded by `IdentitySchema.Seed`:

| Group | Tables | Purpose |
|---|---|---|
| Identity core | `users`, `user_credentials`, `user_sessions`, `user_invitations` | Accounts, password hashes, session tokens, invite tokens |
| Permissions | `permissions`, `user_global_permissions` | Scoped permission catalog; direct global grants |
| Roles | `workspace_roles`, `role_permissions`, `user_workspace_roles` | Role-mediated workspace access per node path |
| Groups | `groups`, `group_members`, `group_workspace_roles`, `group_global_permissions` | Group-fed grants and role assignments |
| Permission sets | `permission_sets`, `permission_set_permissions` | Named reusable permission bundles |
| Tokens | `api_tokens` | Personal access tokens (PATs) |

**Agent users.** `users.is_agent` + `users.agent_owner_user_id` mark machine identities; DB
triggers make those columns immutable once set, so a compromised agent credential can't be
escalated into a human account.

**StepFlow adaptation.** Workspace scoping uses `node_path TEXT` (StepFlow workspaces are a
file-based tree) instead of Windshift's integer `workspace_id` FK.

## Permission catalog & built-in roles

Seeded on every startup (`INSERT OR IGNORE`). `system.admin` is the superuser global key.

| Key | Scope | Note |
|---|---|---|
| `system.admin` | global | Superuser (`is_system`) |
| `workspace.create` | global | |
| `user.list` | global | |
| `teams.manage` | global | |
| `workspace.admin` | workspace | |
| `item.view` · `item.create` · `item.edit` · `item.delete` · `item.comment` | workspace | |
| `comment.edit_others` | workspace | |

Built-in workspace roles (mirror Windshift's seeds):

| Role | Permissions |
|---|---|
| Viewer | `item.view`, `item.comment` |
| Editor | `item.view`, `item.create`, `item.edit`, `item.comment` |
| Administrator | `workspace.admin`, `item.view`, `item.create`, `item.edit`, `item.delete`, `item.comment`, `comment.edit_others` |
| Tester | `item.view`, `item.create`, `item.comment` |

## Authentication

Two credential types, resolved by `AuthMiddleware` on every request:

- **Session cookie** — `POST /api/identity/auth/login` validates the password and issues an
  HttpOnly cookie (`stepflow_session`, default 24 h) backed by a `user_sessions` row.
- **PAT (Bearer)** — `Authorization: Bearer sfp_…`. Only a SHA-256 hash is stored; the plaintext
  is returned once at creation. Tokens carry an explicit permission list and an optional expiry
  (default 90 days).

**First-run bootstrap.** `GET /api/identity/setup/status` reports whether any user exists;
`POST /api/identity/setup/complete` creates the first admin and grants it `system.admin`. Both
are anonymous.

## Authorization & permission resolution

`AuthMiddleware` resolves a principal (session or PAT) and stashes it on
`HttpContext.Items["aism.principal"]`. `PermissionResolver.Resolve` — a port of Windshift's
`permission_cache.go` — computes effective permissions, **fail-closed** (any resolution error
yields an empty, deny-all principal):

- **Global** = direct grants ∪ active-group grants ∪ the implicit `everyone` group's grants.
  Holding `system.admin` sets `IsSystemAdmin`.
- **Workspace** = role-mediated per `node_path`: roles assigned directly to the user ∪ roles
  assigned to the user's groups, each contributing its `role_permissions` (only when the role has
  `permissions_enabled`).

Enforcement layers:

| Layer | Behavior |
|---|---|
| Identity endpoints (`/api/identity/*`) | Self-enforcing: every action except setup/login requires a principal (`NeedAuth` → 401); admin mutations additionally require `system.admin` (`EnsureAdmin` → 403). |
| `[RequirePermission("key", nodePath?)]` | Available on any controller/action. Always enforced where applied: 401 without a principal, 403 without the permission — independent of `Enforce`. |
| `Identity:Enforce` (default **false**) | When true, adds a global 401 gate on all non-anonymous routes. False preserves StepFlow's existing open endpoints, so current consumers keep working. |

Anonymous routes: `/api/health`, `/api/identity/setup`, `/api/identity/auth/login`,
`/api/identity/auth/logout`, `/api/dynamic/`, `/mcp`.

```mermaid
flowchart TD
  R[Request] --> M[AuthMiddleware]
  M -->|cookie or PAT| P[Resolve principal]
  M -->|Enforce=true, no principal, not anonymous| X[401]
  P --> C{Endpoint}
  C -->|identity action| N{principal present?}
  N -->|no| X
  N -->|yes, admin mutation| S{system.admin?}
  S -->|no| F[403]
  C -->|[RequirePermission]| H{has permission?}
  H -->|no| F
  C -->|open route / Enforce=false| OK[Proceed]
```

> **Current state.** The `[RequirePermission]` mechanism is in place but not yet applied to the
> pre-existing business endpoints — protecting them is opt-in (annotate the action and/or set
> `Enforce=true`). The identity surface itself is always enforced.

## REST API surface

Mounted at `/api/identity` (camelCase on the wire via the app's contract resolver):

| Area | Endpoints |
|---|---|
| Setup | `GET setup/status` · `POST setup/complete` |
| Auth | `POST auth/login` · `POST auth/logout` · `GET auth/me` |
| Users | `GET`/`POST users` · `GET users/{id}` · `POST users/invite` · `PATCH users/{id}/active` · `GET users/{id}/groups` · `GET`/`POST users/{id}/permissions` · `DELETE users/{id}/permissions/{key}` · `POST`/`DELETE users/{id}/workspace-roles` |
| Groups | `GET`/`POST groups` · `GET`/`PUT`/`DELETE groups/{id}` · `GET`/`POST groups/{id}/members` · `DELETE groups/{id}/members/{userId}` · `POST groups/{id}/permissions` · `DELETE groups/{id}/permissions/{key}` · `POST`/`DELETE groups/{id}/workspace-roles` |
| Tokens | `GET`/`POST api-tokens` · `DELETE api-tokens/{id}` · `GET api-tokens/validate` |
| Catalogs | `GET permissions` · `GET roles` |

## Windshift compatibility

- **Login accepts both key shapes**: `emailOrUsername` (StepFlow camelCase) and
  `email_or_username` (Windshift snake_case) bind to the same field, so existing Windshift auth
  clients port cleanly.
- API shapes mirror Windshift's account/authorization API; the app's
  `KeyPreservingCamelCaseContractResolver` puts camelCase on the wire.
- In `windshift` mode, credential validation delegates to Windshift while StepFlow keeps a local
  shadow user for its own grants, groups and roles.

## Security

- Passwords are hashed one-way via `IdentityCrypto`; plaintext is never stored or logged.
- PATs: SHA-256 hash at rest, plaintext returned once, `sfp_` prefix, per-token permission
  scoping and optional expiry.
- Session cookies are HttpOnly; sessions are revocable (`user_sessions`) and expire.
- Agent-user columns are DB-trigger-protected against escalation.
- Permission resolution is fail-closed — a broken lookup can never widen access.

## Configuration (appsettings `Identity`)

| Key | Default | Meaning |
|---|---|---|
| `Mode` | `standalone` | `standalone` or `windshift` |
| `DatabasePath` | `identity.db` | Local model DB (standalone mode) |
| `Enforce` | `false` | Global 401 gate on protected routes |
| `SessionCookieName` | `stepflow_session` | Session cookie name |
| `SessionLifetimeHours` | `24` | Session TTL |
| `TokenPrefix` | `sfp_` | PAT prefix |
| `DefaultTokenExpiryDays` | `90` | PAT default expiry |
| `Windshift:BaseUrl` | `http://localhost:8085` | Identity master (windshift mode) |
| `Windshift:TimeoutSeconds` | `30` | Introspection timeout |

## Adaptations from Windshift

- Workspace scoping: `node_path TEXT` instead of integer `workspace_id`.
- Permission catalog: curated, StepFlow-relevant subset (Windshift module keys such as
  `p3m`/`srm`/`sms` are not ported because those modules don't exist here).
- SCIM/LDAP/OAuth/erasure columns omitted — those sync/privacy surfaces aren't part of this port.
- The mechanism — scoped keys, role indirection, group-fed grants, fail-closed resolution, the
  agent-user class — is copied verbatim.