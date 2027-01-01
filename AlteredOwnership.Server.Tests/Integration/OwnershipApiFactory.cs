using AlteredOwnership.Server.Infrastructure.Auth;
using AlteredOwnership.Server.Infrastructure.Bga;
using AlteredOwnership.Server.Infrastructure.Cards;
using AlteredOwnership.Server.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Testcontainers.PostgreSql;

namespace AlteredOwnership.Server.Tests.Integration;

public class OwnershipApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    // libsodium secretbox key tests encrypt the collection with; the import endpoint
    // is configured to decrypt with the same key below. Generated solely for tests —
    // not the real Equinox shared key, which is never committed.
    public const string DecryptionKeyHex = "BEF7D79EF3E726C3D42F8EF39AF8E5764DF3C73BFCFED2B06B4AC9AFD16C01F0";

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine")
        .Build();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OwnershipDbContext>();

        // SeedUniqueCardStock bulk-loads ~5.4M frozen production rows via raw SQL and
        // takes minutes to apply — tests seed their own small UniqueCardStock fixtures
        // instead and don't need the real data, so mark it "already applied" before
        // migrating rather than actually running it. Every other (schema) migration
        // still applies normally, including any added after this one.
        var migrationIds = db.Database.GetMigrations().OrderBy(id => id, StringComparer.Ordinal).ToList();
        var seedMigrationId = migrationIds.Single(id => id.EndsWith("_SeedUniqueCardStock", StringComparison.Ordinal));
        var seedIndex = migrationIds.IndexOf(seedMigrationId);
        var beforeSeedMigrationId = seedIndex > 0 ? migrationIds[seedIndex - 1] : "0";

        // IMigrator is an EF-internal service resolved from the DbContext's own service
        // provider, not the app's DI container.
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(beforeSeedMigrationId);

        // Scalar SqlQueryRaw<T> expects the result column aliased "Value".
        var productVersion = await db.Database
            .SqlQueryRaw<string>(
                "SELECT \"ProductVersion\" AS \"Value\" FROM \"__EFMigrationsHistory\" ORDER BY \"MigrationId\" DESC LIMIT 1")
            .FirstAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ({seedMigrationId}, {productVersion})");

        await db.Database.MigrateAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await _postgres.DisposeAsync();
        await base.DisposeAsync();
    }

    protected virtual bool BypassAuthorizationPolicies => true;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:ownershipdb", _postgres.GetConnectionString());
        builder.UseSetting("EquinoxImport:DecryptionKeyHex", DecryptionKeyHex);
        // The warm-up would hit the real Keycloak and race the tests' own fixtures.
        builder.UseSetting("Warmup:Enabled", "false");

        builder.ConfigureTestServices(services =>
        {
            // Replace the Redis-backed distributed cache so tests need no Redis container.
            services.RemoveAll<IDistributedCache>();
            services.AddSingleton<IDistributedCache>(new MemoryDistributedCache(
                Options.Create(new MemoryDistributedCacheOptions())));

            // No network by default: import-triggered card backfill gets a no-op catalog
            // client. Tests that exercise backfill override this with their own stub.
            services.RemoveAll<IAlteredCardsClient>();
            services.AddSingleton<IAlteredCardsClient>(new NullCardsClient());

            // No network by default: the real client hits a live preprod Keycloak host.
            // Tests that need known Keycloak users override this with a configured stub.
            services.RemoveAll<IKeycloakAdminClient>();
            services.AddSingleton<IKeycloakAdminClient>(new StubKeycloakAdminClient());

            // No network by default: the real client hits the live altered-bga-api gateway.
            // Tests that need known BGA players override this with a configured stub.
            services.RemoveAll<IBgaApiClient>();
            services.AddSingleton<IBgaApiClient>(new StubBgaApiClient());

            if (BypassAuthorizationPolicies)
            {
                // Bypass OIDC/Bearer: always authenticate as a fixed test user with both scopes.
                services.AddAuthentication(o =>
                {
                    o.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    o.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });

                // A few endpoints (e.g. /api/auth/me, /api/auth/logout) pin
                // AddAuthenticationSchemes(AuthConstants.CookieScheme) inline rather than
                // through a named policy, so PostConfigure<AuthorizationOptions> below can't
                // repoint them. AddOwnershipAuth already registered a real "Cookie" scheme
                // (CookieAuthenticationHandler) — can't add a second scheme with that name —
                // so swap that scheme's handler type in place instead.
                services.PostConfigure<AuthenticationOptions>(o =>
                {
                    if (o.SchemeMap.TryGetValue(AuthConstants.CookieScheme, out var scheme))
                        scheme.HandlerType = typeof(TestAuthHandler);
                });

                // Production policies pin to CookieScheme/BearerScheme; repoint them to the test scheme.
                services.PostConfigure<AuthorizationOptions>(opt =>
                {
                    opt.AddPolicy(AuthConstants.WritePolicy, p => p
                        .AddAuthenticationSchemes(TestAuthHandler.SchemeName)
                        .RequireAuthenticatedUser());
                    opt.AddPolicy(AuthConstants.MutatePolicy, p => p
                        .AddAuthenticationSchemes(TestAuthHandler.SchemeName)
                        .RequireAuthenticatedUser());
                    opt.AddPolicy(AuthConstants.ReadPolicy, p => p
                        .AddAuthenticationSchemes(TestAuthHandler.SchemeName)
                        .RequireAuthenticatedUser());
                    opt.AddPolicy(AuthConstants.SessionPolicy, p => p
                        .AddAuthenticationSchemes(TestAuthHandler.SchemeName)
                        .RequireAuthenticatedUser());
                    opt.AddPolicy(AuthConstants.AdminPolicy, p => p
                        .AddAuthenticationSchemes(TestAuthHandler.SchemeName)
                        .RequireAuthenticatedUser()
                        .AddRequirements(new AdminRequirement()));
                });
            }
        });
    }
}
