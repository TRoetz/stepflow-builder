using Newtonsoft.Json;

namespace StepFunctionsApp.Identity;

// ═══════════════════════════════════════════════════════════════════════════════
// IDENTITY MODELS — entities mirroring the ported Windshift schema (snake_case columns,
// PascalCase properties; the app's KeyPreservingCamelCaseContractResolver puts camelCase on the
// wire). Workspace scoping is adapted from Windshift's integer workspace_id FK to StepFlow's
// file-based node_path, since StepFlow workspaces are a directory tree rather than DB rows.
// ═══════════════════════════════════════════════════════════════════════════════

/// <summary>A human or agent account. Agent accounts (is_agent) are API-only and inherit their owner's permissions.</summary>
public class User
{
    public int Id { get; set; }
    public string Email { get; set; } = "";
    public string Username { get; set; } = "";
    public string FirstName { get; set; } = "";
    public string LastName { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public string? AvatarUrl { get; set; }
    public string? PasswordHash { get; set; }
    public bool RequiresPasswordReset { get; set; }
    public string? Timezone { get; set; }
    public string Language { get; set; } = "en";
    public bool IsAgent { get; set; }
    public int? AgentOwnerUserId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>An active login session (cookie-backed).</summary>
public class UserSession
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string SessionToken { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; }
}

/// <summary>A personal access token. Only the SHA-256 hash and a display prefix are stored.</summary>
public class ApiToken
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Name { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public string TokenPrefix { get; set; } = "";
    /// <summary>JSON array of permission keys — the token's own scope (narrower than the user's effective permissions).</summary>
    public string PermissionsJson { get; set; } = "[]";
    public bool IsTemporary { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>A permission catalog entry. Scope distinguishes global vs workspace keys — the same key can mean different things per scope.</summary>
public class Permission
{
    public int Id { get; set; }
    public string PermissionKey { get; set; } = "";
    public string PermissionName { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>"global" or "workspace".</summary>
    public string Scope { get; set; } = "global";
    public bool IsSystem { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>A workspace role. Custom roles may be label-only (permissions_enabled = false).</summary>
public class WorkspaceRole
{
    public int Id { get; set; }
    public string? BuiltinKey { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool IsSystem { get; set; }
    public int DisplayOrder { get; set; }
    public bool PermissionsEnabled { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>A named group. Groups feed the same role table and grant global permissions directly.</summary>
public class Group
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool IsSystemGroup { get; set; }
    public bool IsActive { get; set; } = true;
    public int? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Reusable permission bundle.</summary>
public class PermissionSet
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool IsSystem { get; set; }
    public int? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>The authenticated principal resolved by the auth middleware (standalone: local tables; integration: Windshift).</summary>
public class AuthenticatedPrincipal
{
    public int UserId { get; set; }
    /// <summary>Alias for <see cref="UserId"/> — lets code that threads a principal read .Id like a User row.</summary>
    public int Id => UserId;
    public string Username { get; set; } = "";
    public string Email { get; set; } = "";
    public bool IsSystemAdmin { get; set; }
    public bool IsAgent { get; set; }
    /// <summary>Effective global permission keys (direct ∪ group-derived ∪ Everyone).</summary>
    public HashSet<string> GlobalPermissions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Effective workspace permission keys per node path (role-derived ∪ group-derived).</summary>
    public Dictionary<string, HashSet<string>> WorkspacePermissions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Group names the user belongs to (active groups).</summary>
    public List<string> Groups { get; set; } = new();
    /// <summary>For PAT-authenticated requests: the token's own scope, which further narrows access.</summary>
    public HashSet<string>? TokenScope { get; set; }
    /// <summary>"session" or "pat" — how the principal was authenticated.</summary>
    public string AuthMethod { get; set; } = "session";

    public bool HasGlobalPermission(string key) =>
        IsSystemAdmin || GlobalPermissions.Contains(key);

    public bool HasWorkspacePermission(string nodePath, string key) =>
        IsSystemAdmin || (WorkspacePermissions.TryGetValue(nodePath, out var set) && set.Contains(key));
}

// ── Wire DTOs (shapes mirror Windshift so existing clients port cleanly) ────────────────────────

public class UserDto
{
    public int Id { get; set; }
    public string Email { get; set; } = "";
    public string Username { get; set; } = "";
    public string FirstName { get; set; } = "";
    public string LastName { get; set; } = "";
    public bool IsActive { get; set; }
    public bool IsAgent { get; set; }
    public bool RequiresPasswordReset { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class LoginRequest
{
    // StepFlow camelCase clients post emailOrUsername.
    public string? EmailOrUsername { get; set; }

    // Windshift clients post the Windshift-native snake_case key; accepted as an alias so
    // existing Windshift auth clients port cleanly (see IDENTITY-AND-AUTHORIZATION.md).
    [JsonProperty("email_or_username")]
    public string? EmailOrUsernameWindshift { get; set; }

    public string? Password { get; set; }
    public bool RememberMe { get; set; }

    /// <summary>Effective login identifier: camelCase wins, snake_case as the Windshift-compatible fallback.</summary>
    public string? Login => !string.IsNullOrWhiteSpace(EmailOrUsername) ? EmailOrUsername : EmailOrUsernameWindshift;
}

public class LoginResponse
{
    public bool Success { get; set; }
    public UserDto? User { get; set; }
    public string? Message { get; set; }
}

public class CreateUserRequest
{
    public string? Email { get; set; }
    public string? Username { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Password { get; set; }
    public bool? IsActive { get; set; }
    public bool IsAgent { get; set; }
    public int? AgentOwnerUserId { get; set; }
}

public class ApiTokenDto
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Name { get; set; } = "";
    public string TokenPrefix { get; set; } = "";
    public List<string> Permissions { get; set; } = new();
    public bool IsTemporary { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>Returned once at creation — the plaintext token is never recoverable afterwards.</summary>
public class ApiTokenResponse
{
    public string Token { get; set; } = "";
    public ApiTokenDto ApiToken { get; set; } = new();
}

public class CreateApiTokenRequest
{
    public string? Name { get; set; }
    public int? UserId { get; set; }
    public List<string>? Permissions { get; set; }
    /// <summary>"yyyy-MM-dd" (caller timezone), mirroring Windshift's expires_on convention.</summary>
    public string? ExpiresOn { get; set; }
}

public class PermissionSummaryDto
{
    public int UserId { get; set; }
    public bool HasSystemAdmin { get; set; }
    public List<string> GlobalPermissions { get; set; } = new();
    /// <summary>node_path → effective workspace permission keys.</summary>
    public Dictionary<string, List<string>> WorkspacePermissions { get; set; } = new();
}

public class GroupDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool IsSystemGroup { get; set; }
    public bool IsActive { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class GroupMemberDto
{
    public int UserId { get; set; }
    public string Username { get; set; } = "";
    public string Email { get; set; } = "";
    public DateTime AddedAt { get; set; }
}

public class RoleDto
{
    public int Id { get; set; }
    public string? BuiltinKey { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool IsSystem { get; set; }
    public bool PermissionsEnabled { get; set; }
}

public class PermissionDto
{
    public int Id { get; set; }
    public string PermissionKey { get; set; } = "";
    public string PermissionName { get; set; } = "";
    public string? Description { get; set; }
    public string Scope { get; set; } = "global";
    public bool IsSystem { get; set; }
}

/// <summary>Result of validating a presented credential (session cookie or PAT).</summary>
public class ValidateResult
{
    public bool Valid { get; set; }
    public int? UserId { get; set; }
    public string? Username { get; set; }
    public string? AuthMethod { get; set; }
    public int? TokenId { get; set; }
    public string? TokenName { get; set; }
    public List<string> Permissions { get; set; } = new();
    public DateTime? ExpiresAt { get; set; }
}

public class SetupStatusDto
{
    public bool SetupCompleted { get; set; }
}