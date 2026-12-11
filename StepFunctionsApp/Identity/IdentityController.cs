using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace StepFunctionsApp.Identity;

/// <summary>
/// REST surface for the ported identity model. Mirrors Windshift's account/authorization API shapes
/// (camelCase on the wire via the app's contract resolver) so existing Windshift clients port cleanly.
/// Every action except setup and login requires an authenticated principal; admin mutations additionally
/// require system.admin, enforced by IdentityService.EnsureAdmin (mapped to 403 by the exception filter).
/// </summary>
[ApiController]
[Route("api/identity")]
[IdentityExceptionFilter]
public class IdentityController : ControllerBase
{
    private readonly IdentityService _identity;
    private readonly IdentityOptions _options;

    public IdentityController(IdentityService identity, IdentityOptions options)
    {
        _identity = identity;
        _options = options;
    }

    private AuthenticatedPrincipal? Principal => HttpContext.GetIdentityPrincipal();

    private IActionResult NeedAuth() => Unauthorized(new { error = "authentication required" });

    // ── Setup ────────────────────────────────────────────────────────────────────────────────

    [HttpGet("setup/status")]
    public ActionResult<SetupStatusDto> SetupStatus() => _identity.GetSetupStatus();

    [HttpPost("setup/complete")]
    public ActionResult<UserDto> CompleteSetup([FromBody] CreateUserRequest req)
        => Ok(IdentityService.ToDto(_identity.CompleteSetup(req)));

    // ── Auth ─────────────────────────────────────────────────────────────────────────────────

    [HttpPost("auth/login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest req, CancellationToken ct)
    {
        var outcome = await _identity.LoginAsync(
            req, HttpContext.Connection.RemoteIpAddress?.ToString(),
            Request.Headers["User-Agent"].ToString(), ct);

        if (!outcome.Success || outcome.User == null)
            return Ok(new LoginResponse { Success = false, Message = outcome.Message });

        Response.Cookies.Append(_options.SessionCookieName, outcome.SessionToken!, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = Request.IsHttps,
            Path = "/",
            Expires = DateTimeOffset.UtcNow.AddHours(_options.SessionLifetimeHours),
        });
        return Ok(new LoginResponse { Success = true, User = IdentityService.ToDto(outcome.User) });
    }

    [HttpPost("auth/logout")]
    public IActionResult Logout()
    {
        _identity.Logout(Request.Cookies[_options.SessionCookieName]);
        Response.Cookies.Delete(_options.SessionCookieName, new CookieOptions { Path = "/" });
        return Ok(new { success = true });
    }

    [HttpGet("auth/me")]
    public IActionResult Me()
    {
        if (Principal is not { } p) return NeedAuth();
        return Ok(new
        {
            userId = p.UserId,
            username = p.Username,
            email = p.Email,
            isSystemAdmin = p.IsSystemAdmin,
            isAgent = p.IsAgent,
            authMethod = p.AuthMethod,
            groups = p.Groups,
            globalPermissions = p.GlobalPermissions.OrderBy(k => k).ToList(),
            workspacePermissions = p.WorkspacePermissions.ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(x => x).ToList()),
        });
    }

    // ── Users ────────────────────────────────────────────────────────────────────────────────

    [HttpGet("users")]
    public IActionResult ListUsers()
    {
        if (Principal == null) return NeedAuth();
        return Ok(_identity.ListUsers().Select(IdentityService.ToDto).ToList());
    }

    [HttpGet("users/{id:int}")]
    public IActionResult GetUser(int id)
    {
        if (Principal == null) return NeedAuth();
        return Ok(IdentityService.ToDto(_identity.GetUser(id)));
    }

    [HttpPost("users")]
    public IActionResult CreateUser([FromBody] CreateUserRequest req)
    {
        if (Principal is not { } p) return NeedAuth();
        return Ok(IdentityService.ToDto(_identity.CreateUser(req, p)));
    }

    [HttpPost("users/invite")]
    public IActionResult InviteUser([FromBody] CreateUserRequest req)
    {
        if (Principal == null) return NeedAuth();
        var (user, inviteToken) = _identity.InviteUser(req);
        return Ok(new { user = IdentityService.ToDto(user), inviteToken });
    }

    [HttpPatch("users/{id:int}/active")]
    public IActionResult SetActive(int id, [FromBody] SetActiveRequest req)
    {
        if (Principal == null) return NeedAuth();
        return Ok(IdentityService.ToDto(_identity.SetActive(id, req.Active)));
    }

    [HttpGet("users/{id:int}/groups")]
    public IActionResult ListUserGroups(int id)
    {
        if (Principal == null) return NeedAuth();
        return Ok(_identity.ListUserGroups(id));
    }

    [HttpGet("users/{id:int}/permissions")]
    public IActionResult GetUserPermissions(int id)
    {
        if (Principal == null) return NeedAuth();
        return Ok(_identity.GetUserPermissions(id));
    }

    [HttpPost("users/{id:int}/permissions")]
    public IActionResult GrantGlobalPermission(int id, [FromBody] GrantPermissionRequest req)
    {
        if (Principal is not { } p) return NeedAuth();
        _identity.GrantGlobalPermission(id, req.Permission, p);
        return Ok(new { success = true });
    }

    [HttpDelete("users/{id:int}/permissions/{key}")]
    public IActionResult RevokeGlobalPermission(int id, string key)
    {
        if (Principal is not { } p) return NeedAuth();
        _identity.RevokeGlobalPermission(id, key, p);
        return Ok(new { success = true });
    }

    [HttpPost("users/{id:int}/workspace-roles")]
    public IActionResult AssignWorkspaceRole(int id, [FromBody] AssignRoleRequest req)
    {
        if (Principal is not { } p) return NeedAuth();
        _identity.AssignWorkspaceRole(id, req.NodePath, req.Role, p);
        return Ok(new { success = true });
    }

    [HttpDelete("users/{id:int}/workspace-roles")]
    public IActionResult RevokeWorkspaceRole(int id, [FromQuery] string nodePath, [FromQuery] string role)
    {
        if (Principal is not { } p) return NeedAuth();
        _identity.RevokeWorkspaceRole(id, nodePath, role, p);
        return Ok(new { success = true });
    }

    // ── API tokens (PATs) ────────────────────────────────────────────────────────────────────

    [HttpGet("api-tokens")]
    public IActionResult ListTokens()
    {
        if (Principal is not { } p) return NeedAuth();
        return Ok(_identity.ListTokens(p.UserId).Select(IdentityService.ToDto).ToList());
    }

    [HttpPost("api-tokens")]
    public IActionResult CreateToken([FromBody] CreateApiTokenRequest req)
    {
        if (Principal is not { } p) return NeedAuth();
        return Ok(_identity.CreateToken(req, p));
    }

    [HttpDelete("api-tokens/{id:int}")]
    public IActionResult RevokeToken(int id)
    {
        if (Principal is not { } p) return NeedAuth();
        _identity.RevokeToken(id, p);
        return Ok(new { success = true });
    }

    [HttpGet("api-tokens/validate")]
    public IActionResult ValidateToken()
    {
        var session = Request.Cookies[_options.SessionCookieName];
        string? bearer = null;
        var auth = Request.Headers["Authorization"].FirstOrDefault();
        if (auth != null && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            bearer = auth.Substring(7).Trim();
        return Ok(_identity.Validate(session, bearer));
    }

    // ── Groups ───────────────────────────────────────────────────────────────────────────────

    [HttpGet("groups")]
    public IActionResult ListGroups()
    {
        if (Principal == null) return NeedAuth();
        return Ok(_identity.ListGroups().Select(ToGroupDto).ToList());
    }

    [HttpGet("groups/{id:int}")]
    public IActionResult GetGroup(int id)
    {
        if (Principal == null) return NeedAuth();
        return Ok(ToGroupDto(_identity.GetGroup(id)));
    }

    [HttpPost("groups")]
    public IActionResult CreateGroup([FromBody] CreateGroupRequest req)
    {
        if (Principal is not { } p) return NeedAuth();
        return Ok(ToGroupDto(_identity.CreateGroup(req.Name, req.Description, p)));
    }

    [HttpPut("groups/{id:int}")]
    public IActionResult UpdateGroup(int id, [FromBody] UpdateGroupRequest req)
    {
        if (Principal == null) return NeedAuth();
        return Ok(ToGroupDto(_identity.UpdateGroup(id, req.Name, req.Description, req.IsActive)));
    }

    [HttpDelete("groups/{id:int}")]
    public IActionResult DeleteGroup(int id)
    {
        if (Principal == null) return NeedAuth();
        _identity.DeleteGroup(id);
        return Ok(new { success = true });
    }

    [HttpGet("groups/{id:int}/members")]
    public IActionResult ListGroupMembers(int id)
    {
        if (Principal == null) return NeedAuth();
        return Ok(_identity.ListGroupMembers(id));
    }

    [HttpPost("groups/{id:int}/members")]
    public IActionResult AddGroupMember(int id, [FromBody] AddMemberRequest req)
    {
        if (Principal is not { } p) return NeedAuth();
        _identity.AddGroupMember(id, req.UserId, p);
        return Ok(new { success = true });
    }

    [HttpDelete("groups/{id:int}/members/{userId:int}")]
    public IActionResult RemoveGroupMember(int id, int userId)
    {
        if (Principal == null) return NeedAuth();
        _identity.RemoveGroupMember(id, userId);
        return Ok(new { success = true });
    }

    [HttpPost("groups/{id:int}/permissions")]
    public IActionResult GrantGroupGlobalPermission(int id, [FromBody] GrantPermissionRequest req)
    {
        if (Principal is not { } p) return NeedAuth();
        _identity.GrantGroupGlobalPermission(id, req.Permission, p);
        return Ok(new { success = true });
    }

    [HttpDelete("groups/{id:int}/permissions/{key}")]
    public IActionResult RevokeGroupGlobalPermission(int id, string key)
    {
        if (Principal is not { } p) return NeedAuth();
        _identity.RevokeGroupGlobalPermission(id, key, p);
        return Ok(new { success = true });
    }

    [HttpPost("groups/{id:int}/workspace-roles")]
    public IActionResult AssignGroupWorkspaceRole(int id, [FromBody] AssignRoleRequest req)
    {
        if (Principal is not { } p) return NeedAuth();
        _identity.AssignGroupWorkspaceRole(id, req.NodePath, req.Role, p);
        return Ok(new { success = true });
    }

    [HttpDelete("groups/{id:int}/workspace-roles")]
    public IActionResult RevokeGroupWorkspaceRole(int id, [FromQuery] string nodePath, [FromQuery] string role)
    {
        if (Principal is not { } p) return NeedAuth();
        _identity.RevokeGroupWorkspaceRole(id, nodePath, role, p);
        return Ok(new { success = true });
    }

    // ── Catalogs ─────────────────────────────────────────────────────────────────────────────

    [HttpGet("permissions")]
    public IActionResult ListPermissions()
    {
        if (Principal == null) return NeedAuth();
        return Ok(_identity.ListPermissions().Select(ToPermissionDto).ToList());
    }

    [HttpGet("roles")]
    public IActionResult ListRoles()
    {
        if (Principal == null) return NeedAuth();
        return Ok(_identity.ListRoles().Select(ToRoleDto).ToList());
    }

    // ── Mapping helpers ──────────────────────────────────────────────────────────────────────

    private static GroupDto ToGroupDto(Group g) => new()
    {
        Id = g.Id, Name = g.Name, Description = g.Description,
        IsSystemGroup = g.IsSystemGroup, IsActive = g.IsActive, CreatedAt = g.CreatedAt,
    };

    private static PermissionDto ToPermissionDto(Permission p) => new()
    {
        Id = p.Id, PermissionKey = p.PermissionKey, PermissionName = p.PermissionName,
        Description = p.Description, Scope = p.Scope, IsSystem = p.IsSystem,
    };

    private static RoleDto ToRoleDto(WorkspaceRole r) => new()
    {
        Id = r.Id, BuiltinKey = r.BuiltinKey, Name = r.Name, Description = r.Description,
        IsSystem = r.IsSystem, PermissionsEnabled = r.PermissionsEnabled,
    };
}

// ── Small request bodies ─────────────────────────────────────────────────────────────────────────

public class SetActiveRequest { public bool Active { get; set; } }
public class GrantPermissionRequest { public string Permission { get; set; } = ""; }
public class AssignRoleRequest { public string NodePath { get; set; } = ""; public string Role { get; set; } = ""; }
public class AddMemberRequest { public int UserId { get; set; } }
public class CreateGroupRequest { public string Name { get; set; } = ""; public string? Description { get; set; } }
public class UpdateGroupRequest { public string Name { get; set; } = ""; public string? Description { get; set; } public bool IsActive { get; set; } = true; }