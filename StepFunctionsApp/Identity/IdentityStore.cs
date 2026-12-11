using Microsoft.Data.Sqlite;
using StepFunctionsApp.StepFunctions;

namespace StepFunctionsApp.Identity;

/// <summary>
/// Raw-SQLite data access for the ported identity model. One connection per operation (Microsoft.Data.Sqlite
/// connections are not safe for concurrent commands; pooling makes this cheap) — the same posture as the
/// other stores in this app. Schema is created/seeded once at startup by the caller (see Program.cs).
/// </summary>
public class IdentityStore
{
    private readonly string _dbPath;

    public IdentityStore(string dbPath) => _dbPath = dbPath;

    /// <summary>Creates the schema + seeds the permission catalog and built-in roles idempotently. Call once at startup.</summary>
    public void Initialize()
    {
        using var conn = Open();
        IdentitySchema.EnsureSchema(conn);
        IdentitySchema.Seed(conn);
    }

    private SqliteConnection Open() => StepFlowDataDb.Open(_dbPath);

    // ── Parameter + row helpers ────────────────────────────────────────────────────────────────

    private static void Bind(SqliteCommand cmd, params (string Name, object? Value)[] ps)
    {
        foreach (var (name, value) in ps)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    private static int I(SqliteDataReader r, string n) => r.IsDBNull(r.GetOrdinal(n)) ? 0 : r.GetInt32(r.GetOrdinal(n));
    private static string S(SqliteDataReader r, string n) => r.IsDBNull(r.GetOrdinal(n)) ? "" : r.GetString(r.GetOrdinal(n));
    private static string? SN(SqliteDataReader r, string n) => r.IsDBNull(r.GetOrdinal(n)) ? null : r.GetString(r.GetOrdinal(n));
    private static bool B(SqliteDataReader r, string n) => !r.IsDBNull(r.GetOrdinal(n)) && r.GetInt32(r.GetOrdinal(n)) != 0;
    private static DateTime D(SqliteDataReader r, string n) => r.IsDBNull(r.GetOrdinal(n)) ? default : r.GetDateTime(r.GetOrdinal(n));
    private static DateTime? DN(SqliteDataReader r, string n) => r.IsDBNull(r.GetOrdinal(n)) ? null : r.GetDateTime(r.GetOrdinal(n));

    private List<T> QueryList<T>(string sql, Func<SqliteDataReader, T> map, params (string, object?)[] ps)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, ps);
        using var reader = cmd.ExecuteReader();
        var list = new List<T>();
        while (reader.Read()) list.Add(map(reader));
        return list;
    }

    private T? QueryOne<T>(string sql, Func<SqliteDataReader, T> map, params (string, object?)[] ps)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, ps);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? map(reader) : default;
    }

    private int Execute(string sql, params (string, object?)[] ps)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, ps);
        return cmd.ExecuteNonQuery();
    }

    // ── Users ──────────────────────────────────────────────────────────────────────────────────

    private static User MapUser(SqliteDataReader r) => new()
    {
        Id = I(r, "id"), Email = S(r, "email"), Username = S(r, "username"),
        FirstName = S(r, "first_name"), LastName = S(r, "last_name"), IsActive = B(r, "is_active"),
        AvatarUrl = SN(r, "avatar_url"), PasswordHash = SN(r, "password_hash"),
        RequiresPasswordReset = B(r, "requires_password_reset"), Timezone = SN(r, "timezone"),
        Language = S(r, "language"), IsAgent = B(r, "is_agent"),
        AgentOwnerUserId = r.IsDBNull(r.GetOrdinal("agent_owner_user_id")) ? null : I(r, "agent_owner_user_id"),
        CreatedAt = D(r, "created_at"), UpdatedAt = D(r, "updated_at"),
    };

    public User? GetUserById(int id) =>
        QueryOne("SELECT * FROM users WHERE id = $id", MapUser, ("$id", id));

    public User? GetByUsernameOrEmail(string login) =>
        QueryOne("SELECT * FROM users WHERE username = $login COLLATE NOCASE OR email = $login COLLATE NOCASE",
            MapUser, ("$login", login));

    public List<User> ListUsers() =>
        QueryList("SELECT * FROM users ORDER BY username", MapUser);

    public int UserCount() =>
        QueryOne("SELECT COUNT(*) FROM users", r => I(r, "COUNT(*)"));

    public int CreateUser(User u)
    {
        Execute("""
            INSERT INTO users (email, username, first_name, last_name, is_active, password_hash,
                               requires_password_reset, language, is_agent, agent_owner_user_id)
            VALUES ($email, $username, $firstName, $lastName, $isActive, $passwordHash, $requiresReset, $language, $isAgent, $ownerId);
            """,
            ("$email", u.Email), ("$username", u.Username), ("$firstName", u.FirstName), ("$lastName", u.LastName),
            ("$isActive", u.IsActive ? 1 : 0), ("$passwordHash", u.PasswordHash),
            ("$requiresReset", u.RequiresPasswordReset ? 1 : 0), ("$language", u.Language),
            ("$isAgent", u.IsAgent ? 1 : 0), ("$ownerId", u.AgentOwnerUserId));
        return QueryOne("SELECT last_insert_rowid()", r => I(r, "last_insert_rowid()"));
    }

    public void UpdateUser(User u) =>
        Execute("""
            UPDATE users SET email=$email, username=$username, first_name=$firstName, last_name=$lastName,
              is_active=$isActive, avatar_url=$avatarUrl, language=$language, updated_at=CURRENT_TIMESTAMP
            WHERE id=$id;
            """,
            ("$email", u.Email), ("$username", u.Username), ("$firstName", u.FirstName), ("$lastName", u.LastName),
            ("$isActive", u.IsActive ? 1 : 0), ("$avatarUrl", u.AvatarUrl), ("$language", u.Language), ("$id", u.Id));

    public void SetPasswordHash(int userId, string hash) =>
        Execute("UPDATE users SET password_hash=$hash, updated_at=CURRENT_TIMESTAMP WHERE id=$id",
            ("$hash", hash), ("$id", userId));

    public void SetActive(int userId, bool active) =>
        Execute("UPDATE users SET is_active=$active, updated_at=CURRENT_TIMESTAMP WHERE id=$id",
            ("$active", active ? 1 : 0), ("$id", userId));

    // ── Sessions ───────────────────────────────────────────────────────────────────────────────

    private static UserSession MapSession(SqliteDataReader r) => new()
    {
        Id = I(r, "id"), UserId = I(r, "user_id"), SessionToken = S(r, "session_token"),
        ExpiresAt = D(r, "expires_at"), IpAddress = SN(r, "ip_address"), UserAgent = SN(r, "user_agent"),
        IsActive = B(r, "is_active"), CreatedAt = D(r, "created_at"),
    };

    public int CreateSession(UserSession s)
    {
        Execute("""
            INSERT INTO user_sessions (user_id, session_token, expires_at, ip_address, user_agent)
            VALUES ($userId, $token, $expiresAt, $ip, $ua);
            """,
            ("$userId", s.UserId), ("$token", s.SessionToken), ("$expiresAt", s.ExpiresAt),
            ("$ip", s.IpAddress), ("$ua", s.UserAgent));
        return QueryOne("SELECT last_insert_rowid()", r => I(r, "last_insert_rowid()"));
    }

    public UserSession? GetActiveSession(string token) =>
        QueryOne("SELECT * FROM user_sessions WHERE session_token=$token AND is_active=1 AND expires_at > $now",
            MapSession, ("$token", token), ("$now", DateTime.UtcNow));

    public void DeactivateSession(string token) =>
        Execute("UPDATE user_sessions SET is_active=0 WHERE session_token=$token", ("$token", token));

    public void DeleteExpiredSessions() =>
        Execute("DELETE FROM user_sessions WHERE expires_at <= $now OR is_active=0", ("$now", DateTime.UtcNow));

    // ── API tokens ─────────────────────────────────────────────────────────────────────────────

    private static ApiToken MapToken(SqliteDataReader r) => new()
    {
        Id = I(r, "id"), UserId = I(r, "user_id"), Name = S(r, "name"), TokenHash = S(r, "token_hash"),
        TokenPrefix = S(r, "token_prefix"), PermissionsJson = S(r, "permissions"),
        IsTemporary = B(r, "is_temporary"), ExpiresAt = DN(r, "expires_at"), LastUsedAt = DN(r, "last_used_at"),
        CreatedAt = D(r, "created_at"), UpdatedAt = D(r, "updated_at"),
    };

    public int CreateToken(ApiToken t)
    {
        Execute("""
            INSERT INTO api_tokens (user_id, name, token_hash, token_prefix, permissions, is_temporary, expires_at)
            VALUES ($userId, $name, $hash, $prefix, $perms, $temporary, $expiresAt);
            """,
            ("$userId", t.UserId), ("$name", t.Name), ("$hash", t.TokenHash), ("$prefix", t.TokenPrefix),
            ("$perms", t.PermissionsJson), ("$temporary", t.IsTemporary ? 1 : 0), ("$expiresAt", t.ExpiresAt));
        return QueryOne("SELECT last_insert_rowid()", r => I(r, "last_insert_rowid()"));
    }

    public ApiToken? GetTokenByHash(string hash) =>
        QueryOne("SELECT * FROM api_tokens WHERE token_hash=$hash AND (expires_at IS NULL OR expires_at > $now)",
            MapToken, ("$hash", hash), ("$now", DateTime.UtcNow));

    public ApiToken? GetTokenById(int id) =>
        QueryOne("SELECT * FROM api_tokens WHERE id=$id", MapToken, ("$id", id));

    public List<ApiToken> ListTokensForUser(int userId) =>
        QueryList("SELECT * FROM api_tokens WHERE user_id=$userId ORDER BY created_at DESC", MapToken, ("$userId", userId));

    public void RevokeToken(int id) => Execute("DELETE FROM api_tokens WHERE id=$id", ("$id", id));

    public void TouchTokenLastUsed(int id) =>
        Execute("UPDATE api_tokens SET last_used_at=$now WHERE id=$id", ("$now", DateTime.UtcNow), ("$id", id));

    // ── Invitations ──────────────────────────────────────────────────────────────

    public int CreateInvitation(int userId, string token, DateTime expiresAt)
    {
        Execute("""
            INSERT INTO user_invitations (user_id, token, expires_at, created_at)
            VALUES ($userId, $token, $expiresAt, $now)
            """,
            ("$userId", userId), ("$token", token), ("$expiresAt", expiresAt), ("$now", DateTime.UtcNow));
        return QueryOne("SELECT last_insert_rowid()", r => I(r, "last_insert_rowid()"));
    }

    // ── Permissions catalog + grants ───────────────────────────────────────────────────────────

    private static Permission MapPermission(SqliteDataReader r) => new()
    {
        Id = I(r, "id"), PermissionKey = S(r, "permission_key"), PermissionName = S(r, "permission_name"),
        Description = SN(r, "description"), Scope = S(r, "scope"), IsSystem = B(r, "is_system"),
        CreatedAt = D(r, "created_at"), UpdatedAt = D(r, "updated_at"),
    };

    public List<Permission> ListPermissions() =>
        QueryList("SELECT * FROM permissions ORDER BY scope, permission_key", MapPermission);

    public Permission? GetPermissionByKey(string key) =>
        QueryOne("SELECT * FROM permissions WHERE permission_key=$key", MapPermission, ("$key", key));

    public int GrantGlobalPermission(int userId, int permissionId, int? grantedBy) =>
        Execute("""
            INSERT OR IGNORE INTO user_global_permissions (user_id, permission_id, granted_by)
            VALUES ($userId, $permId, $grantedBy);
            """, ("$userId", userId), ("$permId", permissionId), ("$grantedBy", grantedBy));

    public int RevokeGlobalPermission(int userId, int permissionId) =>
        Execute("DELETE FROM user_global_permissions WHERE user_id=$userId AND permission_id=$permId",
            ("$userId", userId), ("$permId", permissionId));

    public List<string> ListGlobalPermissionKeys(int userId) =>
        QueryList("""
            SELECT p.permission_key FROM user_global_permissions ug
            JOIN permissions p ON p.id = ug.permission_id WHERE ug.user_id=$userId;
            """, r => S(r, "permission_key"), ("$userId", userId));

    // ── Roles ──────────────────────────────────────────────────────────────────────────────────

    private static WorkspaceRole MapRole(SqliteDataReader r) => new()
    {
        Id = I(r, "id"), BuiltinKey = SN(r, "builtin_key"), Name = S(r, "name"), Description = SN(r, "description"),
        IsSystem = B(r, "is_system"), DisplayOrder = I(r, "display_order"),
        PermissionsEnabled = B(r, "permissions_enabled"), CreatedAt = D(r, "created_at"), UpdatedAt = D(r, "updated_at"),
    };

    public List<WorkspaceRole> ListRoles() =>
        QueryList("SELECT * FROM workspace_roles ORDER BY display_order", MapRole);

    public WorkspaceRole? GetRoleByBuiltinKey(string key) =>
        QueryOne("SELECT * FROM workspace_roles WHERE builtin_key=$key", MapRole, ("$key", key));

    public WorkspaceRole? GetRoleById(int id) =>
        QueryOne("SELECT * FROM workspace_roles WHERE id=$id", MapRole, ("$id", id));

    public int AssignUserRole(int userId, string nodePath, int roleId, int? grantedBy) =>
        Execute("""
            INSERT OR IGNORE INTO user_workspace_roles (user_id, node_path, role_id, granted_by)
            VALUES ($userId, $nodePath, $roleId, $grantedBy);
            """, ("$userId", userId), ("$nodePath", nodePath), ("$roleId", roleId), ("$grantedBy", grantedBy));

    public int RevokeUserRole(int userId, string nodePath, int roleId) =>
        Execute("DELETE FROM user_workspace_roles WHERE user_id=$userId AND node_path=$nodePath AND role_id=$roleId",
            ("$userId", userId), ("$nodePath", nodePath), ("$roleId", roleId));

    /// <summary>Direct user role assignments: node_path → role_id (only permission-bearing roles).</summary>
    public List<(string NodePath, int RoleId)> ListUserRoleAssignments(int userId) =>
        QueryList("""
            SELECT uw.node_path, uw.role_id FROM user_workspace_roles uw
            JOIN workspace_roles wr ON wr.id = uw.role_id
            WHERE uw.user_id=$userId AND wr.permissions_enabled=1;
            """, r => (S(r, "node_path"), I(r, "role_id")), ("$userId", userId));

    public List<string> GetRolePermissionKeys(int roleId) =>
        QueryList("""
            SELECT p.permission_key FROM role_permissions rp
            JOIN permissions p ON p.id = rp.permission_id
            JOIN workspace_roles wr ON wr.id = rp.role_id
            WHERE rp.role_id=$roleId AND wr.permissions_enabled=1 AND p.scope='workspace';
            """, r => S(r, "permission_key"), ("$roleId", roleId));

    // ── Groups ─────────────────────────────────────────────────────────────────────────────────

    private static Group MapGroup(SqliteDataReader r) => new()
    {
        Id = I(r, "id"), Name = S(r, "name"), Description = SN(r, "description"),
        IsSystemGroup = B(r, "is_system_group"), IsActive = B(r, "is_active"),
        CreatedBy = r.IsDBNull(r.GetOrdinal("created_by")) ? null : I(r, "created_by"),
        CreatedAt = D(r, "created_at"), UpdatedAt = D(r, "updated_at"),
    };

    public int CreateGroup(Group g)
    {
        Execute("""
            INSERT INTO groups (name, description, is_system_group, is_active, created_by)
            VALUES ($name, $description, $system, $active, $createdBy);
            """,
            ("$name", g.Name), ("$description", g.Description), ("$system", g.IsSystemGroup ? 1 : 0),
            ("$active", g.IsActive ? 1 : 0), ("$createdBy", g.CreatedBy));
        return QueryOne("SELECT last_insert_rowid()", r => I(r, "last_insert_rowid()"));
    }

    public Group? GetGroupById(int id) => QueryOne("SELECT * FROM groups WHERE id=$id", MapGroup, ("$id", id));

    public Group? GetGroupByName(string name) =>
        QueryOne("SELECT * FROM groups WHERE name=$name COLLATE NOCASE", MapGroup, ("$name", name));

    public List<Group> ListGroups() => QueryList("SELECT * FROM groups ORDER BY name", MapGroup);

    public void UpdateGroup(Group g) =>
        Execute("""
            UPDATE groups SET name=$name, description=$description, is_active=$active, updated_at=CURRENT_TIMESTAMP
            WHERE id=$id;
            """, ("$name", g.Name), ("$description", g.Description), ("$active", g.IsActive ? 1 : 0), ("$id", g.Id));

    public int DeleteGroup(int id) => Execute("DELETE FROM groups WHERE id=$id", ("$id", id));

    public int AddGroupMember(int groupId, int userId, int? addedBy) =>
        Execute("""
            INSERT OR IGNORE INTO group_members (group_id, user_id, added_by) VALUES ($groupId, $userId, $addedBy);
            """, ("$groupId", groupId), ("$userId", userId), ("$addedBy", addedBy));

    public int RemoveGroupMember(int groupId, int userId) =>
        Execute("DELETE FROM group_members WHERE group_id=$groupId AND user_id=$userId",
            ("$groupId", groupId), ("$userId", userId));

    public List<GroupMemberDto> ListGroupMembers(int groupId) =>
        QueryList("""
            SELECT u.id, u.username, u.email, gm.added_at FROM group_members gm
            JOIN users u ON u.id = gm.user_id WHERE gm.group_id=$groupId ORDER BY u.username;
            """, r => new GroupMemberDto { UserId = I(r, "id"), Username = S(r, "username"), Email = S(r, "email"), AddedAt = D(r, "added_at") },
            ("$groupId", groupId));

    /// <summary>Active group names the user belongs to (plus the implicit "everyone" group when it exists).</summary>
    public List<string> ListGroupNamesForUser(int userId) =>
        QueryList("""
            SELECT g.name FROM group_members gm JOIN groups g ON g.id = gm.group_id
            WHERE gm.user_id=$userId AND g.is_active=1;
            """, r => S(r, "name"), ("$userId", userId));

    public int GrantGroupGlobalPermission(int groupId, int permissionId, int? grantedBy) =>
        Execute("""
            INSERT OR IGNORE INTO group_global_permissions (group_id, permission_id, granted_by)
            VALUES ($groupId, $permId, $grantedBy);
            """, ("$groupId", groupId), ("$permId", permissionId), ("$grantedBy", grantedBy));

    public int RevokeGroupGlobalPermission(int groupId, int permissionId) =>
        Execute("DELETE FROM group_global_permissions WHERE group_id=$groupId AND permission_id=$permId",
            ("$groupId", groupId), ("$permId", permissionId));

    public List<string> ListGroupGlobalPermissionKeys(int groupId) =>
        QueryList("""
            SELECT p.permission_key FROM group_global_permissions gg
            JOIN permissions p ON p.id = gg.permission_id WHERE gg.group_id=$groupId;
            """, r => S(r, "permission_key"), ("$groupId", groupId));

    public int AssignGroupWorkspaceRole(int groupId, string nodePath, int roleId, int? grantedBy) =>
        Execute("""
            INSERT OR IGNORE INTO group_workspace_roles (group_id, node_path, role_id, granted_by)
            VALUES ($groupId, $nodePath, $roleId, $grantedBy);
            """, ("$groupId", groupId), ("$nodePath", nodePath), ("$roleId", roleId), ("$grantedBy", grantedBy));

    public int RevokeGroupWorkspaceRole(int groupId, string nodePath, int roleId) =>
        Execute("DELETE FROM group_workspace_roles WHERE group_id=$groupId AND node_path=$nodePath AND role_id=$roleId",
            ("$groupId", groupId), ("$nodePath", nodePath), ("$roleId", roleId));

    /// <summary>Group role assignments across all nodes: (node_path, role_id) for the user's groups.</summary>
    public List<(string NodePath, int RoleId)> ListGroupWorkspaceRoleAssignments(int userId) =>
        QueryList("""
            SELECT DISTINCT gwr.node_path, gwr.role_id FROM group_workspace_roles gwr
            JOIN group_members gm ON gm.group_id = gwr.group_id
            JOIN groups g ON g.id = gwr.group_id
            JOIN workspace_roles wr ON wr.id = gwr.role_id
            WHERE gm.user_id=$userId AND g.is_active=1 AND wr.permissions_enabled=1;
            """, r => (S(r, "node_path"), I(r, "role_id")), ("$userId", userId));
}