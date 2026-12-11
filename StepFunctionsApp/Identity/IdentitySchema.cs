using Microsoft.Data.Sqlite;

namespace StepFunctionsApp.Identity;

/// <summary>
/// Idempotent schema + seed for the ported identity model. Adapted from Windshift's
/// internal/database/schema/{users,permissions}.sql: the same 16 tables, the same scoped-permission
/// and role-mediated semantics, and the agent-user class. Two adaptations for StepFlow:
///   • workspace scoping uses node_path TEXT (StepFlow workspaces are a file-based tree) instead of
///     Windshift's integer workspace_id FK;
///   • the permission catalog is a curated, StepFlow-relevant subset (Windshift's module-specific keys
///     such as p3m/srm/sms are not ported because those modules don't exist here). The mechanism —
///     scoped keys, role indirection, group-fed grants, fail-closed resolution — is copied verbatim.
/// SCIM/LDAP/OAuth/erasure columns are omitted (those sync/privacy surfaces aren't part of this port);
/// the agent-user immutability triggers are kept so machine identities stay safe.
/// </summary>
public static class IdentitySchema
{
    private const string SchemaDdl = """
        CREATE TABLE IF NOT EXISTS users (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          email TEXT UNIQUE NOT NULL,
          username TEXT UNIQUE NOT NULL,
          first_name TEXT NOT NULL DEFAULT '',
          last_name TEXT NOT NULL DEFAULT '',
          is_active BOOLEAN DEFAULT 1,
          avatar_url TEXT,
          password_hash TEXT,
          requires_password_reset BOOLEAN DEFAULT 0,
          timezone TEXT,
          language TEXT DEFAULT 'en',
          is_agent BOOLEAN DEFAULT 0,
          agent_owner_user_id INTEGER REFERENCES users(id) ON DELETE CASCADE,
          created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
          updated_at DATETIME DEFAULT CURRENT_TIMESTAMP,
          CHECK (agent_owner_user_id IS NULL OR is_agent = 1)
        );
        CREATE INDEX IF NOT EXISTS idx_users_email ON users(email);
        CREATE INDEX IF NOT EXISTS idx_users_username ON users(username);
        CREATE INDEX IF NOT EXISTS idx_users_is_agent ON users(is_agent);
        CREATE INDEX IF NOT EXISTS idx_users_agent_owner ON users(agent_owner_user_id) WHERE agent_owner_user_id IS NOT NULL;

        -- is_agent is immutable once set: toggling would let an admin flip a human into an agent
        -- (or vice versa) and mint tokens under a different identity class.
        CREATE TRIGGER IF NOT EXISTS users_is_agent_immutable
        BEFORE UPDATE OF is_agent ON users FOR EACH ROW
        WHEN IFNULL(NEW.is_agent,0) IS NOT IFNULL(OLD.is_agent,0)
        BEGIN SELECT RAISE(ABORT, 'is_agent is immutable'); END;

        -- agent ownership is immutable: flipping it would silently transfer inherited permissions.
        CREATE TRIGGER IF NOT EXISTS users_agent_owner_immutable
        BEFORE UPDATE OF agent_owner_user_id ON users FOR EACH ROW
        WHEN NEW.agent_owner_user_id IS NOT OLD.agent_owner_user_id
        BEGIN SELECT RAISE(ABORT, 'agent_owner_user_id is immutable'); END;

        CREATE TABLE IF NOT EXISTS user_credentials (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
          credential_type TEXT NOT NULL,
          credential_name TEXT NOT NULL,
          credential_data TEXT NOT NULL,
          public_key_fingerprint TEXT,
          is_active BOOLEAN DEFAULT 1,
          created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
          updated_at DATETIME DEFAULT CURRENT_TIMESTAMP,
          last_used_at DATETIME
        );
        CREATE INDEX IF NOT EXISTS idx_user_credentials_user_id ON user_credentials(user_id);

        CREATE TABLE IF NOT EXISTS user_sessions (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
          session_token TEXT UNIQUE NOT NULL,
          expires_at DATETIME NOT NULL,
          ip_address TEXT,
          user_agent TEXT,
          is_active BOOLEAN DEFAULT 1,
          created_at DATETIME DEFAULT CURRENT_TIMESTAMP
        );
        CREATE INDEX IF NOT EXISTS idx_user_sessions_user_id ON user_sessions(user_id);
        CREATE INDEX IF NOT EXISTS idx_user_sessions_token ON user_sessions(session_token);
        CREATE INDEX IF NOT EXISTS idx_user_sessions_expires ON user_sessions(expires_at);

        CREATE TABLE IF NOT EXISTS user_invitations (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
          token TEXT UNIQUE NOT NULL,
          expires_at DATETIME NOT NULL,
          used_at DATETIME,
          created_at DATETIME DEFAULT CURRENT_TIMESTAMP
        );
        CREATE INDEX IF NOT EXISTS idx_user_invitations_token ON user_invitations(token);

        CREATE TABLE IF NOT EXISTS permissions (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          permission_key TEXT UNIQUE NOT NULL,
          permission_name TEXT NOT NULL,
          description TEXT,
          scope TEXT NOT NULL CHECK (scope IN ('global','workspace')),
          is_system BOOLEAN DEFAULT 0,
          created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
          updated_at DATETIME DEFAULT CURRENT_TIMESTAMP
        );
        CREATE INDEX IF NOT EXISTS idx_permissions_key ON permissions(permission_key);
        CREATE INDEX IF NOT EXISTS idx_permissions_scope ON permissions(scope);

        CREATE TABLE IF NOT EXISTS user_global_permissions (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
          permission_id INTEGER NOT NULL REFERENCES permissions(id) ON DELETE CASCADE,
          granted_by INTEGER REFERENCES users(id) ON DELETE SET NULL,
          granted_at DATETIME DEFAULT CURRENT_TIMESTAMP,
          UNIQUE(user_id, permission_id)
        );
        CREATE INDEX IF NOT EXISTS idx_ugp_user_id ON user_global_permissions(user_id);

        -- Workspace roles. Custom roles default to label-only (permissions_enabled = 0).
        CREATE TABLE IF NOT EXISTS workspace_roles (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          builtin_key TEXT,
          name TEXT NOT NULL UNIQUE,
          description TEXT,
          is_system BOOLEAN DEFAULT 0,
          display_order INTEGER DEFAULT 0,
          permissions_enabled BOOLEAN DEFAULT 1,
          created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
          updated_at DATETIME DEFAULT CURRENT_TIMESTAMP
        );
        CREATE UNIQUE INDEX IF NOT EXISTS uq_workspace_roles_builtin_key ON workspace_roles(builtin_key) WHERE builtin_key IS NOT NULL;

        CREATE TABLE IF NOT EXISTS role_permissions (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          role_id INTEGER NOT NULL REFERENCES workspace_roles(id) ON DELETE CASCADE,
          permission_id INTEGER NOT NULL REFERENCES permissions(id) ON DELETE CASCADE,
          UNIQUE(role_id, permission_id)
        );
        CREATE INDEX IF NOT EXISTS idx_role_permissions_role_id ON role_permissions(role_id);

        -- User → role on a workspace node (node_path replaces Windshift's workspace_id FK).
        CREATE TABLE IF NOT EXISTS user_workspace_roles (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
          node_path TEXT NOT NULL,
          role_id INTEGER NOT NULL REFERENCES workspace_roles(id) ON DELETE CASCADE,
          granted_by INTEGER REFERENCES users(id) ON DELETE SET NULL,
          granted_at DATETIME DEFAULT CURRENT_TIMESTAMP,
          UNIQUE(user_id, node_path, role_id)
        );
        CREATE INDEX IF NOT EXISTS idx_uwr_user_id ON user_workspace_roles(user_id);
        CREATE INDEX IF NOT EXISTS idx_uwr_node_path ON user_workspace_roles(node_path);

        CREATE TABLE IF NOT EXISTS groups (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          name TEXT NOT NULL,
          description TEXT,
          is_system_group BOOLEAN DEFAULT 0,
          is_active BOOLEAN DEFAULT 1,
          created_by INTEGER REFERENCES users(id) ON DELETE SET NULL,
          created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
          updated_at DATETIME DEFAULT CURRENT_TIMESTAMP
        );
        CREATE INDEX IF NOT EXISTS idx_groups_name ON groups(name);
        CREATE INDEX IF NOT EXISTS idx_groups_is_active ON groups(is_active);

        CREATE TABLE IF NOT EXISTS group_members (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          group_id INTEGER NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
          user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
          added_by INTEGER REFERENCES users(id) ON DELETE SET NULL,
          added_at DATETIME DEFAULT CURRENT_TIMESTAMP,
          UNIQUE(group_id, user_id)
        );
        CREATE INDEX IF NOT EXISTS idx_group_members_group_id ON group_members(group_id);
        CREATE INDEX IF NOT EXISTS idx_group_members_user_id ON group_members(user_id);

        CREATE TABLE IF NOT EXISTS group_workspace_roles (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          group_id INTEGER NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
          node_path TEXT NOT NULL,
          role_id INTEGER NOT NULL REFERENCES workspace_roles(id) ON DELETE CASCADE,
          granted_by INTEGER REFERENCES users(id) ON DELETE SET NULL,
          granted_at DATETIME DEFAULT CURRENT_TIMESTAMP,
          UNIQUE(group_id, node_path, role_id)
        );
        CREATE INDEX IF NOT EXISTS idx_gwr_group_id ON group_workspace_roles(group_id);
        CREATE INDEX IF NOT EXISTS idx_gwr_node_path ON group_workspace_roles(node_path);

        CREATE TABLE IF NOT EXISTS group_global_permissions (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          group_id INTEGER NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
          permission_id INTEGER NOT NULL REFERENCES permissions(id) ON DELETE CASCADE,
          granted_by INTEGER REFERENCES users(id) ON DELETE SET NULL,
          granted_at DATETIME DEFAULT CURRENT_TIMESTAMP,
          UNIQUE(group_id, permission_id)
        );
        CREATE INDEX IF NOT EXISTS idx_ggp_group_id ON group_global_permissions(group_id);

        CREATE TABLE IF NOT EXISTS permission_sets (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          name TEXT NOT NULL,
          description TEXT,
          is_system BOOLEAN DEFAULT 0,
          created_by INTEGER REFERENCES users(id) ON DELETE SET NULL,
          created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
          updated_at DATETIME DEFAULT CURRENT_TIMESTAMP
        );

        CREATE TABLE IF NOT EXISTS permission_set_permissions (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          permission_set_id INTEGER NOT NULL REFERENCES permission_sets(id) ON DELETE CASCADE,
          permission_id INTEGER NOT NULL REFERENCES permissions(id) ON DELETE CASCADE,
          granted_by INTEGER REFERENCES users(id) ON DELETE SET NULL,
          granted_at DATETIME DEFAULT CURRENT_TIMESTAMP,
          UNIQUE(permission_set_id, permission_id)
        );

        CREATE TABLE IF NOT EXISTS api_tokens (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
          name TEXT NOT NULL,
          token_hash TEXT UNIQUE NOT NULL,
          token_prefix TEXT NOT NULL,
          permissions TEXT NOT NULL DEFAULT '[]',
          is_temporary BOOLEAN DEFAULT 0,
          expires_at DATETIME,
          last_used_at DATETIME,
          created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
          updated_at DATETIME DEFAULT CURRENT_TIMESTAMP
        );
        CREATE INDEX IF NOT EXISTS idx_api_tokens_user_id ON api_tokens(user_id);
        CREATE INDEX IF NOT EXISTS idx_api_tokens_hash ON api_tokens(token_hash);
        """;

    /// <summary>Creates all identity tables + indexes + triggers idempotently.</summary>
    public static void EnsureSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = SchemaDdl;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Seeds the permission catalog, the four built-in workspace roles, and their permission mappings.
    /// Idempotent (INSERT OR IGNORE) so it is safe to run on every startup.
    /// </summary>
    public static void Seed(SqliteConnection conn)
    {
        // Permission catalog — scoped keys. system.admin is the superuser global key.
        var catalog = new (string Key, string Name, string Scope, bool System)[]
        {
            ("system.admin", "System Administrator", "global", true),
            ("workspace.create", "Create Workspaces", "global", false),
            ("user.list", "List Users", "global", false),
            ("teams.manage", "Manage Teams", "global", false),
            ("workspace.admin", "Manage Workspace", "workspace", false),
            ("item.view", "View Workspace & Items", "workspace", false),
            ("item.create", "Create Items", "workspace", false),
            ("item.edit", "Edit Items", "workspace", false),
            ("item.delete", "Delete Items", "workspace", false),
            ("item.comment", "Add Comment", "workspace", false),
            ("comment.edit_others", "Edit Other Comments", "workspace", false),
        };
        foreach (var (key, name, scope, system) in catalog)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO permissions (permission_key, permission_name, scope, is_system)
                VALUES ($key, $name, $scope, $system);
                """;
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$scope", scope);
            cmd.Parameters.AddWithValue("$system", system ? 1 : 0);
            cmd.ExecuteNonQuery();
        }

        // Built-in workspace roles (mirrors Windshift's seeded roles).
        var roles = new (string BuiltinKey, string Name, string Description, int Order)[]
        {
            ("viewer", "Viewer", "Can view workspace content and participate in discussions", 1),
            ("editor", "Editor", "Can create and edit items within the workspace", 2),
            ("administrator", "Administrator", "Full workspace administration including permissions", 3),
            ("tester", "Tester", "Can view and create items, execute and manage tests", 4),
        };
        foreach (var (builtinKey, name, description, order) in roles)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO workspace_roles (builtin_key, name, description, is_system, display_order)
                VALUES ($builtinKey, $name, $description, 1, $order);
                """;
            cmd.Parameters.AddWithValue("$builtinKey", builtinKey);
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$description", description);
            cmd.Parameters.AddWithValue("$order", order);
            cmd.ExecuteNonQuery();
        }

        // Role → permission mappings (role semantics mirror Windshift's seeds).
        var rolePermissions = new (string Role, string[] Permissions)[]
        {
            ("Viewer", new[] { "item.view", "item.comment" }),
            ("Editor", new[] { "item.view", "item.create", "item.edit", "item.comment" }),
            ("Administrator", new[] { "workspace.admin", "item.view", "item.create", "item.edit", "item.delete", "item.comment", "comment.edit_others" }),
            ("Tester", new[] { "item.view", "item.create", "item.comment" }),
        };
        foreach (var (role, permissions) in rolePermissions)
        {
            foreach (var permissionKey in permissions)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT OR IGNORE INTO role_permissions (role_id, permission_id)
                    SELECT r.id, p.id FROM workspace_roles r
                    JOIN permissions p ON p.permission_key = $key
                    WHERE r.name = $role;
                    """;
                cmd.Parameters.AddWithValue("$key", permissionKey);
                cmd.Parameters.AddWithValue("$role", role);
                cmd.ExecuteNonQuery();
            }
        }
    }
}