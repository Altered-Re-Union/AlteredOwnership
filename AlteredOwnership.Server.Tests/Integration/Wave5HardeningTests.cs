using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using AlteredOwnership.Server.Data;
using AlteredOwnership.Server.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AlteredOwnership.Server.Tests.Integration;

/// <summary>
/// Wave 5 regression tests covering deterministic pagination/ordering in <c>AltArtService</c>
/// and <c>CollectionReader</c> (#213-4), and backwards-compatible legacy <c>preference-mode</c>
/// vs per-line <c>Pinned</c> precedence in <c>apply-to-deck</c> (#213-5).
/// </summary>
public class Wave5HardeningTests(OwnershipApiFactory factory) : IClassFixture<OwnershipApiFactory>
{
    private const string LandmarkDefault = "ALT_ALIZE_B_LY_45_R1";
    private const string LandmarkAlt = "ALT_ALIZE_A_LY_45_R1";
    private const string Header = "card_reference;card_name;rarity;quantity\n";

    private record AltArtFamilyDto(int FamilyId, string Faction, string Rarity, string Reference, string? Name, string CardType, int? MainCost);
    private record AltArtOptionsDto(int FamilyId, string Faction, string Rarity);
    private record AltArtSearchResultDto(List<AltArtFamilyDto> Families, List<AltArtOptionsDto> Options, bool HasMore);
    private record CollectionItemDto(string Reference, int Quantity, bool IsUnique, string? Faction);
    private record CsrfDto(string Token);
    private record PreferenceModeDto(string Mode);
    private record SetPreferenceRequest(int FamilyId, string Faction, string Rarity, List<string?> SlotReferences);
    private record PinnableDeckItem(string Reference, int Quantity, bool Pinned);
    private record DeckItem(string Reference, int Quantity);
    private record ApplyToDeckDto(List<List<DeckItem>> Lines, List<DeckItem> Tokens);

    private readonly HttpClient _client = factory
        .WithWebHostBuilder(b => b.UseSetting("EquinoxImport:AllowUnencrypted", "true"))
        .CreateClient();

    [Fact]
    public async Task AltArtSearch_and_GetFamilies_order_tied_names_deterministically_across_pages()
    {
        const string user = "w5-tied-search-user";
        const string sharedName = "Wave5 Tied Chronos";

        // Seed 4 multi-art groups sharing the exact same localized name across different
        // (FamilyId, Faction, Rarity) keys, inserted deliberately out of sorted order.
        var seededEntries = new List<CardArtCatalogEntry>
        {
            CatalogEntry("ALT_W5TIE_A_OR_02_R1", 900002, "OR", "R", sharedName, 20),
            CatalogEntry("ALT_W5TIE_B_OR_02_R1", 900002, "OR", "R", sharedName, 10),

            CatalogEntry("ALT_W5TIE_A_LY_01_R1", 900001, "LY", "R", sharedName, 20),
            CatalogEntry("ALT_W5TIE_B_LY_01_R1", 900001, "LY", "R", sharedName, 10),

            CatalogEntry("ALT_W5TIE_A_AX_01_R1", 900001, "AX", "R", sharedName, 20),
            CatalogEntry("ALT_W5TIE_B_AX_01_R1", 900001, "AX", "R", sharedName, 10),

            CatalogEntry("ALT_W5TIE_A_AX_01_C", 900001, "AX", "C", sharedName, 20),
            CatalogEntry("ALT_W5TIE_B_AX_01_C", 900001, "AX", "C", sharedName, 10),
        };
        var seededRefs = seededEntries.Select(e => e.Reference).ToList();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OwnershipDbContext>();
            db.CardArtCatalog.AddRange(seededEntries);
            await db.SaveChangesAsync();
        }

        try
        {
            var expectedOrder = new (int FamilyId, string Faction, string Rarity)[]
            {
                (900001, "AX", "C"),
                (900001, "AX", "R"),
                (900001, "LY", "R"),
                (900002, "OR", "R"),
            };

            // Full unpaginated search
            using var fullReq = new HttpRequestMessage(HttpMethod.Get,
                $"/api/alt-arts/search?name={Uri.EscapeDataString(sharedName)}&locale=en&skip=0&take=25");
            fullReq.Headers.Add(TestAuthHandler.UserHeader, user);
            using var fullRes = await _client.SendAsync(fullReq);
            fullRes.EnsureSuccessStatusCode();
            var full = (await fullRes.Content.ReadFromJsonAsync<AltArtSearchResultDto>())!;
            Assert.False(full.HasMore);
            Assert.Equal(expectedOrder, full.Families.Select(f => (f.FamilyId, f.Faction, f.Rarity)).ToArray());

            // Paginate with take=1 and take=2: zero duplicates, zero skips, exact tie-breaker order.
            foreach (var pageSize in new[] { 1, 2 })
            {
                var collected = new List<(int FamilyId, string Faction, string Rarity)>();
                var skip = 0;
                while (true)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get,
                        $"/api/alt-arts/search?name={Uri.EscapeDataString(sharedName)}&locale=en&skip={skip}&take={pageSize}");
                    req.Headers.Add(TestAuthHandler.UserHeader, user);
                    using var res = await _client.SendAsync(req);
                    res.EnsureSuccessStatusCode();
                    var page = (await res.Content.ReadFromJsonAsync<AltArtSearchResultDto>())!;
                    collected.AddRange(page.Families.Select(f => (f.FamilyId, f.Faction, f.Rarity)));
                    if (!page.HasMore) break;
                    skip += pageSize;
                }

                Assert.Equal(expectedOrder, collected.ToArray());
            }

            // GetFamiliesAsync also returns deterministic (FamilyId, Faction, Rarity) order.
            using var famReq = new HttpRequestMessage(HttpMethod.Get,
                $"/api/alt-arts/families?name={Uri.EscapeDataString(sharedName)}&locale=en");
            famReq.Headers.Add(TestAuthHandler.UserHeader, user);
            using var famRes = await _client.SendAsync(famReq);
            famRes.EnsureSuccessStatusCode();
            var families = (await famRes.Content.ReadFromJsonAsync<List<AltArtFamilyDto>>())!;
            Assert.Equal(expectedOrder, families.Select(f => (f.FamilyId, f.Faction, f.Rarity)).ToArray());
        }
        finally
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OwnershipDbContext>();
            await db.CardArtCatalog.Where(c => seededRefs.Contains(c.Reference)).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Collection_returns_items_in_deterministic_CardReference_order_with_and_without_filters()
    {
        const string user = "w5-collection-order-user";
        var cardRefs = new[]
        {
            "ALT_W5ORD_B_OR_03_C",
            "ALT_W5ORD_B_AX_02_C",
            "ALT_W5ORD_B_LY_01_C",
            "ALT_W5ORD_B_AX_01_C",
            "ALT_W5ORD_B_MU_04_C",
        };
        var cataloguedRefs = cardRefs.Take(4).ToArray(); // Leave MU_04 uncatalogued to test LEFT JOIN too.

        Guid userId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OwnershipDbContext>();
            var entity = new User { Id = Guid.NewGuid(), KeycloakId = user, CreatedAt = DateTimeOffset.UtcNow };
            db.Users.Add(entity);
            userId = entity.Id;

            foreach (var r in cataloguedRefs)
            {
                var faction = r.Split('_')[3];
                db.Cards.Add(new Card
                {
                    Reference = r,
                    Set = "W5ORD",
                    Faction = faction,
                    Rarity = "C",
                    CardType = "CHARACTER",
                    Variation = "REGULAR",
                    Name = new Dictionary<string, string> { ["en"] = $"Card {r}" },
                });
            }

            foreach (var r in cardRefs)
            {
                db.CardOwnerships.Add(new CardOwnership
                {
                    UserId = userId,
                    CardReference = r,
                    Quantity = 1,
                    IsUnique = false,
                });
            }
            await db.SaveChangesAsync();
        }

        try
        {
            var expectedAll = cardRefs.OrderBy(r => r, StringComparer.Ordinal).ToArray();
            var expectedAx = new[] { "ALT_W5ORD_B_AX_01_C", "ALT_W5ORD_B_AX_02_C" };

            // Unfiltered (LEFT JOIN) repeated calls must return exact ascending CardReference order.
            for (var i = 0; i < 3; i++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "/api/collection?locale=en");
                req.Headers.Add(TestAuthHandler.UserHeader, user);
                using var res = await _client.SendAsync(req);
                res.EnsureSuccessStatusCode();
                var items = (await res.Content.ReadFromJsonAsync<List<CollectionItemDto>>())!;
                Assert.Equal(expectedAll, items.Select(x => x.Reference).ToArray());
            }

            // Filtered (INNER JOIN) must also return exact ascending CardReference order.
            using var axReq = new HttpRequestMessage(HttpMethod.Get, "/api/collection?faction[]=AX&locale=en");
            axReq.Headers.Add(TestAuthHandler.UserHeader, user);
            using var axRes = await _client.SendAsync(axReq);
            axRes.EnsureSuccessStatusCode();
            var axItems = (await axRes.Content.ReadFromJsonAsync<List<CollectionItemDto>>())!;
            Assert.Equal(expectedAx, axItems.Select(x => x.Reference).ToArray());
        }
        finally
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OwnershipDbContext>();
            await db.CardOwnerships.Where(o => o.UserId == userId).ExecuteDeleteAsync();
            await db.Cards.Where(c => cataloguedRefs.Contains(c.Reference)).ExecuteDeleteAsync();
            await db.Users.Where(u => u.Id == userId).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task ApplyToDeck_uses_per_line_Pinned_identically_in_both_legacy_PerDeck_and_Global_modes()
    {
        const string user = "w5-legacy-mode-parity-user";

        // Import 3 copies of LandmarkAlt so global preferences are fully owned.
        var csrf = await FetchCsrfAsync(user);
        var csv = "\"2026-05-22 10:00:00\";;;\n"
            + Header
            + $"{LandmarkAlt};Icebound Tundra;Rare;3\n"
            + $"SALT_{user};Salt;Commun;1\n";
        using (var importReq = new HttpRequestMessage(HttpMethod.Post, "/api/collection/import") { Content = BuildImport(csv) })
        {
            importReq.Headers.Add("X-CSRF-TOKEN", csrf);
            importReq.Headers.Add(TestAuthHandler.UserHeader, user);
            using var importRes = await _client.SendAsync(importReq);
            importRes.EnsureSuccessStatusCode();
        }

        // Set global preference: slot 1 = LandmarkAlt, slots 2-3 = default.
        using (var prefReq = new HttpRequestMessage(HttpMethod.Put, "/api/alt-arts/preferences")
        {
            Content = JsonContent.Create(new SetPreferenceRequest(4, "LY", "R", [LandmarkAlt, null, null])),
        })
        {
            prefReq.Headers.Add("X-CSRF-TOKEN", csrf);
            prefReq.Headers.Add(TestAuthHandler.UserHeader, user);
            using var prefRes = await _client.SendAsync(prefReq);
            prefRes.EnsureSuccessStatusCode();
        }

        var deck = new List<PinnableDeckItem>
        {
            new(LandmarkDefault, 2, Pinned: false), // unpinned -> gets global preference (1 alt + 1 default)
            new(LandmarkDefault, 1, Pinned: true),  // pinned -> keeps deck print (1 default)
        };

        async Task<ApplyToDeckDto> RunInModeAsync(string mode)
        {
            using var setModeReq = new HttpRequestMessage(HttpMethod.Put, "/api/alt-arts/preference-mode")
            {
                Content = JsonContent.Create(new { mode }),
            };
            setModeReq.Headers.Add("X-CSRF-TOKEN", csrf);
            setModeReq.Headers.Add(TestAuthHandler.UserHeader, user);
            using var setModeRes = await _client.SendAsync(setModeReq);
            Assert.Equal(HttpStatusCode.NoContent, setModeRes.StatusCode);

            using var getModeReq = new HttpRequestMessage(HttpMethod.Get, "/api/alt-arts/preference-mode");
            getModeReq.Headers.Add(TestAuthHandler.UserHeader, user);
            using var getModeRes = await _client.SendAsync(getModeReq);
            getModeRes.EnsureSuccessStatusCode();
            Assert.Equal(mode, (await getModeRes.Content.ReadFromJsonAsync<PreferenceModeDto>())!.Mode);

            using var applyReq = new HttpRequestMessage(HttpMethod.Post, "/api/alt-arts/apply-to-deck")
            {
                Content = JsonContent.Create(deck),
            };
            applyReq.Headers.Add(TestAuthHandler.UserHeader, user);
            using var applyRes = await _client.SendAsync(applyReq);
            applyRes.EnsureSuccessStatusCode();
            return (await applyRes.Content.ReadFromJsonAsync<ApplyToDeckDto>())!;
        }

        var perDeckResult = await RunInModeAsync("PerDeck");
        var globalResult = await RunInModeAsync("Global");

        foreach (var result in new[] { perDeckResult, globalResult })
        {
            Assert.Equal(2, result.Lines.Count);
            Assert.Contains(result.Lines[0], i => i.Reference == LandmarkAlt && i.Quantity == 1);
            Assert.Contains(result.Lines[0], i => i.Reference == LandmarkDefault && i.Quantity == 1);
            Assert.Equal(new DeckItem(LandmarkDefault, 1), Assert.Single(result.Lines[1]));
        }
    }

    private async Task<string> FetchCsrfAsync(string user)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/auth/csrf");
        req.Headers.Add(TestAuthHandler.UserHeader, user);
        using var res = await _client.SendAsync(req);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<CsrfDto>())!.Token;
    }

    private static MultipartFormDataContent BuildImport(string csv)
    {
        using var zipStream = new MemoryStream();
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("clear/collection.csv");
            using var entryStream = entry.Open();
            entryStream.Write(Encoding.UTF8.GetBytes(csv));
        }

        var content = new MultipartFormDataContent();
        var zipContent = new ByteArrayContent(zipStream.ToArray());
        zipContent.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        content.Add(zipContent, "file", "collection.zip");
        content.Add(new StringContent("true"), "termsAccepted");
        return content;
    }

    private static CardArtCatalogEntry CatalogEntry(
        string reference, int familyId, string faction, string rarity, string nameEn, int sortOrder) => new()
        {
            Reference = reference,
            FamilyId = familyId,
            Faction = faction,
            Rarity = rarity,
            Set = "W5TIE",
            CardType = "CHARACTER",
            IsPromo = false,
            SortOrder = sortOrder,
            MainCost = 3,
            FamilyName = new Dictionary<string, string> { ["en"] = nameEn },
        };
}
