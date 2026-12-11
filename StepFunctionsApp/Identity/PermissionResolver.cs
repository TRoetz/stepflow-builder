namespace StepFunctionsApp.Identity;

/// <summary>
/// Port of Windshift's permission resolution (internal/services/permission_cache.go): a user's effective
/// permissions merge three sources — direct grants, group-derived grants, and an "Everyone" fallback —
/// and the result is fail-closed (any resolution error yields an empty, deny-all principal). Workspace
/// access is role-mediated: roles are assigned directly to the user or to the user's groups on a node
/// path, and a role contributes its workspace-scoped permissions only when permissions_enabled.
/// </summary>
public class PermissionResolver
{
    private readonly IdentityStore _store;

    public PermissionResolver(IdentityStore store) => _store = store;

    /// <summary>The superuser global permission key (mirrors Windshift).</summary>
    public const string SystemAdminKey = "system.admin";

    /// <summary>Well-known group whose global permissions apply to every user without an explicit membership row.</summary>
    public const string EveryoneGroupName = "everyone";

    /// <summary>Resolves a user's effective principal. Fail-closed: errors produce an empty principal.</summary>
    public AuthenticatedPrincipal Resolve(User user) => Resolve(user, "session");

    public AuthenticatedPrincipal Resolve(User user, string authMethod)
    {
        try
        {
            var global = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in _store.ListGlobalPermissionKeys(user.Id)) global.Add(key);

            // Group-derived global permissions (active groups the user belongs to).
            var groupNames = _store.ListGroupNamesForUser(user.Id);
            foreach (var groupName in groupNames)
            {
                var group = _store.GetGroupByName(groupName);
                if (group == null) continue;
                foreach (var key in _store.ListGroupGlobalPermissionKeys(group.Id)) global.Add(key);
            }

            // "Everyone" fallback — implicit membership, global permissions only.
            var everyone = _store.GetGroupByName(EveryoneGroupName);
            if (everyone != null)
                foreach (var key in _store.ListGroupGlobalPermissionKeys(everyone.Id)) global.Add(key);

            // Workspace permissions: role-derived per node (direct user roles ∪ group roles).
            var workspace = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            void AddNode(string nodePath, int roleId)
            {
                if (!workspace.TryGetValue(nodePath, out var set))
                    workspace[nodePath] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var key in _store.GetRolePermissionKeys(roleId)) set.Add(key);
            }
            foreach (var (nodePath, roleId) in _store.ListUserRoleAssignments(user.Id)) AddNode(nodePath, roleId);
            foreach (var (nodePath, roleId) in _store.ListGroupWorkspaceRoleAssignments(user.Id)) AddNode(nodePath, roleId);

            return new AuthenticatedPrincipal
            {
                UserId = user.Id,
                Username = user.Username,
                Email = user.Email,
                IsAgent = user.IsAgent,
                AuthMethod = authMethod,
                IsSystemAdmin = global.Contains(SystemAdminKey),
                GlobalPermissions = global,
                WorkspacePermissions = workspace,
                Groups = groupNames,
            };
        }
        catch
        {
            // Fail-closed: a broken resolution must never widen access.
            return new AuthenticatedPrincipal
            {
                UserId = user.Id,
                Username = user.Username,
                Email = user.Email,
                IsAgent = user.IsAgent,
                AuthMethod = authMethod,
            };
        }
    }
}