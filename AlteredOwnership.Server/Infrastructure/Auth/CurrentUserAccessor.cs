using System.Security.Claims;
using AlteredOwnership.Server.Data;
using AlteredOwnership.Server.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace AlteredOwnership.Server.Infrastructure.Auth;

public readonly record struct CurrentUser(Guid Id, AltArtPreferenceMode AltArtPreferenceMode);

// Resolves (and lazily provisions) the internal user from the Keycloak 'sub' claim.
// Personal data stays in the Users table; everything downstream uses the internal Guid Id.
public class CurrentUserAccessor(
    IHttpContextAccessor httpContextAccessor,
    OwnershipDbContext db,
    TimeProvider time)
{
    public async Task<Guid> GetOrProvisionInternalIdAsync(CancellationToken ct) =>
        (await GetOrProvisionAsync(ct)).Id;

    // Same lookup, but also returns the alt-art mode in the same query, for callers that
    // need both (apply-to-deck) and would otherwise spend a second round trip on it.
    public async Task<CurrentUser> GetOrProvisionAsync(CancellationToken ct)
    {
        var principal = httpContextAccessor.HttpContext?.User
            ?? throw new InvalidOperationException("No HTTP context available");

        var keycloakId = principal.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? principal.FindFirstValue("sub")
            ?? throw new UnauthorizedAccessException("Missing 'sub' claim");

        var existing = await db.Users
            .Where(u => u.KeycloakId == keycloakId)
            .Select(u => (CurrentUser?)new CurrentUser(u.Id, u.AltArtPreferenceMode))
            .FirstOrDefaultAsync(ct);

        if (existing is { } found) return found; // null (not default) when the user doesn't exist yet

        return await ProvisionOrLoadAsync(db, keycloakId, time, ct);
    }

    // Race-safe lazy user provisioning shared with UserProvisioningService: parallel
    // first-visit requests from a brand-new user must all succeed with the same internal Id.
    internal static async Task<CurrentUser> ProvisionOrLoadAsync(
        OwnershipDbContext db, string keycloakId, TimeProvider time, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var createdAt = time.GetUtcNow();

        if (db.Database.IsNpgsql())
        {
            var role = nameof(UserRole.Player);
            var mode = nameof(AltArtPreferenceMode.PerDeck);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Users" ("Id", "KeycloakId", "Role", "AltArtPreferenceMode", "CreatedAt")
                VALUES ({id}, {keycloakId}, {role}, {mode}, {createdAt})
                ON CONFLICT ("KeycloakId") DO NOTHING
                """, ct);

            return await db.Users
                .Where(u => u.KeycloakId == keycloakId)
                .Select(u => new CurrentUser(u.Id, u.AltArtPreferenceMode))
                .SingleAsync(ct);
        }

        var user = new User
        {
            Id = id,
            KeycloakId = keycloakId,
            CreatedAt = createdAt,
        };
        db.Users.Add(user);
        try
        {
            await db.SaveChangesAsync(ct);
            return new CurrentUser(user.Id, user.AltArtPreferenceMode);
        }
        catch (DbUpdateException)
        {
            db.Entry(user).State = EntityState.Detached;
            var existing = await db.Users
                .Where(u => u.KeycloakId == keycloakId)
                .Select(u => (CurrentUser?)new CurrentUser(u.Id, u.AltArtPreferenceMode))
                .FirstOrDefaultAsync(ct);
            if (existing is { } found)
                return found;
            throw;
        }
    }
}
