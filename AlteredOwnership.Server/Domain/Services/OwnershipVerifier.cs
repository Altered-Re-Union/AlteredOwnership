using AlteredOwnership.Server.Data;
using AlteredOwnership.Server.Endpoints;
using Microsoft.EntityFrameworkCore;

namespace AlteredOwnership.Server.Domain.Services;

public class OwnershipVerifier(OwnershipDbContext db)
{
    // Returns, for the requested cards, every shortfall where the user owns fewer copies
    // than asked for. Only unique / alt-art cards are verified — commons and other freely
    // available cards are dropped up front and never reported as missing.
    public async Task<IReadOnlyList<OwnershipShortfall>> VerifyAsync(
        Guid userId, IReadOnlyList<OwnershipCheckItem> items, CancellationToken ct)
    {
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Reference))
                throw new ArgumentException("Every item must have a non-empty card reference.", nameof(items));
            if (item.Quantity < 1)
                throw new ArgumentOutOfRangeException(nameof(items), "Quantity must be at least 1.");
            if (!CardReferenceParser.IsUnique(item.Reference) && !CardReferenceParser.IsAlternateArt(item.Reference))
                continue;

            var next = totals.GetValueOrDefault(item.Reference) + item.Quantity;
            if (next > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(items), $"Total requested quantity for '{item.Reference}' exceeds maximum allowed.");
            totals[item.Reference] = next;
        }

        if (totals.Count == 0)
            return [];

        var refs = totals.Keys.ToList();
        var owned = await db.CardOwnerships
            .Where(c => c.UserId == userId && refs.Contains(c.CardReference))
            .AsNoTracking()
            .ToDictionaryAsync(c => c.CardReference, c => c.Quantity, ct);

        return totals
            .Select(r => (Reference: r.Key, Requested: (int)r.Value, Owned: owned.GetValueOrDefault(r.Key, 0)))
            .Where(x => x.Owned < x.Requested)
            .Select(x => new OwnershipShortfall(x.Reference, x.Requested, x.Owned))
            .ToList();
    }
}
