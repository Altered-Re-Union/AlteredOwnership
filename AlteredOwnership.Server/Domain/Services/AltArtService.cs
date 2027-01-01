using AlteredOwnership.Server.Data;
using AlteredOwnership.Server.Data.Entities;
using AlteredOwnership.Server.Endpoints;
using Microsoft.EntityFrameworkCore;

namespace AlteredOwnership.Server.Domain.Services;

public class InvalidAltArtRequestException(string message) : Exception(message);

public class AltArtSlotShortfallException(IReadOnlyList<OwnershipShortfall> shortfalls)
    : Exception("Not enough copies owned for the requested slot assignment.")
{
    public IReadOnlyList<OwnershipShortfall> Shortfalls { get; } = shortfalls;
}

public class AltArtService(OwnershipDbContext db, CardArtCatalogCache catalogCache)
{
    public async Task<List<AltArtFamilyResponse>> GetFamiliesAsync(AltArtFamilyQuery query, string locale, CancellationToken ct)
    {
        var groups = await BuildFilteredGroupsAsync(query, locale, ct);
        return groups.Select(ToFamilyResponse).ToList();
    }

    public async Task<AltArtPreferenceMode> GetPreferenceModeAsync(Guid userId, CancellationToken ct) =>
        await db.Users.Where(u => u.Id == userId).Select(u => u.AltArtPreferenceMode).SingleOrDefaultAsync(ct);

    public async Task SetPreferenceModeAsync(Guid userId, AltArtPreferenceMode mode, CancellationToken ct)
    {
        if (!Enum.IsDefined(mode))
            throw new InvalidAltArtRequestException("Invalid preference mode.");

        var user = await db.Users.SingleAsync(u => u.Id == userId, ct);
        user.AltArtPreferenceMode = mode;
        await db.SaveChangesAsync(ct);
    }

    // Combines families + options + the "hide non-choices" filter into one paginated,
    // per-user call — the alt-arts browse page's own use case (see alt-art-search.php).
    // Unlike GetFamiliesAsync/GetOptionsAsync, which a caller can freely chain for a
    // small, caller-known set of groups (the deckbuilder), this page runs an open-ended
    // catalog search with no set of groups known in advance, so filtering (including the
    // ownership-dependent "has a real choice" rule) and pagination must both happen
    // server-side — otherwise every request computes and returns options for the
    // catalog's entire matching set before the client ever gets to discard most of it.
    public async Task<AltArtSearchResult> SearchAsync(
        Guid userId, AltArtFamilyQuery query, string locale, bool hideNonChoices, int skip, int take, CancellationToken ct)
    {
        var groups = await BuildFilteredGroupsAsync(query, locale, ct);
        groups = groups
            .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Representative.FamilyId)
            .ThenBy(g => g.Representative.Faction, StringComparer.Ordinal)
            .ThenBy(g => g.Representative.Rarity, StringComparer.Ordinal)
            .ToList();

        var allRefs = groups.SelectMany(g => g.Rows).Select(r => r.Reference).Distinct().ToList();
        var owned = allRefs.Count == 0
            ? new Dictionary<string, int>()
            : await db.CardOwnerships
                .Where(o => o.UserId == userId && allRefs.Contains(o.CardReference))
                .AsNoTracking()
                .ToDictionaryAsync(o => o.CardReference, o => o.Quantity, ct);

        bool HasRealChoice(List<CardArtCatalogEntry> rows) =>
            rows.Count(r => AltArtRules.IsInfinite(r) || owned.GetValueOrDefault(r.Reference, 0) > 0) >= 2;

        if (hideNonChoices)
            groups = groups.Where(g => HasRealChoice(g.Rows)).ToList();

        var totalCount = groups.Count;
        var page = groups.Skip(skip).Take(take).ToList();

        var prefsByGroup = await LoadPreferencesByGroupAsync(userId, ct);

        var options = page.Select(g =>
        {
            var defaultReference = g.Representative.Reference;
            var opts = g.Rows
                .OrderBy(r => r.Reference == defaultReference ? 0 : 1)
                .ThenBy(r => r.SortOrder)
                .ThenBy(r => r.Reference, StringComparer.Ordinal)
                .Select(r =>
                {
                    var isInfinite = AltArtRules.IsInfinite(r);
                    int? ownedQuantity = isInfinite ? null : owned.GetValueOrDefault(r.Reference, 0);
                    return new AltArtOption(r.Reference, r.Set, r.IsPromo, ownedQuantity, r.SortOrder);
                })
                .ToList();

            var groupKey = (g.Representative.FamilyId, g.Representative.Faction, g.Representative.Rarity);
            prefsByGroup.TryGetValue(groupKey, out var groupPrefs);
            var slots = ResolveSlots(AltArtRules.MaxSlots(g.Representative.CardType), defaultReference, groupPrefs);

            return new AltArtOptionsResponse(
                g.Representative.FamilyId, g.Representative.Faction, g.Representative.Rarity, opts, slots);
        }).ToList();

        return new AltArtSearchResult(page.Select(ToFamilyResponse).ToList(), options, (long)skip + take < totalCount);
    }

    private static AltArtFamilyResponse ToFamilyResponse(AltArtGroup g) => new(
        g.Representative.FamilyId, g.Representative.Faction, g.Representative.Rarity,
        g.Representative.Reference, g.Name, g.Representative.CardType, g.Representative.MainCost);

    private sealed record AltArtGroup(CardArtCatalogEntry Representative, List<CardArtCatalogEntry> Rows, string? Name);

    // Every multi-art (FamilyId, Faction, Rarity) group matching the catalog-level
    // filters (mono-art groups excluded — nothing to pick between), plus the name/
    // mainCost filters that need the group's representative row resolved first.
    private async Task<List<AltArtGroup>> BuildFilteredGroupsAsync(AltArtFamilyQuery query, string locale, CancellationToken ct)
    {
        IQueryable<CardArtCatalogEntry> q = db.CardArtCatalog.AsNoTracking();
        if (query.Factions.Count > 0) q = q.Where(c => query.Factions.Contains(c.Faction));
        if (query.CardTypes.Count > 0) q = q.Where(c => query.CardTypes.Contains(c.CardType));
        if (query.Rarities.Count > 0) q = q.Where(c => query.Rarities.Contains(c.Rarity));

        // Grouping + the "> 1 distinct illustration" check need every matching row in
        // memory anyway — the catalog is a few thousand rows total, not worth a more
        // elaborate SQL-side aggregation. Order deterministically so GetFamiliesAsync
        // and any downstream grouping never depend on PostgreSQL heap/scan order.
        var rows = await q
            .OrderBy(c => c.FamilyId)
            .ThenBy(c => c.Faction)
            .ThenBy(c => c.Rarity)
            .ThenBy(c => c.SortOrder)
            .ThenBy(c => c.Reference)
            .ToListAsync(ct);

        var results = new List<AltArtGroup>();
        foreach (var groupRows in rows.GroupBy(r => (r.FamilyId, r.Faction, r.Rarity)).Select(g => g.ToList()))
        {
            if (groupRows.Select(r => r.Reference).Distinct().Count() <= 1)
                continue;

            var representative = ResolveDefaultRow(groupRows);
            var name = CardLocalization.Localize(representative.FamilyName, locale);

            if (!query.Name.IsEmpty && !query.Name.Matches(name))
                continue;
            if (!MatchesNumeric(representative.MainCost, query.MainCost))
                continue;

            results.Add(new AltArtGroup(representative, groupRows, name));
        }

        return results;
    }

    // Reverse lookup for callers (the deckbuilder) that only know a printing's exact
    // Reference, not its (FamilyId, Faction, Rarity) group — e.g. to look up the
    // options for a specific deck card, or to resolve every card in a deck at once
    // before calling GetOptionsAsync. Mono-art groups are excluded (same ">1 distinct
    // illustration" rule as GetFamiliesAsync) since there's nothing to pick between.
    public async Task<List<AltArtReferenceGroup>> ResolveReferencesAsync(
        IReadOnlyList<string> references, CancellationToken ct)
    {
        if (references.Count == 0)
            return [];

        var distinctRefs = references.Distinct().ToList();
        var matches = await db.CardArtCatalog
            .Where(c => distinctRefs.Contains(c.Reference))
            .OrderBy(c => c.Reference)
            .AsNoTracking()
            .ToListAsync(ct);

        if (matches.Count == 0)
            return [];

        var familyIds = matches.Select(m => m.FamilyId).Distinct().ToList();
        var groupSizes = (await db.CardArtCatalog
                .Where(c => familyIds.Contains(c.FamilyId))
                .AsNoTracking()
                .Select(c => new { c.FamilyId, c.Faction, c.Rarity, c.Reference })
                .ToListAsync(ct))
            .GroupBy(r => (r.FamilyId, r.Faction, r.Rarity))
            .ToDictionary(g => g.Key, g => g.Select(r => r.Reference).Distinct().Count());

        return matches
            .Where(m => groupSizes.GetValueOrDefault((m.FamilyId, m.Faction, m.Rarity)) > 1)
            .Select(m => new AltArtReferenceGroup(m.Reference, m.FamilyId, m.Faction, m.Rarity))
            .ToList();
    }

    public async Task<List<AltArtOptionsResponse>> GetOptionsAsync(
        Guid userId, IReadOnlyList<AltArtGroupKey> keys, CancellationToken ct)
    {
        if (keys.Count == 0)
            return [];

        var familyIds = keys.Select(k => k.FamilyId).Distinct().ToList();
        var keySet = keys.Select(k => (k.FamilyId, k.Faction, k.Rarity)).ToHashSet();

        var rowsByGroup = (await db.CardArtCatalog
                .Where(c => familyIds.Contains(c.FamilyId))
                .AsNoTracking()
                .ToListAsync(ct))
            .Where(r => keySet.Contains((r.FamilyId, r.Faction, r.Rarity)))
            .GroupBy(r => (r.FamilyId, r.Faction, r.Rarity))
            .ToDictionary(g => g.Key, g => g.ToList());

        var refsInScope = rowsByGroup.Values.SelectMany(v => v).Select(r => r.Reference).Distinct().ToList();
        var owned = await db.CardOwnerships
            .Where(o => o.UserId == userId && refsInScope.Contains(o.CardReference))
            .AsNoTracking()
            .ToDictionaryAsync(o => o.CardReference, o => o.Quantity, ct);

        var prefsByGroup = await LoadPreferencesByGroupAsync(userId, ct);

        var results = new List<AltArtOptionsResponse>();
        foreach (var key in keys)
        {
            var groupKey = (key.FamilyId, key.Faction, key.Rarity);
            if (!rowsByGroup.TryGetValue(groupKey, out var groupRows) || groupRows.Count == 0)
                continue;

            var maxSlots = AltArtRules.MaxSlots(groupRows[0].CardType);
            var defaultReference = ResolveDefaultRow(groupRows).Reference;

            // The default print always sorts first regardless of its own SortOrder — a
            // caller-facing "leftmost = standard art" guarantee that plain SortOrder
            // can't provide once a genuinely tracked alt-art print happens to have a
            // lower SortOrder than the group's untracked default (see ResolveDefaultRow).
            var options = groupRows
                .OrderBy(r => r.Reference == defaultReference ? 0 : 1)
                .ThenBy(r => r.SortOrder)
                .ThenBy(r => r.Reference, StringComparer.Ordinal)
                .Select(r =>
                {
                    var isInfinite = AltArtRules.IsInfinite(r);
                    int? ownedQuantity = isInfinite ? null : owned.GetValueOrDefault(r.Reference, 0);
                    return new AltArtOption(r.Reference, r.Set, r.IsPromo, ownedQuantity, r.SortOrder);
                })
                .ToList();

            prefsByGroup.TryGetValue(groupKey, out var groupPrefs);
            var slots = ResolveSlots(maxSlots, defaultReference, groupPrefs);

            results.Add(new AltArtOptionsResponse(key.FamilyId, key.Faction, key.Rarity, options, slots));
        }

        return results;
    }

    public async Task SetPreferenceAsync(Guid userId, SetAltArtPreferenceRequest request, CancellationToken ct)
    {
        if (request is null
            || string.IsNullOrWhiteSpace(request.Faction)
            || string.IsNullOrWhiteSpace(request.Rarity)
            || request.SlotReferences is null)
        {
            throw new InvalidAltArtRequestException("familyId, faction, rarity, and slotReferences are required.");
        }

        var groupRows = await db.CardArtCatalog
            .Where(c => c.FamilyId == request.FamilyId && c.Faction == request.Faction && c.Rarity == request.Rarity)
            .AsNoTracking()
            .ToListAsync(ct);

        if (groupRows.Count == 0)
            throw new InvalidAltArtRequestException("Unknown card family/faction/rarity group.");

        var maxSlots = AltArtRules.MaxSlots(groupRows[0].CardType);
        if (request.SlotReferences.Count != maxSlots)
            throw new InvalidAltArtRequestException($"This group has {maxSlots} slot(s); expected exactly that many entries.");

        var rowsByRef = groupRows.ToDictionary(r => r.Reference);
        foreach (var reference in request.SlotReferences)
            if (reference is not null && !rowsByRef.ContainsKey(reference))
                throw new InvalidAltArtRequestException($"Reference '{reference}' does not belong to this group.");

        var requestedCounts = new Dictionary<string, int>();
        foreach (var reference in request.SlotReferences)
            if (reference is not null)
                requestedCounts[reference] = requestedCounts.GetValueOrDefault(reference) + 1;

        // The website's widget can fire several saves for the same family in quick
        // succession. Unserialized, two concurrent requests both saw "no rows yet" and
        // inserted the same keys (23505 -> 500), or each updated part of the group's
        // slot rows, leaving a mix neither request asked for (possibly more copies of
        // an art than owned). A transaction-scoped advisory lock per user+group makes
        // the read-check-write below atomic. The retrying execution strategy (Aspire's
        // Npgsql integration) requires the transaction to be opened inside it.
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var lockKey = $"alt-art-preference:{userId}:{request.FamilyId}:{request.Faction}:{request.Rarity}";
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({lockKey}))", ct);

            var owned = await db.CardOwnerships
                .Where(o => o.UserId == userId && requestedCounts.Keys.Contains(o.CardReference))
                .AsNoTracking()
                .ToDictionaryAsync(o => o.CardReference, o => o.Quantity, ct);

            var shortfalls = requestedCounts
                .Where(kv => !AltArtRules.IsInfinite(rowsByRef[kv.Key]))
                .Select(kv => new OwnershipShortfall(kv.Key, kv.Value, owned.GetValueOrDefault(kv.Key, 0)))
                .Where(s => s.Owned < s.Requested)
                .ToList();

            if (shortfalls.Count > 0)
                throw new AltArtSlotShortfallException(shortfalls);

            var existing = await db.UserCardArtPreferences
                .Where(p => p.UserId == userId && p.FamilyId == request.FamilyId
                    && p.Faction == request.Faction && p.Rarity == request.Rarity)
                .ToDictionaryAsync(p => p.SlotIndex, ct);

            for (var i = 0; i < request.SlotReferences.Count; i++)
            {
                var slotIndex = i + 1;
                var reference = request.SlotReferences[i];

                if (existing.TryGetValue(slotIndex, out var row))
                {
                    if (reference is null) db.UserCardArtPreferences.Remove(row);
                    else row.PreferredReference = reference;
                }
                else if (reference is not null)
                {
                    db.UserCardArtPreferences.Add(new UserCardArtPreference
                    {
                        UserId = userId,
                        FamilyId = request.FamilyId,
                        Faction = request.Faction,
                        Rarity = request.Rarity,
                        SlotIndex = slotIndex,
                        PreferredReference = reference,
                    });
                }
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        });
    }

    // Resolves the art BGA shows for each deck line. The legacy per-player
    // AltArtPreferenceMode setting is ignored here — art precedence is per line:
    // - a pinned line (chosen for this deck: DeckApi override or alt-art reference in the
    //   deck list) keeps its print;
    // - any unpinned line gets the player's global UserCardArtPreference slots for its
    //   family, when set;
    // and in both cases copies the player doesn't own fall back to the family's default art.
    // Lines[i] corresponds positionally to deck[i] — callers splicing rewritten references
    // back into a deck[i]-shaped structure rely on this correlation, since a shortfall or a
    // preference spread across slots can split one input line into several output lines.
    // The catalog comes from the in-memory snapshot, so the whole call is two queries: the
    // player's preferences and their ownership.
    public async Task<ApplyToDeckResponse> ApplyToDeckAsync(
        Guid userId, IReadOnlyList<OwnershipCheckItem> deck, CancellationToken ct)
    {
        if (deck.Count == 0)
            return new ApplyToDeckResponse([], []);

        var catalog = await catalogCache.GetAsync(ct);

        var catalogByRef = new Dictionary<string, CardArtCatalogEntry>();
        foreach (var reference in deck.Select(i => i.Reference).Distinct())
        {
            if (catalog.ByReference.TryGetValue(reference, out var found))
                catalogByRef[reference] = found;
        }

        // Only entries that might actually need a fallback (tracked prints) require
        // knowing the player's owned quantity — plus, for unpinned lines, the preferred
        // prints they may be rewritten onto (even from the (infinite) default print).
        var trackedEntries = catalogByRef.Values.Where(c => !catalog.IsInfinite(c)).ToList();

        var prefsByGroup = await LoadPreferencesByGroupAsync(userId, ct);
        var unpinnedGroups = deck.Where(i => !i.Pinned && catalogByRef.ContainsKey(i.Reference))
            .Select(i => catalogByRef[i.Reference])
            .Select(c => (c.FamilyId, c.Faction, c.Rarity))
            .ToHashSet();

        var trackedRefs = trackedEntries.Select(c => c.Reference).ToList();
        // Preferred slot references (which may differ from every deck[i].Reference) need
        // their own ownership counts too, so they can fall back correctly.
        trackedRefs.AddRange(prefsByGroup
            .Where(kv => unpinnedGroups.Contains(kv.Key))
            .SelectMany(kv => kv.Value.Values));
        trackedRefs = trackedRefs.Distinct().ToList();

        var owned = trackedRefs.Count == 0
            ? new Dictionary<string, int>()
            : await db.CardOwnerships
                .Where(o => o.UserId == userId && trackedRefs.Contains(o.CardReference))
                .AsNoTracking()
                .ToDictionaryAsync(o => o.CardReference, o => o.Quantity, ct);

        // A family can span several deck lines (e.g. 1× base art + 1× alt art), so both
        // the owned copies and the preferred slots (unpinned lines) are consumed across
        // all of a group's lines rather than restarting from scratch on each one.
        var remaining = new Dictionary<string, int>(owned);
        var copiesAssignedByGroup = new Dictionary<(int, string, string), int>();

        var lines = new List<IReadOnlyList<OwnershipCheckItem>>(deck.Count);
        foreach (var requested in deck)
        {
            var item = requested with { Pinned = false };
            if (!catalogByRef.TryGetValue(item.Reference, out var entry))
            {
                lines.Add([item]); // not a catalog reference
                continue;
            }

            var groupKey = (entry.FamilyId, entry.Faction, entry.Rarity);

            // On an unpinned line, an explicit family preference always wins — even over a
            // deck line that already names the group's own (infinite) default print. A
            // pinned line was chosen for this deck and keeps its print (ownership rules below).
            if (!requested.Pinned
                && prefsByGroup.TryGetValue(groupKey, out var groupPrefs)
                && groupPrefs.Count > 0)
            {
                var preferredGroupRows = catalog.RowsByGroup[groupKey];
                var preferredDefault = catalog.DefaultRowOf(groupKey).Reference;
                var maxSlots = AltArtRules.MaxSlots(preferredGroupRows[0].CardType);
                var firstCopy = copiesAssignedByGroup.GetValueOrDefault(groupKey);
                copiesAssignedByGroup[groupKey] = Math.Min(maxSlots, firstCopy + item.Quantity);
                lines.Add(ResolvePreferredLine(item, firstCopy, preferredGroupRows, preferredDefault, groupPrefs, remaining));
                continue;
            }

            if (catalog.IsInfinite(entry))
            {
                lines.Add([item]); // untracked/always-available print, no fallback needed
                continue;
            }

            var defaultReference = catalog.DefaultRowOf(groupKey).Reference;
            // This IS already the group's default (no better fallback exists) -> nothing to rewrite.
            if (item.Reference == defaultReference)
            {
                lines.Add([item]);
                continue;
            }

            var ownedQty = remaining.GetValueOrDefault(item.Reference, 0);
            remaining[item.Reference] = Math.Max(0, ownedQty - item.Quantity);

            // Owns enough of exactly this print -> nothing to rewrite.
            if (ownedQty >= item.Quantity)
            {
                lines.Add([item]);
                continue;
            }

            var line = new List<OwnershipCheckItem>();
            if (ownedQty > 0)
                line.Add(new OwnershipCheckItem(item.Reference, ownedQty));
            line.Add(new OwnershipCheckItem(defaultReference, item.Quantity - ownedQty));
            lines.Add(line);
        }

        // Tokens are never deck cards themselves (they're created by other cards'
        // effects, never listed as an owned/played copy) — the deckbuilder never sends
        // one in the deck list, so their art always comes from the player's global
        // preference. Surfaced separately (never mixed into Lines, which stays strictly
        // positional against the input) as one line item per token the player has
        // explicitly chosen an art for, one copy per token (max 1 slot).
        var tokens = ResolveSelectedTokenItems(prefsByGroup, catalog);

        return new ApplyToDeckResponse(lines, tokens);
    }

    // Global-preference resolution for one unpinned deck line: spread its Quantity copies
    // across the family's preferred slots (one copy per slot, any copies beyond the slot
    // count pile onto the last slot — matching distributeAcrossSlots in the deckbuilder),
    // then apply the usual ownership-shortfall-falls-back-to-default rule independently to
    // each resulting (reference, quantity) pair. firstCopy is how many of the family's
    // copies earlier deck lines already took, so a family split across several lines
    // continues on the next slot instead of every line starting over at slot 1; owned
    // is likewise the stock left over by those earlier lines, and is consumed here.
    private static List<OwnershipCheckItem> ResolvePreferredLine(
        OwnershipCheckItem item, int firstCopy, List<CardArtCatalogEntry> groupRows, string defaultReference,
        Dictionary<int, string> groupPrefs, Dictionary<string, int> owned)
    {
        var rowsByRef = groupRows.ToDictionary(r => r.Reference);
        var maxSlots = AltArtRules.MaxSlots(groupRows[0].CardType);
        var slots = ResolveSlots(maxSlots, defaultReference, groupPrefs);

        var perReferenceQty = new Dictionary<string, int>();
        var remainingCopies = item.Quantity;
        for (var slotIdx = firstCopy; remainingCopies > 0 && slotIdx < slots.Count - 1; slotIdx++, remainingCopies--)
        {
            var reference = slots[slotIdx].Reference;
            perReferenceQty[reference] = perReferenceQty.GetValueOrDefault(reference) + 1;
        }
        if (remainingCopies > 0)
        {
            var lastReference = slots[^1].Reference;
            perReferenceQty[lastReference] = perReferenceQty.GetValueOrDefault(lastReference) + remainingCopies;
        }

        var result = new List<OwnershipCheckItem>();
        foreach (var (reference, quantity) in perReferenceQty)
        {
            if (!rowsByRef.TryGetValue(reference, out var row)
                || AltArtRules.IsInfinite(row)
                || reference == defaultReference)
            {
                result.Add(new OwnershipCheckItem(reference, quantity));
                continue;
            }

            var ownedQty = owned.GetValueOrDefault(reference, 0);
            owned[reference] = Math.Max(0, ownedQty - quantity);
            if (ownedQty >= quantity)
            {
                result.Add(new OwnershipCheckItem(reference, quantity));
                continue;
            }

            if (ownedQty > 0)
                result.Add(new OwnershipCheckItem(reference, ownedQty));
            result.Add(new OwnershipCheckItem(defaultReference, quantity - ownedQty));
        }

        // Merge duplicate default-reference entries that shortfalls from more than one
        // preferred slot may have produced.
        return result
            .GroupBy(l => l.Reference)
            .Select(g => new OwnershipCheckItem(g.Key, g.Sum(l => l.Quantity)))
            .ToList();
    }

    private static List<OwnershipCheckItem> ResolveSelectedTokenItems(
        Dictionary<(int, string, string), Dictionary<int, string>> prefsByGroup, CardArtCatalogSnapshot catalog)
    {
        var items = new List<OwnershipCheckItem>();
        foreach (var (groupKey, groupPrefs) in prefsByGroup)
        {
            var cardType = catalog.RowsByGroup.TryGetValue(groupKey, out var rows) ? rows[0].CardType : "";
            if (!cardType.StartsWith("TOKEN", StringComparison.Ordinal))
                continue;

            // Mana Orbs don't exist in BGA and aren't handled there, so they're never
            // added to the deck alongside the other tokens.
            if (cardType == "TOKEN_MANA")
                continue;

            // Tokens are capped at slot 1 (AltArtRules.MaxSlots), so an explicit choice
            // can only ever live there.
            if (groupPrefs.TryGetValue(1, out var chosenReference))
                items.Add(new OwnershipCheckItem(chosenReference, 1));
        }

        return items;
    }

    private async Task<Dictionary<(int, string, string), Dictionary<int, string>>> LoadPreferencesByGroupAsync(
        Guid userId, CancellationToken ct)
    {
        var prefs = await db.UserCardArtPreferences
            .Where(p => p.UserId == userId)
            .OrderBy(p => p.FamilyId)
            .ThenBy(p => p.Faction)
            .ThenBy(p => p.Rarity)
            .ThenBy(p => p.SlotIndex)
            .AsNoTracking()
            .ToListAsync(ct);

        return prefs
            .GroupBy(p => (p.FamilyId, p.Faction, p.Rarity))
            .ToDictionary(g => g.Key, g => g.ToDictionary(p => p.SlotIndex, p => p.PreferredReference));
    }

    private static List<AltArtSlotChoice> ResolveSlots(
        int maxSlots, string defaultReference, Dictionary<int, string>? explicitChoices)
    {
        var slots = new List<AltArtSlotChoice>(maxSlots);
        for (var slot = 1; slot <= maxSlots; slot++)
        {
            if (explicitChoices is not null && explicitChoices.TryGetValue(slot, out var chosen))
                slots.Add(new AltArtSlotChoice(slot, chosen, true));
            else
                slots.Add(new AltArtSlotChoice(slot, defaultReference, false));
        }
        return slots;
    }

    // The group's default art: the untracked "everyone has it" printing if the group has
    // one (there's normally at most one — see CardReferenceParser.IsAlternateArt) so new
    // players are never defaulted onto a scarce print they may own zero copies of. Only
    // when a group is made entirely of tracked/alternate prints does this fall back to
    // the earliest (lowest SortOrder) non-promo one, or the earliest overall if every
    // printing is a promo.
    internal static CardArtCatalogEntry ResolveDefaultRow(IReadOnlyList<CardArtCatalogEntry> groupRows)
    {
        var untracked = groupRows.Where(r => !CardReferenceParser.IsAlternateArt(r.Reference)).ToList();
        if (untracked.Count > 0)
            return untracked.OrderBy(r => r.SortOrder).ThenBy(r => r.Reference, StringComparer.Ordinal).First();

        var nonPromo = groupRows.Where(r => !r.IsPromo).ToList();
        var pool = nonPromo.Count > 0 ? nonPromo : groupRows;
        return pool.OrderBy(r => r.SortOrder).ThenBy(r => r.Reference, StringComparer.Ordinal).First();
    }

    private static bool MatchesNumeric(int? value, NumericFilter f)
    {
        if (f.IsEmpty) return true;
        if (value is null) return false;
        var v = value.Value;
        if (f.Exact is { } e && v != e) return false;
        if (f.Gte is { } gte && v < gte) return false;
        if (f.Lte is { } lte && v > lte) return false;
        if (f.Gt is { } gt && v <= gt) return false;
        if (f.Lt is { } lt && v >= lt) return false;
        if (f.BetweenMin is { } bmin && v < bmin) return false;
        if (f.BetweenMax is { } bmax && v > bmax) return false;
        return true;
    }
}
