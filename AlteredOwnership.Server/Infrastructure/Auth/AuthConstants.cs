namespace AlteredOwnership.Server.Infrastructure.Auth;

public static class AuthConstants
{
    public const string CookieScheme = "Cookie";
    public const string OidcScheme = "Oidc";
    public const string BearerScheme = "Bearer";

    // SPA-only via cookie, must carry write-collection scope. Used for sensitive
    // collection-level writes (Equinox collection import).
    public const string WritePolicy = "WriteCollection";
    // User-facing collection mutations (opening boosters, updating alt-art preferences):
    // SPA via cookie with write-collection (CSRF-protected), Bearer with write-collection,
    // or a configured confidential first-party client (`azp` in Keycloak:TrustedWriteClientIds)
    // carrying read-collection. Blocks third-party read-only read-collection Bearer clients.
    public const string MutatePolicy = "MutateCollection";
    public const string ReadPolicy = "ReadCollection";
    public const string AdminPolicy = "Admin";

    // Any authenticated cookie session, no scope required (me, logout, csrf).
    public const string SessionPolicy = "Session";

    public const string ReadScope = "read-collection";
    public const string WriteScope = "write-collection";

    public const string PublicReadCorsPolicy = "PublicReadApi";

    public static readonly string[] DefaultTrustedWriteClientIds = ["main-site"];

    public const string SilentLoginPropertyKey = ".silent";

    // Header the SPA echoes the antiforgery request token in.
    public const string CsrfHeaderName = "X-CSRF-TOKEN";
}
