using System.IO.Compression;
using System.Security.Cryptography;
using AlteredOwnership.Server.Domain;
using AlteredOwnership.Server.Domain.Events;
using AlteredOwnership.Server.Domain.Services;
using AlteredOwnership.Server.Infrastructure.Auth;
using AlteredOwnership.Server.Infrastructure.Crypto;
using AlteredOwnership.Server.Infrastructure.EventSourcing;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;

namespace AlteredOwnership.Server.Endpoints;

// One owned card with its catalog metadata resolved to the requested locale (all card
// fields null when the card isn't catalogued yet).
public record CardCollectionItemResponse(
    string Reference, int Quantity, bool IsUnique,
    string? Name, string? ImagePath,
    string? Set, string? Faction, string? Rarity, string? CardType,
    string? Variation, IReadOnlyList<string>? SubTypes,
    bool? IsBanned, bool? IsSuspended,
    int? MainCost, int? RecallCost, int? Forest, int? Mountain, int? Ocean);

// One requested card and how many copies the caller needs.
// Pinned (apply-to-deck only, optional, never echoed back): this print was chosen for this
// deck specifically (a DeckApi altArtOverrides entry, or an alt-art reference stored in the
// deck list), so the player's global preferences don't replace it; ownership still applies
// (copies not owned fall back to the family's default art).
public record OwnershipCheckItem(
    string Reference,
    int Quantity,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool Pinned = false);

// A card the caller asked for but owns too few of (Owned < Requested).
public record OwnershipShortfall(string Reference, int Requested, int Owned);

public static class CollectionEndpoints
{
    public const int MaxVerifyItems = 500;
    public const int MaxUncompressedEntryBytes = 16 * 1024 * 1024; // 16 MiB

    private sealed class RequireAntiforgeryMetadata : IAntiforgeryMetadata
    {
        public static readonly RequireAntiforgeryMetadata Instance = new();
        public bool RequiresValidation => true;
    }

    public static IEndpointRouteBuilder MapCollectionEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/collection");

        group.MapGet("", async (
            CollectionQuery query,
            string? locale,
            CurrentUserAccessor currentUser,
            CollectionReader reader,
            CardMetadataBackfiller backfiller,
            CancellationToken ct) =>
        {
            var userId = await currentUser.GetOrProvisionInternalIdAsync(ct);
            // Best-effort catch-up for anything the import-time / open-time backfill missed
            // (e.g. a reference the external catalog didn't have yet at the time), so the
            // collection view doesn't keep showing a bare reference instead of the card's
            // real name/image/stats until the hourly job gets to it. A no-op query when
            // nothing's missing.
            await backfiller.BackfillAsync(userId, ct);
            var loc = string.IsNullOrWhiteSpace(locale) ? "en" : locale;
            return Results.Ok(await reader.GetCollectionAsync(userId, query, loc, ct));
        })
        .RequireAuthorization(AuthConstants.ReadPolicy)
        .RequireCors(AuthConstants.PublicReadCorsPolicy);

        group.MapPost("verify-ownership", async (
            List<OwnershipCheckItem?>? items,
            CurrentUserAccessor currentUser,
            OwnershipVerifier verifier,
            CancellationToken ct) =>
        {
            if (items is null)
                return Results.BadRequest("A list of items is required.");
            if (items.Count > MaxVerifyItems)
                return Results.BadRequest($"At most {MaxVerifyItems} items may be verified per request.");

            var validated = new List<OwnershipCheckItem>(items.Count);
            var totalsByRef = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                if (item is null || string.IsNullOrWhiteSpace(item.Reference))
                    return Results.BadRequest("Every item must have a non-empty card reference.");
                if (item.Quantity < 1)
                    return Results.BadRequest("Quantity must be at least 1.");

                var nextTotal = totalsByRef.GetValueOrDefault(item.Reference) + item.Quantity;
                if (nextTotal > int.MaxValue)
                    return Results.BadRequest($"Total requested quantity for '{item.Reference}' exceeds maximum allowed.");
                totalsByRef[item.Reference] = nextTotal;
                validated.Add(item);
            }

            var userId = await currentUser.GetOrProvisionInternalIdAsync(ct);
            return Results.Ok(await verifier.VerifyAsync(userId, validated, ct));
        })
        .RequireAuthorization(AuthConstants.ReadPolicy)
        // Read-only check, no state change: exempt from the global CSRF gate so the SPA
        // can call it without first fetching an antiforgery token.
        .DisableAntiforgery();

        // Binds HttpRequest manually rather than IFormFile/[FromForm] so ConsumesMatcherPolicy
        // does not short-circuit non-multipart requests with 415 before Cookie auth returns 401/403.
        group.MapPost("import", async (
            HttpRequest httpRequest,
            CurrentUserAccessor currentUser,
            CollectionImporter importer,
            CardMetadataBackfiller backfiller,
            IOptions<EquinoxImportOptions> importOptions,
            CancellationToken ct) =>
        {
            var antiforgeryFeature = httpRequest.HttpContext.Features.Get<IAntiforgeryValidationFeature>();
            if (antiforgeryFeature is { IsValid: false })
                return Results.BadRequest("Invalid antiforgery token.");

            if (!httpRequest.HasFormContentType)
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);

            IFormCollection form;
            try
            {
                form = await httpRequest.ReadFormAsync(ct);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or BadHttpRequestException)
            {
                return Results.BadRequest("Invalid multipart form payload.");
            }

            if (!bool.TryParse(form["termsAccepted"], out var termsAccepted) || !termsAccepted)
                return Results.BadRequest("Terms must be accepted to import.");

            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest("Uploaded file is empty.");

            var allowUnencrypted = importOptions.Value.AllowUnencrypted;
            byte[]? decryptionKey = null;
            if (!allowUnencrypted)
            {
                var keyHex = importOptions.Value.DecryptionKeyHex;
                if (string.IsNullOrWhiteSpace(keyHex))
                    return Results.Problem(
                        "Collection import decryption is not configured.",
                        statusCode: StatusCodes.Status503ServiceUnavailable);

                try
                {
                    decryptionKey = Convert.FromHexString(keyHex.Trim());
                }
                catch (FormatException)
                {
                    return Results.Problem(
                        "Collection import decryption is not configured.",
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                if (decryptionKey.Length != SecretBoxFile.KeySize)
                    return Results.Problem(
                        "Collection import decryption is not configured.",
                        statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            EquinoxCsvParser.ParseResult parsed;
            try
            {
                await using var fileStream = file.OpenReadStream();
                using var archive = new ZipArchive(fileStream, ZipArchiveMode.Read);

                var entryName = allowUnencrypted ? "clear/collection.csv" : "encrypted/collection.csv.enc";
                var entry = archive.Entries.FirstOrDefault(e =>
                    string.Equals(e.FullName, entryName, StringComparison.OrdinalIgnoreCase));
                if (entry is null)
                    return Results.BadRequest($"Archive does not contain {entryName}.");

                if (entry.Length > MaxUncompressedEntryBytes)
                    return Results.BadRequest($"Collection file exceeds the maximum allowed size of {MaxUncompressedEntryBytes} bytes.");

                byte[]? entryBytes;
                await using (var entryStream = entry.Open())
                {
                    entryBytes = await ReadBoundedAsync(entryStream, MaxUncompressedEntryBytes, ct);
                }

                if (entryBytes is null)
                    return Results.BadRequest($"Collection file exceeds the maximum allowed size of {MaxUncompressedEntryBytes} bytes.");

                var csvBytes = allowUnencrypted
                    ? entryBytes
                    : SecretBoxFile.Decrypt(entryBytes, decryptionKey!);

                using var csvStream = new MemoryStream(csvBytes);
                parsed = await EquinoxCsvParser.ParseAsync(csvStream, ct);
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException or EndOfStreamException)
            {
                return Results.BadRequest("Uploaded file is not a valid .zip archive.");
            }
            catch (CryptographicException)
            {
                return Results.BadRequest("Could not decrypt the collection file.");
            }
            catch (FormatException ex)
            {
                return Results.BadRequest(ex.Message);
            }

            var userId = await currentUser.GetOrProvisionInternalIdAsync(ct);
            var payload = EquinoxImportEvent.Build(
                termsAccepted,
                parsed.Rows.Select(r => new EquinoxImportEvent.PayloadV1.Item(r.Reference, r.Quantity)).ToList());

            try
            {
                await importer.ImportAsync(userId, payload, parsed.ExportedAt, ct);
            }
            catch (DuplicateImportException)
            {
                return Results.Text("Cet export a déjà été importé.", "text/plain", null, StatusCodes.Status409Conflict);
            }
            catch (DuplicateUniquesException ex)
            {
                var refs = string.Join(", ", ex.References);
                return Results.Text(
                    $"Les uniques suivantes ont déjà été importées : {refs}",
                    "text/plain", null, StatusCodes.Status409Conflict);
            }
            catch (ConflictingUniquesException ex)
            {
                var refs = string.Join(", ", ex.References);
                return Results.Text(
                    $"Les uniques suivantes appartiennent déjà à un autre joueur : {refs}",
                    "text/plain", null, StatusCodes.Status409Conflict);
            }

            // Import committed: backfill catalog metadata for any newly-owned references
            // (best-effort, outside the event transaction).
            await backfiller.BackfillAsync(userId, ct);

            return Results.NoContent();
        })
        .RequireAuthorization(AuthConstants.WritePolicy)
        .WithMetadata(RequireAntiforgeryMetadata.Instance);

        return routes;
    }

    internal static async Task<byte[]?> ReadBoundedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        long totalRead = 0;

        while (true)
        {
            var remaining = maxBytes - totalRead;
            var toRead = (int)Math.Min(chunk.Length, remaining + 1);
            var read = await stream.ReadAsync(chunk.AsMemory(0, toRead), ct);
            if (read == 0)
                return buffer.ToArray();

            totalRead += read;
            if (totalRead > maxBytes)
                return null;

            buffer.Write(chunk, 0, read);
        }
    }
}
