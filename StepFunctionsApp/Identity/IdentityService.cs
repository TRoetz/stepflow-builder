using System.Collections.Concurrent;

using Newtonsoft.Json;

namespace StepFunctionsApp.Identity;

/// <summary>Result of a login attempt. The session token is surfaced separately so the controller can set the cookie.</summary>
public class LoginOutcome
{
    public bool Success { get; set; }
    public User? User { get; set; }
    public string? SessionToken { get; set; }
    public string? Message { get; set; }
}

/// <summary>
/// Business logic for the ported identity model: first-run setup, login/sessions, PAT lifecycle, user and
/// group administration, role/permission grants, and principal resolution. Validation failures throw
/// InvalidOperationException with a user-facing message; controllers map those to BadRequest/Unauthorized.
/// </summary>
public class IdentityService
{
    private readonly IdentityStore _store;
    private readonly PermissionResolver _resolver;
    private readonly IdentityOptions _options;
    private readonly IIdentityProvider _identityProvider;

    /// <summary>
    /// Cache of Windshift bearer resolutions (integration mode), keyed by SHA-256 of the token — mirrors
    /// AWP's WindshiftIdentityResolver. Positive results only; entries expire lazily after Identity:Windshift:CacheSeconds.
    /// </summary>
    private readonly ConcurrentDictionary<string, (AuthenticatedPrincipal Principal, DateTime ExpiresAt)> _windshiftPrincipalCache = new();

    public IdentityService(IdentityStore store, PermissionResolver resolver, IdentityOptions options, IIdentityProvider? identityProvider = null)
    {
        _store = store;
        _resolver = resolver;
        _options = options;
        _identityProvider = identityProvider ?? new StandaloneIdentityProvider();
    }

    // ── Setup ──────────────────────────────────────────────────────────────────────────────────

    public SetupStatusDto GetSetupStatus() => new() { SetupCompleted = _store.UserCount() > 0 };

    /// <summary>Creates the first administrator (grants system.admin). Rejects when any user already exists.</summary>
    public User CompleteSetup(CreateUserRequest req)
    {
        if (_store.UserCount() > 0) throw new InvalidOperationException("Setup has already been completed");
        var email = Require(req.Email, "email");
        var username = Require(req.Username, "username");
        var password = Require(req.Password, "password");

        var user = new User
        {
            Email = email.Trim(), Username = username.Trim(),
            FirstName = req.FirstName?.Trim() ?? "", LastName = req.LastName?.Trim() ?? "",
            IsActive = true, PasswordHash = IdentityCrypto.HashPassword(password), IsAgent = false,
        };
        var id = _store.CreateUser(user);
        user.Id = id;

        var admin = _store.GetPermissionByKey(PermissionResolver.SystemAdminKey)
                    ?? throw new InvalidOperationException("system.admin permission is not seeded");
        _store.GrantGlobalPermission(id, admin.Id, null);
        return user;
    }

    // ── Authentication ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Verifies credentials and opens a session. In standalone mode this checks the local store; in Windshift
    /// integration mode it validates against the master and provisions a local shadow user. Inactive/agent/unknown
    /// users are indistinguishable from a bad password.
    /// </summary>
    public async Task<LoginOutcome> LoginAsync(LoginRequest req, string? ip, string? userAgent, CancellationToken ct = default)
    {
        var login = (req.Login ?? "").Trim();
        if (login.Length == 0 || string.IsNullOrEmpty(req.Password))
            return new LoginOutcome { Success = false, Message = "email_or_username and password are required" };

        User user;
        if (_options.IsIntegrationMode && _identityProvider.IsConfigured)
        {
            // Windshift is the identity master: validate credentials there, then ensure a local shadow user.
            var external = await _identityProvider.AuthenticateAsync(login, req.Password, ct);
            if (external == null)
                return new LoginOutcome { Success = false, Message = "invalid credentials" };
            user = EnsureExternalUser(external);
            if (!user.IsActive)
                return new LoginOutcome { Success = false, Message = "invalid credentials" };
        }
        else
        {
            // Standalone: verify against the local store.
            var local = _store.GetByUsernameOrEmail(login);
            if (local == null || local.IsAgent || !local.IsActive ||
                !IdentityCrypto.VerifyPassword(req.Password, local.PasswordHash))
                return new LoginOutcome { Success = false, Message = "invalid credentials" };
            user = local;
        }

        var session = new UserSession
        {
            UserId = user.Id,
            SessionToken = IdentityCrypto.GenerateSessionToken(),
            ExpiresAt = DateTime.UtcNow.AddHours(_options.SessionLifetimeHours),
            IpAddress = ip,
            UserAgent = userAgent,
        };
        _store.CreateSession(session);
        return new LoginOutcome { Success = true, User = user, SessionToken = session.SessionToken };
    }

    /// <summary>
    /// Provisions or refreshes a local shadow user for an authenticated Windshift identity (integration mode).
    /// Windshift is the identity master; StepFlow's grants, groups, and roles hang off this local record.
    /// </summary>
    public User EnsureExternalUser(ExternalIdentity external)
    {
        var username = Require(external.Username, "username");
        var email = string.IsNullOrWhiteSpace(external.Email)
            ? $"{username}@windshift.local"
            : external.Email.Trim();

        var user = _store.GetByUsernameOrEmail(username) ?? _store.GetByUsernameOrEmail(email);
        if (user == null)
        {
            user = new User
            {
                Email = email, Username = username,
                FirstName = external.FirstName ?? "", LastName = external.LastName ?? "",
                IsActive = true, IsAgent = false,
                // No local password: Windshift is the master and validates credentials.
            };
            user.Id = _store.CreateUser(user);
        }
        else
        {
            // Refresh the profile from the master. Never touch is_active or password here.
            var changed = !string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase)
                       || !string.Equals(user.FirstName, external.FirstName ?? "", StringComparison.Ordinal)
                       || !string.Equals(user.LastName, external.LastName ?? "", StringComparison.Ordinal);
            if (changed)
            {
                user.Email = email;
                user.FirstName = external.FirstName ?? "";
                user.LastName = external.LastName ?? "";
                _store.UpdateUser(user);
            }
        }

        // Windshift admin ⇒ ensure the StepFlow system.admin grant (idempotent INSERT OR IGNORE).
        // Revocation is intentionally managed locally and is not auto-revoked from the master.
        if (external.IsAdmin)
        {
            var admin = _store.GetPermissionByKey(PermissionResolver.SystemAdminKey);
            if (admin != null) _store.GrantGlobalPermission(user.Id, admin.Id, null);
        }
        return user;
    }

    public void Logout(string? sessionToken)
    {
        if (!string.IsNullOrEmpty(sessionToken)) _store.DeactivateSession(sessionToken);
    }

    /// <summary>
    /// Resolves the principal for a presented credential. Bearer (PAT) wins over cookie session.
    /// Returns null when no credential is present; throws nothing — an invalid credential yields null.
    /// In Windshift integration mode a bearer token that is not a local PAT is resolved through Windshift's
    /// introspection endpoint (GET /api/auth/introspect) and mapped onto a local shadow user; resolved
    /// principals are cached briefly, keyed by token hash (Identity:Windshift:CacheSeconds). Local session
    /// cookies and local PATs resolve identically in both modes. Fail closed: an unverifiable bearer yields
    /// null — it never authenticates.
    /// </summary>
    public async Task<AuthenticatedPrincipal?> AuthenticateAsync(string? sessionToken, string? bearerToken, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(bearerToken))
        {
            var local = AuthenticateLocalBearer(bearerToken);
            if (local != null) return local; // a local PAT wins in both modes
            if (_options.IsIntegrationMode && _identityProvider.IsConfigured)
                return await ResolveWindshiftBearerAsync(bearerToken, ct);
            return null;
        }

        return AuthenticateLocalSession(sessionToken);
    }

    private AuthenticatedPrincipal? AuthenticateLocalBearer(string bearerToken)
    {
        var token = _store.GetTokenByHash(IdentityCrypto.HashToken(bearerToken));
        if (token == null) return null;
        var user = _store.GetUserById(token.UserId);
        if (user == null || !user.IsActive) return null;
        _store.TouchTokenLastUsed(token.Id);
        return ResolvePrincipalForToken(user, token);
    }

    private AuthenticatedPrincipal? AuthenticateLocalSession(string? sessionToken)
    {
        if (string.IsNullOrEmpty(sessionToken)) return null;
        var session = _store.GetActiveSession(sessionToken);
        if (session == null) return null;
        var user = _store.GetUserById(session.UserId);
        return user != null && user.IsActive ? _resolver.Resolve(user, "session") : null;
    }

    /// <summary>
    /// Resolves a Windshift-issued bearer token through introspection, caching the resulting principal briefly
    /// (keyed by token hash, mirroring AWP's WindshiftIdentityResolver). Fail closed: invalid token, unparseable
    /// response, or unreachable master yield null.
    /// </summary>
    private async Task<AuthenticatedPrincipal?> ResolveWindshiftBearerAsync(string bearerToken, CancellationToken ct)
    {
        var cacheKey = IdentityCrypto.HashToken(bearerToken);
        if (_windshiftPrincipalCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
            return cached.Principal;

        var introspection = await _identityProvider.IntrospectTokenAsync(bearerToken, ct);
        if (introspection == null || string.IsNullOrWhiteSpace(introspection.Username)) return null;

        var principal = MapWindshiftPrincipal(introspection);
        var ttl = TimeSpan.FromSeconds(Math.Max(1, _options.Windshift.CacheSeconds));
        _windshiftPrincipalCache[cacheKey] = (principal, DateTime.UtcNow.Add(ttl));
        return principal;
    }

    /// <summary>
    /// Maps an introspected Windshift identity onto the local principal model: provisions/refreshes a local
    /// shadow user (so grants, groups, and roles hang off a stable record — the same path the Windshift
    /// password-proxy login uses), resolves the local baseline, then merges Windshift's asserted effective
    /// permissions and memberships on top — Windshift is the master for both.
    /// </summary>
    private AuthenticatedPrincipal MapWindshiftPrincipal(WindshiftTokenIntrospection introspection)
    {
        var user = EnsureExternalUser(new ExternalIdentity
        {
            Username = introspection.Username!,
            Email = introspection.Email ?? "",
            IsAdmin = introspection.HasSystemAdmin,
        });

        var principal = _resolver.Resolve(user, "windshift");
        foreach (var key in introspection.Permissions) principal.GlobalPermissions.Add(key);
        foreach (var group in introspection.Groups)
            if (!principal.Groups.Contains(group.Name, StringComparer.OrdinalIgnoreCase))
                principal.Groups.Add(group.Name);
        if (introspection.HasSystemAdmin) principal.IsSystemAdmin = true;
        principal.IsAgent = introspection.IsAgent;
        return principal;
    }

    /// <summary>Effective principal for a PAT, with the token's own scope applied as a cap on global permissions.</summary>
    public AuthenticatedPrincipal ResolvePrincipalForToken(User user, ApiToken token)
    {
        var principal = _resolver.Resolve(user, "pat");
        var scope = ParsePermissions(token.PermissionsJson);
        principal.TokenScope = scope;
        if (scope.Count > 0)
        {
            principal.GlobalPermissions = new HashSet<string>(
                principal.GlobalPermissions.Where(scope.Contains), StringComparer.OrdinalIgnoreCase);
            principal.IsSystemAdmin = principal.GlobalPermissions.Contains(PermissionResolver.SystemAdminKey);
        }
        return principal;
    }

    /// <summary>Validates a credential and describes it (backs GET /api/identity/api-tokens/validate).</summary>
    public ValidateResult Validate(string? sessionToken, string? bearerToken)
    {
        if (!string.IsNullOrEmpty(bearerToken))
        {
            var token = _store.GetTokenByHash(IdentityCrypto.HashToken(bearerToken));
            if (token == null) return new ValidateResult { Valid = false };
            var user = _store.GetUserById(token.UserId);
            if (user == null || !user.IsActive) return new ValidateResult { Valid = false };
            _store.TouchTokenLastUsed(token.Id);
            return new ValidateResult
            {
                Valid = true, UserId = user.Id, Username = user.Username, AuthMethod = "pat",
                TokenId = token.Id, TokenName = token.Name,
                Permissions = ParsePermissions(token.PermissionsJson).ToList(), ExpiresAt = token.ExpiresAt,
            };
        }

        if (!string.IsNullOrEmpty(sessionToken))
        {
            var session = _store.GetActiveSession(sessionToken);
            if (session == null) return new ValidateResult { Valid = false };
            var user = _store.GetUserById(session.UserId);
            if (user == null || !user.IsActive) return new ValidateResult { Valid = false };
            return new ValidateResult { Valid = true, UserId = user.Id, Username = user.Username, AuthMethod = "session" };
        }

        return new ValidateResult { Valid = false };
    }

    // ── Users ──────────────────────────────────────────────────────────────────────────────────

    public List<User> ListUsers() => _store.ListUsers();

    public User GetUser(int id) =>
        _store.GetUserById(id) ?? throw new InvalidOperationException($"User {id} not found");

    public User CreateUser(CreateUserRequest req, AuthenticatedPrincipal? actingUser = null)
    {
        var email = Require(req.Email, "email");
        var username = Require(req.Username, "username");
        if (_store.GetByUsernameOrEmail(email.Trim()) != null) throw new InvalidOperationException($"Email '{email}' is already in use");
        if (_store.GetByUsernameOrEmail(username.Trim()) != null) throw new InvalidOperationException($"Username '{username}' is already in use");

        var user = new User
        {
            Email = email.Trim(), Username = username.Trim(),
            FirstName = req.FirstName?.Trim() ?? "", LastName = req.LastName?.Trim() ?? "",
            IsActive = req.IsActive ?? true, IsAgent = req.IsAgent,
            AgentOwnerUserId = req.IsAgent ? req.AgentOwnerUserId : null,
            PasswordHash = string.IsNullOrEmpty(req.Password) ? null : IdentityCrypto.HashPassword(req.Password),
        };
        if (user.IsAgent && user.AgentOwnerUserId == null)
            throw new InvalidOperationException("Agent users require an agent_owner_user_id");
        user.Id = _store.CreateUser(user);
        return user;
    }

    /// <summary>Creates an invited user (no password, requires_password_reset) and returns the invite token for out-of-band delivery.</summary>
    public (User User, string InviteToken) InviteUser(CreateUserRequest req)
    {
        var email = Require(req.Email, "email");
        var username = Require(req.Username, "username");
        if (_store.GetByUsernameOrEmail(email.Trim()) != null) throw new InvalidOperationException($"Email '{email}' is already in use");
        if (_store.GetByUsernameOrEmail(username.Trim()) != null) throw new InvalidOperationException($"Username '{username}' is already in use");
        var user = new User
        {
            Email = email.Trim(), Username = username.Trim(),
            FirstName = req.FirstName?.Trim() ?? "", LastName = req.LastName?.Trim() ?? "",
            IsActive = true, IsAgent = false, RequiresPasswordReset = true,
        };
        user.Id = _store.CreateUser(user);
        var inviteToken = IdentityCrypto.GenerateSessionToken();
        _store.CreateInvitation(user.Id, inviteToken, DateTime.UtcNow.AddDays(7));
        return (user, inviteToken);
    }

    public User SetActive(int id, bool active)
    {
        var user = GetUser(id);
        _store.SetActive(id, active);
        user.IsActive = active;
        return user;
    }

    public static UserDto ToDto(User u) => new()
    {
        Id = u.Id, Email = u.Email, Username = u.Username, FirstName = u.FirstName, LastName = u.LastName,
        IsActive = u.IsActive, IsAgent = u.IsAgent, RequiresPasswordReset = u.RequiresPasswordReset, CreatedAt = u.CreatedAt,
    };

    // ── API tokens ─────────────────────────────────────────────────────────────────────────────

    public ApiTokenResponse CreateToken(CreateApiTokenRequest req, AuthenticatedPrincipal actingUser)
    {
        var name = Require(req.Name, "name");
        var targetUserId = req.UserId ?? actingUser.Id;
        var isAdmin = actingUser.IsSystemAdmin || actingUser.HasGlobalPermission(PermissionResolver.SystemAdminKey);
        if (targetUserId != actingUser.Id && !isAdmin)
            throw new InvalidOperationException("Only a system administrator may mint tokens for other users");

        var target = _store.GetUserById(targetUserId) ?? throw new InvalidOperationException($"User {targetUserId} not found");
        if (!target.IsActive) throw new InvalidOperationException("Cannot mint a token for an inactive user");

        // Empty scope = the token acts with the user's full effective permissions; a non-empty scope caps them.
        var scope = req.Permissions ?? new List<string>();
        DateTime? expiresAt = ParseExpiresOn(req.ExpiresOn);
        if (expiresAt == null && !isAdmin)
            expiresAt = DateTime.UtcNow.AddDays(_options.DefaultTokenExpiryDays);

        var plaintext = IdentityCrypto.GenerateToken(_options.TokenPrefix);
        var token = new ApiToken
        {
            UserId = targetUserId, Name = name.Trim(),
            TokenHash = IdentityCrypto.HashToken(plaintext),
            TokenPrefix = IdentityCrypto.TokenPrefixOf(plaintext),
            PermissionsJson = JsonConvert.SerializeObject(scope),
            ExpiresAt = expiresAt,
        };
        token.Id = _store.CreateToken(token);
        return new ApiTokenResponse { Token = plaintext, ApiToken = ToDto(token) };
    }

    public List<ApiToken> ListTokens(int userId) => _store.ListTokensForUser(userId);

    public void RevokeToken(int tokenId, AuthenticatedPrincipal actingUser)
    {
        var token = _store.GetTokenById(tokenId) ?? throw new InvalidOperationException($"Token {tokenId} not found");
        var isAdmin = actingUser.HasGlobalPermission(PermissionResolver.SystemAdminKey);
        if (token.UserId != actingUser.Id && !isAdmin)
            throw new InvalidOperationException("You may only revoke your own tokens");
        _store.RevokeToken(tokenId);
    }

    public static ApiTokenDto ToDto(ApiToken t) => new()
    {
        Id = t.Id, UserId = t.UserId, Name = t.Name, TokenPrefix = t.TokenPrefix,
        Permissions = ParsePermissions(t.PermissionsJson).ToList(), IsTemporary = t.IsTemporary,
        ExpiresAt = t.ExpiresAt, LastUsedAt = t.LastUsedAt, CreatedAt = t.CreatedAt,
    };

    // ── Permissions & roles ────────────────────────────────────────────────────────────────────

    public List<Permission> ListPermissions() => _store.ListPermissions();
    public List<WorkspaceRole> ListRoles() => _store.ListRoles();

    /// <summary>Effective permission summary for a user (direct ∪ group ∪ Everyone, fail-closed).</summary>
    public PermissionSummaryDto GetUserPermissions(int userId)
    {
        var user = GetUser(userId);
        var principal = _resolver.Resolve(user);
        return new PermissionSummaryDto
        {
            UserId = userId,
            HasSystemAdmin = principal.IsSystemAdmin,
            GlobalPermissions = principal.GlobalPermissions.OrderBy(k => k).ToList(),
            WorkspacePermissions = principal.WorkspacePermissions
                .ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(k => k).ToList()),
        };
    }

    public void GrantGlobalPermission(int userId, string permissionKey, AuthenticatedPrincipal actingUser)
    {
        EnsureAdmin(actingUser);
        var permission = _store.GetPermissionByKey(permissionKey)
                           ?? throw new InvalidOperationException($"Unknown permission '{permissionKey}'");
        GetUser(userId);
        _store.GrantGlobalPermission(userId, permission.Id, actingUser.Id);
    }

    public void RevokeGlobalPermission(int userId, string permissionKey, AuthenticatedPrincipal actingUser)
    {
        EnsureAdmin(actingUser);
        var permission = _store.GetPermissionByKey(permissionKey)
                           ?? throw new InvalidOperationException($"Unknown permission '{permissionKey}'");
        _store.RevokeGlobalPermission(userId, permission.Id);
    }

    public void AssignWorkspaceRole(int userId, string nodePath, string roleKey, AuthenticatedPrincipal actingUser)
    {
        EnsureAdmin(actingUser);
        if (string.IsNullOrWhiteSpace(nodePath)) throw new InvalidOperationException("node_path is required");
        var role = ResolveRole(roleKey);
        GetUser(userId);
        _store.AssignUserRole(userId, nodePath.Trim(), role.Id, actingUser.Id);
    }

    public void RevokeWorkspaceRole(int userId, string nodePath, string roleKey, AuthenticatedPrincipal actingUser)
    {
        EnsureAdmin(actingUser);
        var role = ResolveRole(roleKey);
        _store.RevokeUserRole(userId, nodePath.Trim(), role.Id);
    }

    // ── Groups ─────────────────────────────────────────────────────────────────────────────────

    public List<Group> ListGroups() => _store.ListGroups();

    public Group GetGroup(int id) => _store.GetGroupById(id) ?? throw new InvalidOperationException($"Group {id} not found");

    public Group CreateGroup(string name, string? description, AuthenticatedPrincipal? actingUser)
    {
        var groupName = Require(name, "name");
        if (_store.GetGroupByName(groupName.Trim()) != null) throw new InvalidOperationException($"Group '{name}' already exists");
        var group = new Group { Name = groupName.Trim(), Description = description, CreatedBy = actingUser?.Id };
        group.Id = _store.CreateGroup(group);
        return group;
    }

    public Group UpdateGroup(int id, string name, string? description, bool isActive)
    {
        var group = GetGroup(id);
        group.Name = Require(name, "name").Trim();
        group.Description = description;
        group.IsActive = isActive;
        _store.UpdateGroup(group);
        return group;
    }

    public void DeleteGroup(int id)
    {
        GetGroup(id); // existence check (throws if missing)
        _store.DeleteGroup(id);
    }

    public List<GroupMemberDto> ListGroupMembers(int groupId)
    {
        GetGroup(groupId); // existence check
        return _store.ListGroupMembers(groupId);
    }

    public void AddGroupMember(int groupId, int userId, AuthenticatedPrincipal? actingUser)
    {
        GetGroup(groupId); GetUser(userId);
        _store.AddGroupMember(groupId, userId, actingUser?.Id);
    }

    public void RemoveGroupMember(int groupId, int userId) => _store.RemoveGroupMember(groupId, userId);

    public List<string> ListUserGroups(int userId) => _store.ListGroupNamesForUser(userId);

    public void GrantGroupGlobalPermission(int groupId, string permissionKey, AuthenticatedPrincipal actingUser)
    {
        EnsureAdmin(actingUser);
        var permission = _store.GetPermissionByKey(permissionKey)
                           ?? throw new InvalidOperationException($"Unknown permission '{permissionKey}'");
        GetGroup(groupId);
        _store.GrantGroupGlobalPermission(groupId, permission.Id, actingUser.Id);
    }

    public void RevokeGroupGlobalPermission(int groupId, string permissionKey, AuthenticatedPrincipal actingUser)
    {
        EnsureAdmin(actingUser);
        var permission = _store.GetPermissionByKey(permissionKey)
                           ?? throw new InvalidOperationException($"Unknown permission '{permissionKey}'");
        _store.RevokeGroupGlobalPermission(groupId, permission.Id);
    }

    public void AssignGroupWorkspaceRole(int groupId, string nodePath, string roleKey, AuthenticatedPrincipal actingUser)
    {
        EnsureAdmin(actingUser);
        if (string.IsNullOrWhiteSpace(nodePath)) throw new InvalidOperationException("node_path is required");
        var role = ResolveRole(roleKey);
        GetGroup(groupId);
        _store.AssignGroupWorkspaceRole(groupId, nodePath.Trim(), role.Id, actingUser.Id);
    }

    public void RevokeGroupWorkspaceRole(int groupId, string nodePath, string roleKey, AuthenticatedPrincipal actingUser)
    {
        EnsureAdmin(actingUser);
        var role = ResolveRole(roleKey);
        _store.RevokeGroupWorkspaceRole(groupId, nodePath.Trim(), role.Id);
    }

    // ── Helpers ────────────────────────────────────────────────────────────────────────────────

    private WorkspaceRole ResolveRole(string roleKey)
    {
        var role = _store.GetRoleByBuiltinKey(roleKey)
                   ?? _store.ListRoles().FirstOrDefault(r => string.Equals(r.Name, roleKey, StringComparison.OrdinalIgnoreCase));
        return role ?? throw new InvalidOperationException($"Unknown role '{roleKey}'");
    }

    private static void EnsureAdmin(AuthenticatedPrincipal actingUser)
    {
        if (!actingUser.HasGlobalPermission(PermissionResolver.SystemAdminKey))
            throw new UnauthorizedAccessException("system.admin permission is required");
    }

    private static string Require(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException($"'{field}' is required");
        return value;
    }

    private static DateTime? ParseExpiresOn(string? expiresOn)
    {
        if (string.IsNullOrWhiteSpace(expiresOn)) return null;
        if (!DateTime.TryParseExact(expiresOn.Trim(), "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var day))
            throw new InvalidOperationException("expires_on must be formatted yyyy-MM-dd");
        return day.AddHours(23).AddMinutes(59);
    }

    public static HashSet<string> ParsePermissions(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var list = JsonConvert.DeserializeObject<List<string>>(json) ?? new List<string>();
            return new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }
}