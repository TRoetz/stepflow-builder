using System.Text;
using System.Text.Json.Nodes;

namespace StepFunctionsApp.Identity;

/// <summary>Identity returned by an external (Windshift) authentication.</summary>
public class ExternalIdentity
{
    public string Username { get; set; } = "";
    public string Email { get; set; } = "";
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public bool IsAdmin { get; set; }
}

/// <summary>
/// Result of Windshift's single introspection surface (POST /rest/api/v2/auth/introspect, IDENTITY-AND-AUTHORIZATION.md §3.3):
/// identity + agent/human linkage + effective permissions + memberships for one Windshift-issued bearer token
/// (a Windshift PAT or an OAuth-minted crw_ token), in a single round-trip.
/// </summary>
public class WindshiftTokenIntrospection
{
    public bool Valid { get; set; }
    /// <summary>The token's own user — an agent user for OAuth crw_ tokens (Windshift binds those per client+user).</summary>
    public long? UserId { get; set; }
    public string? Username { get; set; }
    public string? Email { get; set; }
    public bool IsAgent { get; set; }
    /// <summary>The human behind an agent caller (recovered by Windshift's oauth_refresh_tokens join — spec §7 audit attribution); null otherwise.</summary>
    public WindshiftHumanRef? OnBehalfOf { get; set; }
    /// <summary>Windshift's effective system.admin for the acting principal (agent users: the owner's).</summary>
    public bool HasSystemAdmin { get; set; }
    /// <summary>Effective global permission keys of the acting principal (fail-closed resolution at the master).</summary>
    public List<string> Permissions { get; set; } = new();
    /// <summary>Memberships of the acting human (agent callers: the owner's groups).</summary>
    public List<WindshiftGroupRef> Groups { get; set; } = new();
}

/// <summary>The human behind an agent (crw_) caller — downstream actor mapping uses this for audit attribution.</summary>
public class WindshiftHumanRef
{
    public long UserId { get; set; }
    public string Username { get; set; } = "";
    public string? Email { get; set; }
}

/// <summary>A Windshift group membership as asserted by introspection.</summary>
public class WindshiftGroupRef
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>
/// Pluggable identity provider. Standalone mode authenticates against the local store (no provider is used);
/// Windshift integration mode delegates credential validation to a Windshift instance that acts as the master.
/// </summary>
public interface IIdentityProvider
{
    /// <summary>True when this provider can authenticate (configured and enabled).</summary>
    bool IsConfigured { get; }

    /// <summary>Validates credentials against the external system; returns null when rejected or unreachable.</summary>
    Task<ExternalIdentity?> AuthenticateAsync(string usernameOrEmail, string password, CancellationToken ct = default);

    /// <summary>
    /// Resolves a Windshift-issued bearer token (PAT or OAuth crw_) via POST /rest/api/v2/auth/introspect,
    /// authenticated with the configured service PAT (identity:introspect scope); the token to resolve
    /// rides in the body. Fail closed: returns null when the master answers active:false, the response is
    /// unparseable, or the master is unreachable — never a partially-resolved identity.
    /// </summary>
    Task<WindshiftTokenIntrospection?> IntrospectTokenAsync(string bearerToken, CancellationToken ct = default);
}

/// <summary>Standalone mode: no external provider; authentication stays in the local store.</summary>
public sealed class StandaloneIdentityProvider : IIdentityProvider
{
    public bool IsConfigured => false;

    public Task<ExternalIdentity?> AuthenticateAsync(string usernameOrEmail, string password, CancellationToken ct = default)
        => Task.FromResult<ExternalIdentity?>(null);

    public Task<WindshiftTokenIntrospection?> IntrospectTokenAsync(string bearerToken, CancellationToken ct = default)
        => Task.FromResult<WindshiftTokenIntrospection?>(null);
}

/// <summary>
/// Windshift integration mode: validates credentials against Windshift (POST /api/auth/login) and reads the
/// authenticated profile (GET /api/auth/me), and resolves Windshift-issued bearer tokens (PAT / OAuth crw_)
/// via POST /rest/api/v2/auth/introspect (service PAT, token in body). Windshift remains the identity master; StepFlow provisions a local
/// shadow user from the returned profile so its grants, groups, and roles can hang off that record.
/// </summary>
public sealed class WindshiftIdentityProvider : IIdentityProvider
{
    private readonly IdentityOptions _options;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<WindshiftIdentityProvider> _logger;

    public bool IsConfigured =>
        _options.IsIntegrationMode && !string.IsNullOrWhiteSpace(_options.Windshift.BaseUrl);

    public WindshiftIdentityProvider(
        IdentityOptions options, IHttpClientFactory httpFactory, ILogger<WindshiftIdentityProvider> logger)
    {
        _options = options;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    public async Task<ExternalIdentity?> AuthenticateAsync(
        string usernameOrEmail, string password, CancellationToken ct = default)
    {
        if (!IsConfigured) return null;

        var baseUrl = _options.Windshift.BaseUrl.TrimEnd('/');
        var timeout = TimeSpan.FromSeconds(_options.Windshift.TimeoutSeconds <= 0 ? 30 : _options.Windshift.TimeoutSeconds);

        try
        {
            using var http = _httpFactory.CreateClient();
            http.Timeout = timeout;

            // 1) Validate credentials. Windshift sets a session cookie on success.
            var loginBody = new JsonObject
            {
                ["email_or_username"] = usernameOrEmail,
                ["password"] = password,
                ["remember_me"] = false,
            };
            using var loginReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/auth/login")
            {
                Content = new StringContent(loginBody.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            using var loginResp = await http.SendAsync(loginReq, ct);
            if (!loginResp.IsSuccessStatusCode)
            {
                _logger.LogDebug("Windshift login rejected for '{User}': HTTP {Status}",
                    usernameOrEmail, (int)loginResp.StatusCode);
                return null;
            }

            var cookiePair = ExtractCookiePair(loginResp);
            var loginText = await loginResp.Content.ReadAsStringAsync(ct);

            // 2) Read the authenticated profile: prefer /auth/me, fall back to the login body, then the identifier.
            var profile = await TryGetProfileAsync(http, $"{baseUrl}/api/auth/me", cookiePair, ct)
                          ?? ParseJson(loginText)?["user"] as JsonNode
                          ?? ParseJson(loginText);

            if (profile != null)
            {
                var user = profile["user"] as JsonNode ?? profile;
                return new ExternalIdentity
                {
                    Username = GetString(user, "username") ?? usernameOrEmail,
                    Email = GetString(user, "email") ?? "",
                    FirstName = GetString(user, "first_name") ?? GetString(user, "firstName"),
                    LastName = GetString(user, "last_name") ?? GetString(user, "lastName"),
                    IsAdmin = GetBool(user, "is_admin") ?? GetBool(user, "isAdmin")
                              ?? GetBool(user, "is_system_admin") ?? GetBool(user, "isSystemAdmin")
                              ?? false,
                };
            }

            // Login succeeded but no profile body was returned: provision from the submitted identifier.
            _logger.LogInformation(
                "Windshift login succeeded for '{User}' but no profile was returned; provisioning from identifier",
                usernameOrEmail);
            return new ExternalIdentity { Username = usernameOrEmail, Email = "", IsAdmin = false };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            _logger.LogWarning(ex, "Windshift identity master unreachable; denying login for '{User}'", usernameOrEmail);
            return null;
        }
    }

    /// <summary>
    /// Resolves a Windshift-issued bearer token (PAT or OAuth crw_) via POST /rest/api/v2/auth/introspect — the
    /// single introspection surface recommended in IDENTITY-AND-AUTHORIZATION.md §3.3, authenticated with the
    /// service PAT. Fail closed: active:false, unparseable response, or unreachable master all yield null.
    /// </summary>
    public async Task<WindshiftTokenIntrospection?> IntrospectTokenAsync(string bearerToken, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(bearerToken)) return null;

        // The bearer mount gates the route by scope: the caller authenticates with its own service
        // PAT (identity:introspect); the token being resolved rides in the body (RFC 7662 style).
        var serviceToken = _options.Windshift.ServiceToken;
        if (string.IsNullOrWhiteSpace(serviceToken))
        {
            _logger.LogWarning("Windshift introspection enabled without Identity:Windshift:ServiceToken; denying bearer");
            return null;
        }

        var baseUrl = _options.Windshift.BaseUrl.TrimEnd('/');
        var timeout = TimeSpan.FromSeconds(_options.Windshift.TimeoutSeconds <= 0 ? 30 : _options.Windshift.TimeoutSeconds);

        try
        {
            using var http = _httpFactory.CreateClient();
            http.Timeout = timeout;
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/rest/api/v2/auth/introspect");
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {serviceToken}");
            req.Content = new StringContent(
                new JsonObject { ["token"] = bearerToken }.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogDebug("Windshift introspection returned HTTP {Status}; treating bearer as invalid",
                    (int)resp.StatusCode);
                return null;
            }

            var json = ParseJson(await resp.Content.ReadAsStringAsync(ct));
            var data = json?["data"] as JsonNode;
            if (data == null || GetBool(data, "active") != true) return null; // active:false → unauthenticated

            var username = GetString(data, "username");
            if (string.IsNullOrWhiteSpace(username)) return null; // no identity to map

            var result = new WindshiftTokenIntrospection
            {
                Valid = true,
                UserId = GetLong(data, "user_id"),
                Username = username,
                Email = GetString(data, "email") ?? "",
                IsAgent = GetBool(data, "is_agent") ?? false,
                HasSystemAdmin = GetBool(data, "has_system_admin") ?? false,
            };

            if (data["permissions"] is JsonArray permissions)
                foreach (var item in permissions)
                {
                    string? key = null;
                    try { key = item?.GetValue<string>(); } catch { /* non-string entry — skip */ }
                    if (!string.IsNullOrWhiteSpace(key)) result.Permissions.Add(key!);
                }

            if (data["groups"] is JsonArray groups)
                foreach (var item in groups)
                {
                    var name = item == null ? null : GetString(item, "name");
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    result.Groups.Add(new WindshiftGroupRef { Id = GetLong(item!, "id") ?? 0, Name = name! });
                }

            if (data["on_behalf_of"] is JsonNode behalf)
                result.OnBehalfOf = new WindshiftHumanRef
                {
                    UserId = GetLong(behalf, "user_id") ?? 0,
                    Username = GetString(behalf, "username") ?? "",
                    Email = GetString(behalf, "email"),
                };

            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            _logger.LogWarning(ex, "Windshift introspection failed; treating bearer as unauthenticated");
            return null;
        }
    }

    private static long? GetLong(JsonNode node, string key)
    {
        var v = node[key];
        if (v == null) return null;
        try { return v.GetValue<long>(); } catch { return null; }
    }

    private async Task<JsonNode?> TryGetProfileAsync(HttpClient http, string url, string? cookie, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(cookie)) req.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            return ParseJson(await resp.Content.ReadAsStringAsync(ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug(ex, "Windshift /auth/me probe failed");
            return null;
        }
    }

    private static string? ExtractCookiePair(HttpResponseMessage resp)
    {
        if (!resp.Headers.TryGetValues("Set-Cookie", out var cookies)) return null;
        // Forward only the name=value pair (strip path/domain/expiry attributes).
        var first = cookies.FirstOrDefault();
        return first == null ? null : first.Split(';')[0];
    }

    private static JsonNode? ParseJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonNode.Parse(text); } catch (System.Text.Json.JsonException) { return null; }
    }

    private static string? GetString(JsonNode node, string key)
    {
        try { return node[key]?.GetValue<string>(); } catch { return null; }
    }

    private static bool? GetBool(JsonNode node, string key)
    {
        var v = node[key];
        if (v == null) return null;
        try { return v.GetValue<bool>(); } catch { return null; }
    }
}