using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace StepFunctionsApp.Identity;

/// <summary>
/// Resolves the authenticated principal from a session cookie, a local PAT bearer, or — in Windshift
/// integration mode — a Windshift-issued bearer token (PAT / OAuth crw_) resolved through Windshift's
/// introspection endpoint, and stashes it on HttpContext.Items so controllers and filters can authorize.
/// When Identity:Enforce is true, requests to protected routes without a valid principal get 401;
/// otherwise the principal is simply absent and the app's existing open behavior is preserved for current
/// consumers (the integration harness, existing tests). Fail closed: an unverifiable Windshift bearer
/// yields no principal.
/// </summary>
public class AuthMiddleware
{
    public const string ItemKey = "aism.principal";

    /// <summary>Route prefixes that never require an authenticated principal (bootstrap, health, self-authenticating surfaces).</summary>
    private static readonly string[] AnonymousPrefixes =
    {
        "/api/health",
        "/api/identity/setup",
        "/api/identity/auth/login",
        "/api/identity/auth/logout",
        "/api/dynamic/",
        "/mcp",
    };

    private readonly RequestDelegate _next;
    private readonly IdentityOptions _options;

    public AuthMiddleware(RequestDelegate next, IOptions<IdentityOptions> options)
    {
        _next = next;
        _options = options.Value;
    }

    public async Task Invoke(HttpContext context, IdentityService identity)
    {
        var sessionToken = context.Request.Cookies[_options.SessionCookieName];
        var bearer = GetBearer(context.Request);

        var principal = await identity.AuthenticateAsync(sessionToken, bearer, context.RequestAborted);
        if (principal != null) context.Items[ItemKey] = principal;

        if (_options.Enforce && principal == null && !IsAnonymous(context.Request.Path))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"error\":\"authentication required\"}");
            return;
        }

        await _next(context);
    }

    private static bool IsAnonymous(PathString path)
    {
        var p = path.Value ?? "";
        foreach (var prefix in AnonymousPrefixes)
            if (p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string? GetBearer(HttpRequest request)
    {
        var auth = request.Headers["Authorization"].FirstOrDefault();
        return auth != null && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? auth.Substring(7).Trim()
            : null;
    }
}

/// <summary>Convenience accessor for the principal the <see cref="AuthMiddleware"/> resolved.</summary>
public static class IdentityHttpContextExtensions
{
    public static AuthenticatedPrincipal? GetIdentityPrincipal(this HttpContext context) =>
        context.Items[AuthMiddleware.ItemKey] as AuthenticatedPrincipal;
}

/// <summary>Requires the caller to hold a permission — global, or workspace-scoped when nodePath is given.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public class RequirePermissionAttribute : TypeFilterAttribute
{
    public RequirePermissionAttribute(string permission, string? nodePath = null)
        : base(typeof(RequirePermissionFilter))
    {
        Arguments = new object[] { permission, nodePath };
    }
}

public class RequirePermissionFilter : IAuthorizationFilter
{
    private readonly string _permission;
    private readonly string? _nodePath;

    public RequirePermissionFilter(string permission, string? nodePath = null)
    {
        _permission = permission;
        _nodePath = nodePath;
    }

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var principal = context.HttpContext.GetIdentityPrincipal();
        if (principal == null) { context.Result = new UnauthorizedResult(); return; }
        var allowed = _nodePath == null
            ? principal.HasGlobalPermission(_permission)
            : principal.HasWorkspacePermission(_nodePath, _permission);
        if (!allowed) context.Result = new ForbidResult();
    }
}

/// <summary>Maps identity validation failures to clean JSON errors (400 for bad input, 403 for permission denials).</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public class IdentityExceptionFilterAttribute : Attribute, IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        switch (context.Exception)
        {
            case InvalidOperationException ioe:
                context.Result = new BadRequestObjectResult(new { error = ioe.Message });
                context.ExceptionHandled = true;
                break;
            case UnauthorizedAccessException uae:
                context.Result = new ObjectResult(new { error = uae.Message }) { StatusCode = StatusCodes.Status403Forbidden };
                context.ExceptionHandled = true;
                break;
        }
    }
}