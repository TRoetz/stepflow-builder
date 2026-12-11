namespace StepFunctionsApp.Identity;

/// <summary>
/// Configuration for the identity &amp; authorization subsystem (appsettings section "Identity").
/// Ports Windshift's account/authorization model into StepFlow — see IDENTITY-AND-AUTHORIZATION.md.
/// Two modes: "standalone" runs a local copy of the model; "windshift" makes Windshift the master
/// and turns this service into a relying party that validates credentials against Windshift.
/// </summary>
public class IdentityOptions
{
    public const string SectionName = "Identity";

    /// <summary>"standalone" (local copy of the Windshift model) or "windshift" (Windshift is the master).</summary>
    public string Mode { get; set; } = "standalone";

    /// <summary>SQLite file holding the local account/permission model (standalone mode).</summary>
    public string DatabasePath { get; set; } = "identity.db";

    /// <summary>
    /// When true, protected endpoints require an authenticated principal. Default false preserves the
    /// existing open behavior so current consumers (the integration harness, existing tests) keep working;
    /// the middleware still resolves a principal from credentials when present so CanAct can use it.
    /// </summary>
    public bool Enforce { get; set; }

    /// <summary>HttpOnly cookie that carries the session token.</summary>
    public string SessionCookieName { get; set; } = "stepflow_session";

    /// <summary>Session lifetime in hours.</summary>
    public int SessionLifetimeHours { get; set; } = 24;

    /// <summary>Prefix for issued PATs. Plaintext is returned once at creation; only a SHA-256 hash is stored.</summary>
    public string TokenPrefix { get; set; } = "sfp_";

    /// <summary>Default PAT expiry in days for non-admin tokens when the caller omits expires_on (mirrors Windshift).</summary>
    public int DefaultTokenExpiryDays { get; set; } = 90;

    /// <summary>Windshift integration settings (used when Mode = "windshift").</summary>
    public WindshiftIntegrationOptions Windshift { get; set; } = new();

    public bool IsIntegrationMode => string.Equals(Mode, "windshift", StringComparison.OrdinalIgnoreCase);

    public class WindshiftIntegrationOptions
    {
        /// <summary>Base URL of the Windshift instance that acts as the identity master.</summary>
        public string BaseUrl { get; set; } = "http://localhost:8085";

        /// <summary>Per-call timeout for introspection requests.</summary>
        public int TimeoutSeconds { get; set; } = 30;

        /// <summary>TTL (seconds) for cached Windshift bearer resolutions, keyed by token hash (mirrors AWP's resolver).</summary>
        public int CacheSeconds { get; set; } = 60;

        /// <summary>StepFlow's service PAT (agent user carrying identity:introspect) used to authenticate
        /// introspection calls; the token to resolve rides in the body. Introspection fails closed without it.</summary>
        public string? ServiceToken { get; set; }
    }
}