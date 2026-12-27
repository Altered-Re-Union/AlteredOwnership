using AlteredOwnership.Server.Data.Entities;
using AlteredOwnership.Server.Domain.Services;
using AlteredOwnership.Server.Infrastructure.Auth;

namespace AlteredOwnership.Server.Endpoints;

// One deduplicated alt-art family (FamilyId, Faction, Rarity) — Reference is its
// representative printing (earliest non-promo one).
public record AltArtFamilyResponse(
    int FamilyId, string Faction, string Rarity, string Reference,
    string? Name, string CardType, int? MainCost);

// Identifies one alt-art group — the same (FamilyId, Faction, Rarity) triple used
// throughout this feature, no synthetic id.
public record AltArtGroupKey(int FamilyId, string Faction, string Rarity);

// Resolves one caller-supplied Reference to its multi-art group, for callers (the
// deckbuilder) that only know a printing's exact Reference and not its
// (FamilyId, Faction, Rarity) group key. References that aren't in the catalog, or
// whose group has only one known illustration, are simply omitted from the response.
public record AltArtReferenceGroup(string Reference, int FamilyId, string Faction, string Rarity);

// One known printing within a group. OwnedQuantity is null when this printing is
// owned in unlimited quantity by every player (see AltArtRules.IsInfinite). SortOrder
// is CardsData's own chronological print id — callers needing "the standard/leftmost
// art" (the group's default) sort Options by it ascending rather than relying on the
// player's current slot choices, which may all be explicit.
public record AltArtOption(string Reference, string Set, bool IsPromo, int? OwnedQuantity, int SortOrder);

// The resolved art for one copy ("exemplaire") slot — either the player's explicit
// choice, or (IsExplicitChoice = false) the group's default art.
public record AltArtSlotChoice(int SlotIndex, string Reference, bool IsExplicitChoice);

public record AltArtOptionsResponse(
    int FamilyId, string Faction, string Rarity,
    IReadOnlyList<AltArtOption> Options, IReadOnlyList<AltArtSlotChoice> Slots);

// One page of the combined families+options browse query (see AltArtService.SearchAsync).
// HasMore tells the caller whether a further page (Skip += Take) would return anything,
// without it having to know the filtered/paginated TotalCount itself.
public record AltArtSearchResult(
    IReadOnlyList<AltArtFamilyResponse> Families, IReadOnlyList<AltArtOptionsResponse> Options, bool HasMore);

// Sets every slot's art for one group in a single call — index 0 is slot 1, etc.
// SlotReferences.Count must equal the group's slot count (1 for HERO, else 3). A null
// entry resets that slot back to the group's default art.
public record SetAltArtPreferenceRequest(
    int FamilyId, string Faction, string Rarity, IReadOnlyList<string?> SlotReferences);

// Response for apply-to-deck. Lines[i] corresponds exactly to the i-th item of the
// request body — a single input line can expand into several output lines when its
// multi-art group's exemplaires are split across more than one chosen illustration, so
// a flat list can't preserve this correlation. Tokens are never part of the input deck
// (they're created by other cards' effects, not owned/played copies), so they're
// surfaced separately rather than appended to some arbitrary line.
public record ApplyToDeckResponse(
    IReadOnlyList<IReadOnlyList<OwnershipCheckItem>> Lines, IReadOnlyList<OwnershipCheckItem> Tokens);

// Deprecated legacy preference-mode payloads retained for backwards compatibility with
// GET/PUT /api/alt-arts/preference-mode. The mode is still persisted on the user row,
// but POST /api/alt-arts/apply-to-deck ignores it in favor of per-line `pinned` flags
// (see AltArtService.ApplyToDeckAsync).
public record AltArtPreferenceModeResponse(AltArtPreferenceMode Mode);

public record SetAltArtPreferenceModeRequest(AltArtPreferenceMode Mode);

public static class AltArtEndpoints
{
    public const int MaxDeckLineQuantity = 100;
    public const int MaxBatchItems = 500;

    public static IEndpointRouteBuilder MapAltArtEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/alt-arts");

        group.MapGet("families", async (
            AltArtFamilyQuery query,
            string? locale,
            AltArtService altArts,
            CancellationToken ct) =>
        {
            var loc = string.IsNullOrWhiteSpace(locale) ? "en" : locale;
            return Results.Ok(await altArts.GetFamiliesAsync(query, loc, ct));
        })
        .RequireAuthorization(AuthConstants.ReadPolicy)
        .RequireCors(AuthConstants.PublicReadCorsPolicy);

        group.MapGet("search", async (
            AltArtFamilyQuery query,
            string? locale,
            bool? hideNonChoices,
            int? skip,
            int? take,
            CurrentUserAccessor currentUser,
            AltArtService altArts,
            CancellationToken ct) =>
        {
            var loc = string.IsNullOrWhiteSpace(locale) ? "en" : locale;
            var userId = await currentUser.GetOrProvisionInternalIdAsync(ct);
            var result = await altArts.SearchAsync(
                userId, query, loc, hideNonChoices ?? false,
                skip: Math.Max(skip ?? 0, 0), take: Math.Clamp(take ?? 25, 1, 100), ct);
            return Results.Ok(result);
        })
        .RequireAuthorization(AuthConstants.ReadPolicy)
        .RequireCors(AuthConstants.PublicReadCorsPolicy);

        // Deprecated legacy preference-mode endpoints: retained for API compatibility and
        // still persisted on Users.AltArtPreferenceMode, while apply-to-deck now uses
        // per-line `pinned` flags instead of a player-wide mode.
        group.MapGet("preference-mode", async (
            CurrentUserAccessor currentUser,
            AltArtService altArts,
            CancellationToken ct) =>
        {
            var userId = await currentUser.GetOrProvisionInternalIdAsync(ct);
            var mode = await altArts.GetPreferenceModeAsync(userId, ct);
            return Results.Ok(new AltArtPreferenceModeResponse(mode));
        })
        .RequireAuthorization(AuthConstants.ReadPolicy)
        .RequireCors(AuthConstants.PublicReadCorsPolicy);

        group.MapPut("preference-mode", async (
            SetAltArtPreferenceModeRequest? request,
            CurrentUserAccessor currentUser,
            AltArtService altArts,
            CancellationToken ct) =>
        {
            if (request is null || !Enum.IsDefined(request.Mode))
                return Results.BadRequest("Invalid preference mode.");

            var userId = await currentUser.GetOrProvisionInternalIdAsync(ct);
            await altArts.SetPreferenceModeAsync(userId, request.Mode, ct);
            return Results.NoContent();
        })
        // Mutates user state: requires write-collection (Cookie SPA + CSRF or write-enabled
        // Bearer) or a trusted first-party BFF client (`azp`, e.g. main-site), rejecting
        // third-party clients carrying only read-collection.
        .RequireAuthorization(AuthConstants.MutatePolicy);

        group.MapPost("resolve-references", async (
            List<string?>? references,
            AltArtService altArts,
            CancellationToken ct) =>
        {
            if (references is null)
                return Results.BadRequest("A list of card references is required.");
            if (references.Count > MaxBatchItems)
                return Results.BadRequest($"At most {MaxBatchItems} card references may be resolved per request.");

            var validated = new List<string>(references.Count);
            foreach (var reference in references)
            {
                if (string.IsNullOrWhiteSpace(reference))
                    return Results.BadRequest("Every card reference must be non-empty.");
                validated.Add(reference);
            }

            return Results.Ok(await altArts.ResolveReferencesAsync(validated, ct));
        })
        .RequireAuthorization(AuthConstants.ReadPolicy)
        .DisableAntiforgery();

        group.MapPost("options", async (
            List<AltArtGroupKey?>? keys,
            CurrentUserAccessor currentUser,
            AltArtService altArts,
            CancellationToken ct) =>
        {
            if (keys is null)
                return Results.BadRequest("A list of group keys is required.");
            if (keys.Count > MaxBatchItems)
                return Results.BadRequest($"At most {MaxBatchItems} group keys may be requested per request.");

            var validated = new List<AltArtGroupKey>(keys.Count);
            foreach (var key in keys)
            {
                if (key is null || string.IsNullOrWhiteSpace(key.Faction) || string.IsNullOrWhiteSpace(key.Rarity))
                    return Results.BadRequest("Every group key must specify non-empty faction and rarity.");
                validated.Add(key);
            }

            var userId = await currentUser.GetOrProvisionInternalIdAsync(ct);
            return Results.Ok(await altArts.GetOptionsAsync(userId, validated, ct));
        })
        .RequireAuthorization(AuthConstants.ReadPolicy)
        .DisableAntiforgery();

        group.MapPut("preferences", async (
            SetAltArtPreferenceRequest? request,
            CurrentUserAccessor currentUser,
            AltArtService altArts,
            CancellationToken ct) =>
        {
            if (request is null
                || string.IsNullOrWhiteSpace(request.Faction)
                || string.IsNullOrWhiteSpace(request.Rarity)
                || request.SlotReferences is null)
            {
                return Results.BadRequest("familyId, faction, rarity, and slotReferences are required.");
            }

            var userId = await currentUser.GetOrProvisionInternalIdAsync(ct);
            try
            {
                await altArts.SetPreferenceAsync(userId, request, ct);
            }
            catch (InvalidAltArtRequestException ex)
            {
                return Results.BadRequest(ex.Message);
            }
            catch (AltArtSlotShortfallException ex)
            {
                return Results.Conflict(ex.Shortfalls);
            }

            return Results.NoContent();
        })
        // Mutates user preferences: requires write-collection (Cookie SPA + CSRF or
        // write-enabled Bearer) or a trusted first-party BFF client (`azp`, e.g. main-site),
        // rejecting third-party clients carrying only read-collection.
        .RequireAuthorization(AuthConstants.MutatePolicy);

        group.MapPost("apply-to-deck", async (
            List<OwnershipCheckItem?>? deck,
            CurrentUserAccessor currentUser,
            AltArtService altArts,
            CancellationToken ct) =>
        {
            if (deck is null)
                return Results.BadRequest("A deck item list is required.");
            if (deck.Count > MaxBatchItems)
                return Results.BadRequest($"At most {MaxBatchItems} deck items may be submitted per request.");

            var validated = new List<OwnershipCheckItem>(deck.Count);
            foreach (var item in deck)
            {
                if (item is null || string.IsNullOrWhiteSpace(item.Reference))
                    return Results.BadRequest("Every deck item must have a non-empty card reference.");
                if (item.Quantity < 1)
                    return Results.BadRequest("Quantity must be at least 1.");
                if (item.Quantity > MaxDeckLineQuantity)
                    return Results.BadRequest($"Quantity must be at most {MaxDeckLineQuantity}.");
                validated.Add(item);
            }

            var user = await currentUser.GetOrProvisionAsync(ct);
            return Results.Ok(await altArts.ApplyToDeckAsync(user.Id, validated, ct));
        })
        .RequireAuthorization(AuthConstants.ReadPolicy)
        // Read-only transformation of caller-supplied data, no state change — same
        // reasoning as verify-ownership.
        .DisableAntiforgery();

        return routes;
    }
}
