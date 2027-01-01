using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace AlteredOwnership.Server.Infrastructure.Auth;

public static class AuthExtensions
{
    public static IServiceCollection AddOwnershipAuth(this IServiceCollection services, IConfiguration configuration, IWebHostEnvironment env)
    {
        services.AddOptions<KeycloakOptions>()
            .Bind(configuration.GetSection(KeycloakOptions.SectionName))
            .ValidateDataAnnotations();

        var options = configuration.GetSection(KeycloakOptions.SectionName).Get<KeycloakOptions>()
            ?? throw new InvalidOperationException("Missing 'Keycloak' configuration section.");

        services.AddSingleton<ITicketStore, RedisTicketStore>();

        services
            .AddAuthentication(o =>
            {
                o.DefaultScheme = AuthConstants.CookieScheme;
                o.DefaultChallengeScheme = AuthConstants.OidcScheme;
            })
            .AddCookie(AuthConstants.CookieScheme, c =>
            {
                c.Cookie.Name = "ao.sid";
                c.Cookie.HttpOnly = true;
                c.Cookie.SameSite = SameSiteMode.Lax;
                c.Cookie.SecurePolicy = env.IsDevelopment()
                    ? CookieSecurePolicy.SameAsRequest
                    : CookieSecurePolicy.Always;
                c.SlidingExpiration = true;
                c.ExpireTimeSpan = options.SessionIdleTimeout;
                c.LoginPath = "/api/auth/login";
                c.LogoutPath = "/api/auth/logout";

                // Endpoints in /api/* return 401/403 instead of redirecting to login.
                c.Events.OnRedirectToLogin = ctx =>
                {
                    if (ctx.Request.Path.StartsWithSegments("/api"))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return Task.CompletedTask;
                    }
                    ctx.Response.Redirect(ctx.RedirectUri);
                    return Task.CompletedTask;
                };
                c.Events.OnRedirectToAccessDenied = ctx =>
                {
                    if (ctx.Request.Path.StartsWithSegments("/api"))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return Task.CompletedTask;
                    }
                    ctx.Response.Redirect(ctx.RedirectUri);
                    return Task.CompletedTask;
                };
            })
            .AddOpenIdConnect(AuthConstants.OidcScheme, o =>
            {
                o.Authority = options.Authority;
                o.ClientId = options.ClientId;
                o.ClientSecret = options.ClientSecret;
                o.ResponseType = OpenIdConnectResponseType.Code;
                o.UsePkce = true;
                o.SaveTokens = true;
                o.GetClaimsFromUserInfoEndpoint = true;
                o.MapInboundClaims = false;
                o.RequireHttpsMetadata = !env.IsDevelopment();
                o.CallbackPath = "/api/auth/callback";
                o.SignedOutCallbackPath = "/api/auth/signout-callback";

                if (env.IsDevelopment())
                {
                    // Over plain HTTP (local dev), the OIDC correlation/nonce cookies
                    // default to SameSite=None, which browsers reject unless Secure —
                    // so they're never stored and the callback fails with
                    // "Correlation failed". Lax is stored over HTTP and is still sent
                    // on the top-level GET redirect back from Keycloak (code flow uses
                    // the query response mode), so the round-trip works. Prod stays on
                    // the secure defaults (HTTPS edge via Traefik).
                    o.CorrelationCookie.SameSite = SameSiteMode.Lax;
                    o.CorrelationCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                    o.NonceCookie.SameSite = SameSiteMode.Lax;
                    o.NonceCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                }

                o.Scope.Clear();
                o.Scope.Add("openid");
                o.Scope.Add("profile");
                o.Scope.Add("email");
                o.Scope.Add(AuthConstants.ReadScope);
                o.Scope.Add(AuthConstants.WriteScope);

                o.TokenValidationParameters.NameClaimType = "pseudo";
                o.TokenValidationParameters.RoleClaimType = "roles";

                // Keycloak emits the account language as a `locale` claim (profile scope).
                // It only reaches us through the userinfo endpoint, so map it explicitly
                // onto the cookie identity — /me returns it and the SPA picks the UI
                // language from it.
                o.ClaimActions.MapUniqueJsonKey("locale", "locale");

                // Keycloak puts `scope` only in the access_token, not the id_token.
                // Project it onto the cookie identity so scope-based policies work.
                o.Events.OnTokenValidated = ctx =>
                {
                    var accessToken = ctx.TokenEndpointResponse?.AccessToken;
                    if (!string.IsNullOrEmpty(accessToken)
                        && ctx.Principal?.Identity is ClaimsIdentity identity)
                    {
                        var jwt = new JsonWebTokenHandler().ReadJsonWebToken(accessToken);
                        foreach (var claim in jwt.Claims.Where(c => c.Type == "scope"))
                            identity.AddClaim(new Claim(claim.Type, claim.Value));
                    }
                    return Task.CompletedTask;
                };

                // Silent login: forward prompt=none to Keycloak when the SPA asks for it.
                o.Events.OnRedirectToIdentityProvider = ctx =>
                {
                    if (ctx.Properties.Items.ContainsKey(AuthConstants.SilentLoginPropertyKey))
                        ctx.ProtocolMessage.Prompt = "none";
                    return Task.CompletedTask;
                };

                // Silent login failures (login_required / interaction_required) are not
                // errors: the user simply has no SSO session. Swallow them and redirect
                // back to where the SPA wanted to go so it can render the login button.
                o.Events.OnRemoteFailure = ctx =>
                {
                    var msg = ctx.Failure?.Message ?? "";
                    var isSilentRejection =
                        msg.Contains("login_required", StringComparison.Ordinal)
                        || msg.Contains("interaction_required", StringComparison.Ordinal)
                        || msg.Contains("consent_required", StringComparison.Ordinal)
                        || msg.Contains("account_selection_required", StringComparison.Ordinal);

                    if (isSilentRejection)
                    {
                        var returnUrl = ctx.Properties?.RedirectUri is { Length: > 0 } r ? r : "/";
                        ctx.Response.Redirect(returnUrl);
                        ctx.HandleResponse();
                    }
                    return Task.CompletedTask;
                };
            })
            .AddJwtBearer(AuthConstants.BearerScheme, o =>
            {
                o.Authority = options.Authority;
                o.RequireHttpsMetadata = !env.IsDevelopment();
                o.MapInboundClaims = false;
                o.TokenValidationParameters.AuthenticationType = AuthConstants.BearerScheme;
                o.TokenValidationParameters.ValidateAudience = false;
                o.TokenValidationParameters.NameClaimType = "pseudo";
            });

        // Wire the Redis-backed ticket store via DI after the cookie handler is registered.
        services.AddOptions<CookieAuthenticationOptions>(AuthConstants.CookieScheme)
            .Configure<ITicketStore>((co, store) => co.SessionStore = store);

        var trustedWriteClients = (options.TrustedWriteClientIds ?? AuthConstants.DefaultTrustedWriteClientIds)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .ToHashSet(StringComparer.Ordinal);

        services.AddAuthorization(opt =>
        {
            // Strict: SPA-only via cookie, must carry write-collection scope.
            opt.AddPolicy(AuthConstants.WritePolicy, p => p
                .AddAuthenticationSchemes(AuthConstants.CookieScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(ctx => HasScope(ctx.User, AuthConstants.WriteScope)));

            // User-facing collection mutations (opening boosters, updating alt-art preferences):
            // requires `write-collection` (Cookie SPA or write-enabled Bearer), OR a validated
            // Bearer token from a configured trusted first-party client (`azp`, e.g. main-site
            // BFF) carrying `read-collection`. Blocks third-party read-collection Bearer clients.
            opt.AddPolicy(AuthConstants.MutatePolicy, p => p
                .AddAuthenticationSchemes(AuthConstants.CookieScheme, AuthConstants.BearerScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(ctx => CanMutateCollection(ctx.User, trustedWriteClients)));

            // Lax: SPA via cookie OR third party with read-collection scope.
            opt.AddPolicy(AuthConstants.ReadPolicy, p => p
                .AddAuthenticationSchemes(AuthConstants.CookieScheme, AuthConstants.BearerScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(ctx => HasScope(ctx.User, AuthConstants.ReadScope)));

            // Any logged-in SPA session via cookie; no scope. Used by session-bound
            // endpoints (me, logout, csrf) that just need an authenticated user.
            opt.AddPolicy(AuthConstants.SessionPolicy, p => p
                .AddAuthenticationSchemes(AuthConstants.CookieScheme)
                .RequireAuthenticatedUser());

            // SPA-only via cookie; requires the caller's local Users.Role to be Admin
            // (checked by AdminAuthorizationHandler, since the role isn't a claim).
            opt.AddPolicy(AuthConstants.AdminPolicy, p => p
                .AddAuthenticationSchemes(AuthConstants.CookieScheme)
                .RequireAuthenticatedUser()
                .AddRequirements(new AdminRequirement()));
        });

        return services;
    }

    public static bool CanMutateCollection(ClaimsPrincipal user, IReadOnlySet<string> trustedWriteClients)
    {
        // With a cookie and a Bearer token in one request, the Bearer's `sub` is the user acted on
        // (CurrentUserAccessor): the cookie's scopes must not authorize writes for that user.
        var bearer = user.Identities.Where(i => i.IsAuthenticated && i.AuthenticationType == AuthConstants.BearerScheme).ToList();
        if (bearer.Count > 0 ? bearer.Any(i => HasScope(i, AuthConstants.WriteScope)) : HasScope(user, AuthConstants.WriteScope))
            return true;

        if (trustedWriteClients.Count == 0)
            return false;

        // Only trust `azp` from a validated JWT Bearer identity (never a cookie identity),
        // and require `read-collection` on that same Bearer identity.
        return user.Identities.Any(identity =>
            identity.IsAuthenticated
            && string.Equals(identity.AuthenticationType, AuthConstants.BearerScheme, StringComparison.Ordinal)
            && identity.FindFirst("azp")?.Value is { Length: > 0 } azp
            && trustedWriteClients.Contains(azp)
            && HasScope(identity, AuthConstants.ReadScope));
    }

    internal static bool HasScope(ClaimsPrincipal user, string scope) =>
        user.Identities.Any(i => i.IsAuthenticated && HasScope(i, scope));

    private static bool HasScope(ClaimsIdentity identity, string scope) =>
        identity.FindAll("scope")
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Contains(scope);
}
