namespace AlteredOwnership.Server.Infrastructure.Auth;

public class KeycloakOptions
{
    public const string SectionName = "Keycloak";

    // Used by both bearer JWT validation (resource server side) and OIDC code flow.
    public string Authority { get; set; } = "";

    // Confidential OIDC client used by the SPA's server-side login (e.g. ownership-frontend).
    public string ClientId { get; set; } = "";

    public string ClientSecret { get; set; } = "";

    // 8h sliding session by default. Bumped to 15j when ?remember=true on /api/auth/login.
    public TimeSpan SessionIdleTimeout { get; set; } = TimeSpan.FromHours(8);
    public TimeSpan RememberMeAbsoluteTimeout { get; set; } = TimeSpan.FromDays(15);

    // Confidential first-party Keycloak client IDs (`azp` claim) permitted to call
    // user-facing collection mutations (opening boosters, saving alt-art preferences)
    // via Bearer auth when carrying `read-collection` (e.g. alteredcore-website's
    // `main-site` BFF, which intentionally does not hold `write-collection` for full
    // collection imports). Any other Bearer client carrying only `read-collection` is
    // rejected with 403 unless explicitly granted `write-collection`.
    // Null falls back to AuthConstants.DefaultTrustedWriteClientIds (`["main-site"]`);
    // setting an explicit array (including `[""]`) overrides the default completely.
    public string[]? TrustedWriteClientIds { get; set; }
}
