using System.Text.Json;
using AlteredOwnership.Server.Data;
using AlteredOwnership.Server.Data.Entities;
using AlteredOwnership.Server.Domain.Boosters;
using AlteredOwnership.Server.Domain.Events;
using AlteredOwnership.Server.Infrastructure.EventSourcing;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AlteredOwnership.Server.Domain.Services;

public class UnknownBoosterTypeException(string boosterTypeKey)
    : Exception($"Unknown booster type '{boosterTypeKey}'.")
{
    public string BoosterTypeKey { get; } = boosterTypeKey;
}

public class NoBoosterAvailableException(string boosterTypeKey)
    : Exception($"No unopened booster of type '{boosterTypeKey}' available.")
{
    public string BoosterTypeKey { get; } = boosterTypeKey;
}

public class BoosterService(EventAppender appender, OwnershipDbContext db, UniqueStockService stock, ProjectionReconciler reconciler)
{
    // Opens `quantity` boosters of one type for one user as a single all-or-nothing
    // event: every card drawn (and the whole booster-count decrement) lands in one
    // BoosterOpenedEvent, never one event per booster or per card. Acquires the user's
    // event-stream advisory lock and validates owned inventory BEFORE drawing any cards
    // so concurrent opens serialize cleanly and over-opens fail fast without wasting work.
    public async Task<IReadOnlyList<string>> OpenAsync(Guid userId, string boosterTypeKey, int quantity, CancellationToken ct)
    {
        if (quantity < 1)
            throw new ArgumentOutOfRangeException(nameof(quantity), "Quantity must be at least 1.");

        var type = BoosterCatalog.Find(boosterTypeKey) ?? throw new UnknownBoosterTypeException(boosterTypeKey);

        try
        {
            return await appender.RunInTransactionAsync(async (batch, c) =>
            {
                await batch.LockUserAsync(userId, c);

                var ownedQuantity = await db.BoosterInventories
                    .Where(b => b.UserId == userId && b.BoosterTypeKey == boosterTypeKey)
                    .Select(b => (int?)b.Quantity)
                    .FirstOrDefaultAsync(c) ?? 0;
                if (ownedQuantity < quantity)
                    throw new NoBoosterAvailableException(boosterTypeKey);

                var cardReferences = new List<string>(quantity);
                for (var i = 0; i < quantity; i++)
                {
                    // Alt art pool: unlimited copies of a fixed set of printings, so a
                    // uniform pick needs no stock reservation — unlike a unique, the same
                    // reference can be drawn again by anyone at any time.
                    var reference = type.DrawAltArt(Random.Shared)
                        ?? await stock.ReserveRandomAsync(type.Set, type.Faction, c);
                    cardReferences.Add(reference);
                }

                var payload = BoosterOpenedEvent.Build(boosterTypeKey, quantity, cardReferences);
                var newEvent = new OwnershipEvent
                {
                    UserId = userId,
                    Kind = BoosterOpenedEvent.Kind,
                    Payload = JsonSerializer.SerializeToDocument(payload),
                    PayloadHash = null,
                    ExportedAt = DateTimeOffset.UtcNow,
                };
                await batch.AppendAsync(newEvent, (expected, c2) => reconciler.ReconcileAsync(userId, expected, c2), c);
                return (IReadOnlyList<string>)cardReferences;
            }, ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: "23514", ConstraintName: "CK_BoosterInventories_QuantityNonNegative" })
        {
            db.ChangeTracker.Clear();
            throw new NoBoosterAvailableException(boosterTypeKey);
        }
    }
}
