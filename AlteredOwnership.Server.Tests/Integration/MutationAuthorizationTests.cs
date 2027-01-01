using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using AlteredOwnership.Server.Infrastructure.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AlteredOwnership.Server.Tests.Integration;

/// <summary>
/// Exercises the real authorization policies registered by <see cref="AuthExtensions.AddOwnershipAuth"/>
/// (Cookie vs Bearer scheme isolation, <c>read-collection</c> vs <c>write-collection</c> scope enforcement,
/// trusted first-party BFF <c>azp</c> allow-list, and CSRF on cookie mutations).
/// </summary>
public class MutationAuthorizationTests(MutationAuthorizationTests.RealPolicyApiFactory factory)
    : IClassFixture<MutationAuthorizationTests.RealPolicyApiFactory>
{
    private const string HeroDefault = "ALT_ALIZE_B_LY_02_C";
    private record CsrfDto(string Token);

    public sealed class RealPolicyApiFactory : OwnershipApiFactory
    {
        protected override bool BypassAuthorizationPolicies => false;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                // Replace only the Cookie and Bearer authentication handlers so tests can supply
                // deterministic scheme/scope/azp identities while running the REAL AuthorizationOptions
                // policies from AuthExtensions.AddOwnershipAuth unchanged.
                services.PostConfigure<AuthenticationOptions>(o =>
                {
                    if (o.SchemeMap.TryGetValue(AuthConstants.CookieScheme, out var cookie))
                        cookie.HandlerType = typeof(CookieSchemeTestHandler);
                    if (o.SchemeMap.TryGetValue(AuthConstants.BearerScheme, out var bearer))
                        bearer.HandlerType = typeof(BearerSchemeTestHandler);
                });
            });
        }
    }

    private static AuthenticateResult BuildIdentity(
        Microsoft.AspNetCore.Http.HttpRequest request,
        string expectedMode,
        string schemeName)
    {
        if (!request.Headers.TryGetValue("X-Test-Auth", out var mode)
            || !string.Equals(mode.ToString(), expectedMode, StringComparison.Ordinal))
        {
            return AuthenticateResult.NoResult();
        }

        var user = request.Headers.TryGetValue("X-Test-User", out var u) && !string.IsNullOrWhiteSpace(u)
            ? u.ToString()
            : "auth-matrix-user";

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user),
            new("sub", user),
        };

        if (request.Headers.TryGetValue("X-Test-Scope", out var scope) && !string.IsNullOrWhiteSpace(scope))
            claims.Add(new Claim("scope", scope.ToString()));

        if (request.Headers.TryGetValue("X-Test-Azp", out var azp) && !string.IsNullOrWhiteSpace(azp))
            claims.Add(new Claim("azp", azp.ToString()));

        var identity = new ClaimsIdentity(claims, schemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), schemeName));
    }

    private sealed class CookieSchemeTestHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            // A cookie session with the write scope, sent next to a Bearer token.
            if (Request.Headers.TryGetValue("X-Test-Cookie-User", out var user))
            {
                var identity = new ClaimsIdentity(
                    [new("sub", user.ToString()), new("scope", $"{AuthConstants.ReadScope} {AuthConstants.WriteScope}")],
                    AuthConstants.CookieScheme);
                return Task.FromResult(AuthenticateResult.Success(
                    new AuthenticationTicket(new ClaimsPrincipal(identity), AuthConstants.CookieScheme)));
            }
            return Task.FromResult(BuildIdentity(Request, "cookie", AuthConstants.CookieScheme));
        }
    }

    private sealed class BearerSchemeTestHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(BuildIdentity(Request, "bearer", AuthConstants.BearerScheme));
    }

    private readonly HttpClient _client = factory.CreateClient();

    private static HttpRequestMessage BearerRequest(
        HttpMethod method, string url, string scope, string? azp, object? body = null, string user = "auth-matrix-user")
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "test-token");
        req.Headers.Add("X-Test-Auth", "bearer");
        req.Headers.Add("X-Test-User", user);
        if (!string.IsNullOrEmpty(scope))
            req.Headers.Add("X-Test-Scope", scope);
        if (!string.IsNullOrEmpty(azp))
            req.Headers.Add("X-Test-Azp", azp);
        if (body is not null)
            req.Content = JsonContent.Create(body);
        return req;
    }

    private static HttpRequestMessage CookieRequest(
        HttpMethod method, string url, string scope, string? csrfToken = null, string? azp = null,
        object? body = null, string user = "auth-matrix-user")
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Auth", "cookie");
        req.Headers.Add("X-Test-User", user);
        if (!string.IsNullOrEmpty(scope))
            req.Headers.Add("X-Test-Scope", scope);
        if (!string.IsNullOrEmpty(azp))
            req.Headers.Add("X-Test-Azp", azp);
        if (!string.IsNullOrEmpty(csrfToken))
            req.Headers.Add(AuthConstants.CsrfHeaderName, csrfToken);
        if (body is not null)
            req.Content = JsonContent.Create(body);
        return req;
    }

    private async Task<string> FetchCookieCsrfAsync(HttpClient client, string scope, string user = "auth-matrix-user")
    {
        using var csrfReq = CookieRequest(HttpMethod.Get, "/api/auth/csrf", scope, user: user);
        using var csrfRes = await client.SendAsync(csrfReq);
        csrfRes.EnsureSuccessStatusCode();
        return (await csrfRes.Content.ReadFromJsonAsync<CsrfDto>())!.Token;
    }

    [Theory]
    [InlineData("altered-reunion-client")]
    [InlineData("toxicity-deckbuilder")]
    [InlineData("altered-draft")]
    [InlineData(null)]
    public async Task Third_party_read_collection_bearer_is_forbidden_on_all_mutating_endpoints(string? azp)
    {
        using var openReq = BearerRequest(
            HttpMethod.Post, "/api/boosters/UNIQUE_RANDOM_AXIOM/open", AuthConstants.ReadScope, azp, new { quantity = 1 });
        using var openRes = await _client.SendAsync(openReq);
        Assert.Equal(HttpStatusCode.Forbidden, openRes.StatusCode);

        using var prefReq = BearerRequest(
            HttpMethod.Put, "/api/alt-arts/preferences", AuthConstants.ReadScope, azp,
            new { familyId = 2, faction = "LY", rarity = "C", slotReferences = new string?[] { HeroDefault } });
        using var prefRes = await _client.SendAsync(prefReq);
        Assert.Equal(HttpStatusCode.Forbidden, prefRes.StatusCode);

        using var modeReq = BearerRequest(
            HttpMethod.Put, "/api/alt-arts/preference-mode", AuthConstants.ReadScope, azp,
            new { mode = "Global" });
        using var modeRes = await _client.SendAsync(modeReq);
        Assert.Equal(HttpStatusCode.Forbidden, modeRes.StatusCode);

        // Read-only endpoints remain accessible to read-collection Bearer clients.
        using var listReq = BearerRequest(HttpMethod.Get, "/api/boosters", AuthConstants.ReadScope, azp);
        using var listRes = await _client.SendAsync(listReq);
        Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);

        using var applyReq = BearerRequest(
            HttpMethod.Post, "/api/alt-arts/apply-to-deck", AuthConstants.ReadScope, azp,
            new[] { new { reference = HeroDefault, quantity = 1 } });
        using var applyRes = await _client.SendAsync(applyReq);
        Assert.Equal(HttpStatusCode.OK, applyRes.StatusCode);
    }

    [Fact]
    public async Task Unauthenticated_requests_return_401_on_mutating_endpoints()
    {
        using var openRes = await _client.PostAsJsonAsync("/api/boosters/UNIQUE_RANDOM_AXIOM/open", new { quantity = 1 });
        Assert.Equal(HttpStatusCode.Unauthorized, openRes.StatusCode);

        using var prefRes = await _client.PutAsJsonAsync("/api/alt-arts/preferences",
            new { familyId = 2, faction = "LY", rarity = "C", slotReferences = new string?[] { HeroDefault } });
        Assert.Equal(HttpStatusCode.Unauthorized, prefRes.StatusCode);

        using var modeRes = await _client.PutAsJsonAsync("/api/alt-arts/preference-mode", new { mode = "Global" });
        Assert.Equal(HttpStatusCode.Unauthorized, modeRes.StatusCode);
    }

    [Fact]
    public async Task Trusted_main_site_bearer_with_read_collection_is_allowed_but_not_without_scope_and_not_for_import()
    {
        // With read-collection + azp=main-site: reaches endpoint handler (not blocked by auth).
        using var prefReq = BearerRequest(
            HttpMethod.Put, "/api/alt-arts/preferences", AuthConstants.ReadScope, "main-site",
            new { familyId = 2, faction = "LY", rarity = "C", slotReferences = new string?[] { HeroDefault } },
            user: "main-site-user");
        using var prefRes = await _client.SendAsync(prefReq);
        Assert.Equal(HttpStatusCode.NoContent, prefRes.StatusCode);

        using var modeReq = BearerRequest(
            HttpMethod.Put, "/api/alt-arts/preference-mode", AuthConstants.ReadScope, "main-site",
            new { mode = "Global" }, user: "main-site-user");
        using var modeRes = await _client.SendAsync(modeReq);
        Assert.Equal(HttpStatusCode.NoContent, modeRes.StatusCode);

        using var openReq = BearerRequest(
            HttpMethod.Post, "/api/boosters/UNKNOWN_TYPE/open", AuthConstants.ReadScope, "main-site",
            new { quantity = 1 }, user: "main-site-user");
        using var openRes = await _client.SendAsync(openReq);
        Assert.Equal(HttpStatusCode.NotFound, openRes.StatusCode);

        // Without read-collection or write-collection, even main-site is rejected with 403.
        using var noScopeReq = BearerRequest(
            HttpMethod.Put, "/api/alt-arts/preference-mode", "openid profile", "main-site",
            new { mode = "PerDeck" }, user: "main-site-user");
        using var noScopeRes = await _client.SendAsync(noScopeReq);
        Assert.Equal(HttpStatusCode.Forbidden, noScopeRes.StatusCode);

        // Collection import stays strictly Cookie-only WritePolicy: Bearer is rejected even for main-site.
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]), "file", "collection.zip");
        form.Add(new StringContent("true"), "termsAccepted");
        using var importReq = BearerRequest(
            HttpMethod.Post, "/api/collection/import", $"{AuthConstants.ReadScope} {AuthConstants.WriteScope}", "main-site");
        importReq.Content = form;
        using var importRes = await _client.SendAsync(importReq);
        Assert.Equal(HttpStatusCode.Unauthorized, importRes.StatusCode);
    }

    [Fact]
    public async Task Collection_import_enforces_auth_before_415_content_type_check()
    {
        // Unauthenticated non-multipart request must return 401 (not 415 Unsupported Media Type).
        using var unauthJson = await _client.PostAsJsonAsync("/api/collection/import", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthJson.StatusCode);

        using var unauthEmpty = await _client.PostAsync("/api/collection/import", content: null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthEmpty.StatusCode);

        // Bearer-only non-multipart request must return 401 (Cookie scheme required), not 415.
        using var bearerJson = BearerRequest(
            HttpMethod.Post, "/api/collection/import", $"{AuthConstants.ReadScope} {AuthConstants.WriteScope}", "main-site",
            body: new { });
        using var bearerJsonRes = await _client.SendAsync(bearerJson);
        Assert.Equal(HttpStatusCode.Unauthorized, bearerJsonRes.StatusCode);

        // Cookie with only read-collection must return 403 Forbidden (not 415).
        const string user = "import-auth-order-user";
        var fullScope = $"{AuthConstants.ReadScope} {AuthConstants.WriteScope}";
        var csrf = await FetchCookieCsrfAsync(_client, fullScope, user);

        using var readOnlyCookie = CookieRequest(
            HttpMethod.Post, "/api/collection/import", AuthConstants.ReadScope, csrf, body: new { }, user: user);
        using var readOnlyCookieRes = await _client.SendAsync(readOnlyCookie);
        Assert.Equal(HttpStatusCode.Forbidden, readOnlyCookieRes.StatusCode);

        // Cookie with write-collection but missing CSRF must still be rejected with 400.
        using var noCsrfJson = CookieRequest(
            HttpMethod.Post, "/api/collection/import", fullScope, csrfToken: null, body: new { }, user: user);
        using var noCsrfJsonRes = await _client.SendAsync(noCsrfJson);
        Assert.Equal(HttpStatusCode.BadRequest, noCsrfJsonRes.StatusCode);

        // Cookie with write-collection + valid CSRF + wrong Content-Type finally returns 415.
        using var authedJson = CookieRequest(
            HttpMethod.Post, "/api/collection/import", fullScope, csrf, body: new { }, user: user);
        using var authedJsonRes = await _client.SendAsync(authedJson);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, authedJsonRes.StatusCode);
    }

    [Fact]
    public async Task Bearer_with_write_collection_scope_is_allowed_on_mutating_endpoints()
    {
        using var modeReq = BearerRequest(
            HttpMethod.Put, "/api/alt-arts/preference-mode", AuthConstants.WriteScope, "custom-writer-client",
            new { mode = "Global" }, user: "write-scope-bearer-user");
        using var modeRes = await _client.SendAsync(modeReq);
        Assert.Equal(HttpStatusCode.NoContent, modeRes.StatusCode);

        using var prefReq = BearerRequest(
            HttpMethod.Put, "/api/alt-arts/preferences", AuthConstants.WriteScope, "custom-writer-client",
            new { familyId = 2, faction = "LY", rarity = "C", slotReferences = new string?[] { HeroDefault } },
            user: "write-scope-bearer-user");
        using var prefRes = await _client.SendAsync(prefReq);
        Assert.Equal(HttpStatusCode.NoContent, prefRes.StatusCode);

        using var openReq = BearerRequest(
            HttpMethod.Post, "/api/boosters/UNKNOWN_TYPE/open", AuthConstants.WriteScope, "custom-writer-client",
            new { quantity = 1 }, user: "write-scope-bearer-user");
        using var openRes = await _client.SendAsync(openReq);
        Assert.Equal(HttpStatusCode.NotFound, openRes.StatusCode);
    }

    [Fact]
    public async Task Cookie_session_requires_write_collection_scope_and_csrf_token()
    {
        const string user = "cookie-mutate-user";
        var fullScope = $"{AuthConstants.ReadScope} {AuthConstants.WriteScope}";
        var csrf = await FetchCookieCsrfAsync(_client, fullScope, user);

        // Cookie + write-collection + CSRF succeeds.
        using var okMode = CookieRequest(
            HttpMethod.Put, "/api/alt-arts/preference-mode", fullScope, csrf, body: new { mode = "Global" }, user: user);
        using var okModeRes = await _client.SendAsync(okMode);
        Assert.Equal(HttpStatusCode.NoContent, okModeRes.StatusCode);

        using var okPref = CookieRequest(
            HttpMethod.Put, "/api/alt-arts/preferences", fullScope, csrf,
            body: new { familyId = 2, faction = "LY", rarity = "C", slotReferences = new string?[] { HeroDefault } },
            user: user);
        using var okPrefRes = await _client.SendAsync(okPref);
        Assert.Equal(HttpStatusCode.NoContent, okPrefRes.StatusCode);

        using var okOpen = CookieRequest(
            HttpMethod.Post, "/api/boosters/UNKNOWN_TYPE/open", fullScope, csrf, body: new { quantity = 1 }, user: user);
        using var okOpenRes = await _client.SendAsync(okOpen);
        Assert.Equal(HttpStatusCode.NotFound, okOpenRes.StatusCode);

        // Cookie + write-collection WITHOUT CSRF is rejected by the global CSRF middleware (400).
        using var noCsrf = CookieRequest(
            HttpMethod.Put, "/api/alt-arts/preference-mode", fullScope, csrfToken: null,
            body: new { mode = "PerDeck" }, user: user);
        using var noCsrfRes = await _client.SendAsync(noCsrf);
        Assert.Equal(HttpStatusCode.BadRequest, noCsrfRes.StatusCode);

        // Cookie with only read-collection (even if an azp="main-site" claim were present) is forbidden (403).
        using var readOnlyCookie = CookieRequest(
            HttpMethod.Put, "/api/alt-arts/preference-mode", AuthConstants.ReadScope, csrf, azp: "main-site",
            body: new { mode = "PerDeck" }, user: user);
        using var readOnlyCookieRes = await _client.SendAsync(readOnlyCookie);
        Assert.Equal(HttpStatusCode.Forbidden, readOnlyCookieRes.StatusCode);
    }

    [Fact]
    public async Task Clearing_trusted_write_clients_config_blocks_main_site_without_write_collection()
    {
        using var strictClient = factory
            .WithWebHostBuilder(b => b.UseSetting("Keycloak:TrustedWriteClientIds:0", ""))
            .CreateClient();

        using var req = BearerRequest(
            HttpMethod.Put, "/api/alt-arts/preference-mode", AuthConstants.ReadScope, "main-site",
            new { mode = "Global" }, user: "strict-config-user");
        using var res = await strictClient.SendAsync(req);
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public void CanMutateCollection_unit_matrix()
    {
        var trusted = new HashSet<string>(StringComparer.Ordinal) { "main-site" };

        static ClaimsPrincipal Principal(string authType, string scope, string? azp = null)
        {
            var claims = new List<Claim> { new("sub", "u1"), new("scope", scope) };
            if (azp is not null) claims.Add(new Claim("azp", azp));
            return new ClaimsPrincipal(new ClaimsIdentity(claims, authType));
        }

        Assert.True(AuthExtensions.CanMutateCollection(Principal(AuthConstants.CookieScheme, "write-collection"), trusted));
        Assert.True(AuthExtensions.CanMutateCollection(Principal(AuthConstants.BearerScheme, "write-collection", "any"), trusted));
        Assert.True(AuthExtensions.CanMutateCollection(Principal(AuthConstants.BearerScheme, "read-collection", "main-site"), trusted));

        Assert.False(AuthExtensions.CanMutateCollection(Principal(AuthConstants.BearerScheme, "read-collection", "altered-reunion-client"), trusted));
        Assert.False(AuthExtensions.CanMutateCollection(Principal(AuthConstants.BearerScheme, "read-collection"), trusted));
        Assert.False(AuthExtensions.CanMutateCollection(Principal(AuthConstants.BearerScheme, "openid profile", "main-site"), trusted));
        Assert.False(AuthExtensions.CanMutateCollection(Principal(AuthConstants.CookieScheme, "read-collection", "main-site"), trusted));
        Assert.False(AuthExtensions.CanMutateCollection(Principal(AuthConstants.BearerScheme, "read-collection", "main-site"), new HashSet<string>()));
    }

    // A third-party client holding a player's read-only token must not borrow the write scope of a
    // cookie session of its own: the Bearer's `sub` is the user the request would act on.
    [Fact]
    public async Task Cookie_write_scope_does_not_authorize_a_read_only_bearer_of_another_user()
    {
        using var req = BearerRequest(
            HttpMethod.Put, "/api/alt-arts/preference-mode", AuthConstants.ReadScope, "third-party",
            new { mode = "Global" }, user: "mixed-victim");
        req.Headers.Add("X-Test-Cookie-User", "mixed-attacker");
        using var res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);

        // The same cookie next to a token allowed to write changes nothing.
        using var trusted = BearerRequest(
            HttpMethod.Put, "/api/alt-arts/preference-mode", AuthConstants.ReadScope, "main-site",
            new { mode = "Global" }, user: "mixed-victim");
        trusted.Headers.Add("X-Test-Cookie-User", "mixed-attacker");
        using var trustedRes = await _client.SendAsync(trusted);
        Assert.Equal(HttpStatusCode.NoContent, trustedRes.StatusCode);
    }
}
