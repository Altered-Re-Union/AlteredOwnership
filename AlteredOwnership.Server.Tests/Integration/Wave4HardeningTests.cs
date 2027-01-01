using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using AlteredOwnership.Server.Data;
using AlteredOwnership.Server.Data.Entities;
using AlteredOwnership.Server.Domain.Services;
using AlteredOwnership.Server.Endpoints;
using AlteredOwnership.Server.Infrastructure.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AlteredOwnership.Server.Tests.Integration;

public class Wave4HardeningTests : IClassFixture<OwnershipApiFactory>
{
    private record CsrfDto(string Token);
    private record BoosterInventoryDto(string BoosterTypeKey, string Name, string? ImagePath, int Quantity);
    private record CardOwnershipDto(string Reference, int Quantity);
    private record EventSummaryDto(long Id, string Name, string Kind, int CardsReceived, int CardsGiven, int BoostersReceived, int BoostersGiven);
    private record AltArtSearchResultDto(List<object> Families, List<object> Options, bool HasMore);

    private const string AdminUser = "w4-hardening-admin";
    private const string RewardCardRef = "ALT_ALIZE_B_AX_91_C";
    private const string RewardUniqueRef = "ALT_ALIZE_B_AX_92_U_99";

    private readonly OwnershipApiFactory _factory;
    private readonly StubKeycloakAdminClient _keycloak = new StubKeycloakAdminClient()
        .KnownUser("w4-reward-target", email: "w4@example.com", pseudo: "W4Target")
        .KnownUser("w4-reward-overflow-target", email: "w4ovf@example.com", pseudo: "W4OverflowTarget")
        .KnownUser("w4-provision-race-target", email: "race@example.com", pseudo: "W4RaceTarget");
    private readonly HttpClient _client;
    private readonly HttpClient _unencryptedClient;
    private readonly HttpClient _unconfiguredKeyClient;

    public Wave4HardeningTests(OwnershipApiFactory factory)
    {
        _factory = factory;
        _client = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IKeycloakAdminClient>();
            services.AddSingleton<IKeycloakAdminClient>(_keycloak);
        })).CreateClient();

        _unencryptedClient = factory
            .WithWebHostBuilder(b => b.UseSetting("EquinoxImport:AllowUnencrypted", "true"))
            .CreateClient();

        _unconfiguredKeyClient = factory
            .WithWebHostBuilder(b =>
            {
                b.UseSetting("EquinoxImport:AllowUnencrypted", "false");
                b.UseSetting("EquinoxImport:DecryptionKeyHex", "");
            })
            .CreateClient();

        SeedFixturesAsync().GetAwaiter().GetResult();
    }

    private async Task SeedFixturesAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OwnershipDbContext>();

        if (!await db.Users.AnyAsync(u => u.KeycloakId == AdminUser))
        {
            db.Users.Add(new User
            {
                Id = Guid.NewGuid(),
                KeycloakId = AdminUser,
                Role = UserRole.Admin,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        if (!await db.CardArtCatalog.AnyAsync(c => c.Reference == RewardCardRef))
        {
            db.CardArtCatalog.Add(new CardArtCatalogEntry
            {
                Reference = RewardCardRef,
                FamilyId = -42,
                CardType = "Character",
                Faction = "AX",
                Rarity = "C",
                Set = "ALIZE",
            });
        }

        if (!await db.UniqueCardStock.AnyAsync(u => u.CardReference == RewardUniqueRef))
        {
            db.UniqueCardStock.Add(new UniqueCardStock
            {
                CardReference = RewardUniqueRef,
                Set = "ALIZE",
                Faction = "AX",
            });
        }

        await db.SaveChangesAsync();
    }

    private static async Task<string> FetchCsrfAsync(HttpClient client, string user)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/auth/csrf");
        req.Headers.Add(TestAuthHandler.UserHeader, user);
        using var res = await client.SendAsync(req);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<CsrfDto>())!.Token;
    }

    private async Task<Guid> SeedUserAsync(string keycloakId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OwnershipDbContext>();
        var user = new User { Id = Guid.NewGuid(), KeycloakId = keycloakId, CreatedAt = DateTimeOffset.UtcNow };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    private async Task GrantBoosterAsync(Guid userId, string boosterTypeKey, int quantity)
    {
        using var scope = _factory.Services.CreateScope();
        var rewards = scope.ServiceProvider.GetRequiredService<RewardService>();
        await rewards.RewardBatchAsync([userId], [], [(boosterTypeKey, quantity)], "Wave 4 grant", CancellationToken.None);
    }

    [Fact]
    public async Task Concurrent_alt_art_booster_opens_serialize_with_exact_200_and_409_counts()
    {
        const string user = "w4-concurrent-alt-booster-user";
        var userId = await SeedUserAsync(user);
        await GrantBoosterAsync(userId, "ALT_RANDOM_EOLECB", 3);

        var csrf = await FetchCsrfAsync(_client, user);
        var tasks = Enumerable.Range(0, 6).Select(_ =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/boosters/ALT_RANDOM_EOLECB/open")
            {
                Content = JsonContent.Create(new { quantity = 1 }),
            };
            req.Headers.Add("X-CSRF-TOKEN", csrf);
            req.Headers.Add(TestAuthHandler.UserHeader, user);
            return _client.SendAsync(req);
        }).ToArray();

        var responses = await Task.WhenAll(tasks);

        Assert.All(responses, r => Assert.True((int)r.StatusCode < 500, $"Unexpected status {r.StatusCode}"));
        Assert.Equal(3, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(3, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));

        using var invReq = new HttpRequestMessage(HttpMethod.Get, "/api/boosters");
        invReq.Headers.Add(TestAuthHandler.UserHeader, user);
        using var invRes = await _client.SendAsync(invReq);
        invRes.EnsureSuccessStatusCode();
        var inventory = (await invRes.Content.ReadFromJsonAsync<List<BoosterInventoryDto>>())!;
        Assert.Empty(inventory);

        using var colReq = new HttpRequestMessage(HttpMethod.Get, "/api/collection");
        colReq.Headers.Add(TestAuthHandler.UserHeader, user);
        using var colRes = await _client.SendAsync(colReq);
        colRes.EnsureSuccessStatusCode();
        var collection = (await colRes.Content.ReadFromJsonAsync<List<CardOwnershipDto>>())!;
        Assert.Equal(3, collection.Sum(c => c.Quantity));

        using var histReq = new HttpRequestMessage(HttpMethod.Get, "/api/history");
        histReq.Headers.Add(TestAuthHandler.UserHeader, user);
        using var histRes = await _client.SendAsync(histReq);
        histRes.EnsureSuccessStatusCode();
        var history = (await histRes.Content.ReadFromJsonAsync<List<EventSummaryDto>>())!;
        Assert.Equal(4, history.Count); // 1 grant + 3 opens
    }

    [Fact]
    public async Task Concurrent_unique_booster_opens_serialize_with_exact_1_ok_and_3_conflict()
    {
        const string user = "w4-concurrent-unique-booster-user";
        var userId = await SeedUserAsync(user);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OwnershipDbContext>();
            for (var i = 1; i <= 4; i++)
            {
                db.UniqueCardStock.Add(new UniqueCardStock
                {
                    CardReference = $"ALT_W4RACE_B_OR_01_U_{i}",
                    Set = "W4SET",
                    Faction = "OR",
                    IsDistributed = false,
                });
            }
            await db.SaveChangesAsync();
        }

        await GrantBoosterAsync(userId, "UNIQUE_RANDOM_ORDIS", 1);

        var csrf = await FetchCsrfAsync(_client, user);
        var tasks = Enumerable.Range(0, 4).Select(_ =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/boosters/UNIQUE_RANDOM_ORDIS/open")
            {
                Content = JsonContent.Create(new { quantity = 1 }),
            };
            req.Headers.Add("X-CSRF-TOKEN", csrf);
            req.Headers.Add(TestAuthHandler.UserHeader, user);
            return _client.SendAsync(req);
        }).ToArray();

        var responses = await Task.WhenAll(tasks);

        Assert.All(responses, r => Assert.True((int)r.StatusCode < 500, $"Unexpected status {r.StatusCode}"));
        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(3, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OwnershipDbContext>();
            var distributedCount = await db.UniqueCardStock
                .CountAsync(s => s.CardReference.StartsWith("ALT_W4RACE_B_OR_") && s.IsDistributed);
            Assert.Equal(1, distributedCount);
        }
    }

    [Fact]
    public async Task Parallel_first_visit_requests_for_brand_new_user_all_return_200()
    {
        const string brandNewUser = "w4-brand-new-parallel-user";
        var urls = new[]
        {
            "/api/collection",
            "/api/boosters",
            "/api/history",
            "/api/alt-arts/preference-mode",
            "/api/collection",
            "/api/boosters",
            "/api/history",
            "/api/alt-arts/preference-mode",
        };

        var tasks = urls.Select(url =>
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add(TestAuthHandler.UserHeader, brandNewUser);
            return _client.SendAsync(req);
        }).ToArray();

        var responses = await Task.WhenAll(tasks);
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OwnershipDbContext>();
        var userCount = await db.Users.CountAsync(u => u.KeycloakId == brandNewUser);
        Assert.Equal(1, userCount);
    }

    [Fact]
    public async Task Parallel_UserProvisioningService_ResolveOrCreate_returns_same_user_id()
    {
        const string targetKeycloakId = "w4-provision-race-target";

        var tasks = Enumerable.Range(0, 6).Select(async _ =>
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OwnershipDbContext>();
            var time = scope.ServiceProvider.GetRequiredService<TimeProvider>();
            var svc = new UserProvisioningService(db, _keycloak, time);
            return await svc.ResolveOrCreateAsync(targetKeycloakId, CancellationToken.None);
        }).ToArray();

        var ids = await Task.WhenAll(tasks);
        Assert.Single(ids.Distinct());
    }

    [Theory]
    [InlineData("""{"keycloakUserIds":null,"acquiredFrom":"Test","cards":[],"boosters":[{"boosterTypeKey":"UNIQUE_RANDOM","quantity":1}]}""")]
    [InlineData("""{"keycloakUserIds":["w4-reward-target"],"acquiredFrom":"Test","cards":null,"boosters":[{"boosterTypeKey":"UNIQUE_RANDOM","quantity":1}]}""")]
    [InlineData("""{"keycloakUserIds":["w4-reward-target"],"acquiredFrom":"Test","cards":[{"cardReference":"ALT_ALIZE_B_AX_91_C","quantity":1}],"boosters":null}""")]
    [InlineData("""{"keycloakUserIds":["w4-reward-target"],"acquiredFrom":"Test","cards":[null],"boosters":[]}""")]
    [InlineData("""{"keycloakUserIds":["w4-reward-target"],"acquiredFrom":"Test","cards":[],"boosters":[null]}""")]
    [InlineData("""{"keycloakUserIds":[null],"acquiredFrom":"Test","cards":[],"boosters":[{"boosterTypeKey":"UNIQUE_RANDOM","quantity":1}]}""")]
    [InlineData("""{"keycloakUserIds":["   "],"acquiredFrom":"Test","cards":[],"boosters":[{"boosterTypeKey":"UNIQUE_RANDOM","quantity":1}]}""")]
    [InlineData("""{"keycloakUserIds":["w4-reward-target"],"acquiredFrom":null,"cards":[],"boosters":[{"boosterTypeKey":"UNIQUE_RANDOM","quantity":1}]}""")]
    [InlineData("""{"keycloakUserIds":["w4-reward-target"],"acquiredFrom":"   ","cards":[],"boosters":[{"boosterTypeKey":"UNIQUE_RANDOM","quantity":1}]}""")]
    [InlineData("""{"keycloakUserIds":["w4-reward-target"],"acquiredFrom":"Test","cards":[],"boosters":[{"boosterTypeKey":"UNIQUE_RANDOM","quantity":2147483647},{"boosterTypeKey":"UNIQUE_RANDOM","quantity":1}]}""")]
    [InlineData("""{"keycloakUserIds":["w4-reward-target"],"acquiredFrom":"Test","cards":[{"cardReference":"ALT_ALIZE_B_AX_91_C","quantity":2147483647},{"cardReference":"ALT_ALIZE_B_AX_91_C","quantity":1}],"boosters":[]}""")]
    [InlineData("""{"keycloakUserIds":["w4-reward-target"],"acquiredFrom":"Test","cards":[{"cardReference":"ALT_ALIZE_B_AX_92_U_99","quantity":1},{"cardReference":"ALT_ALIZE_B_AX_92_U_99","quantity":1}],"boosters":[]}""")]
    public async Task Admin_rewards_rejects_null_blank_and_overflowing_payloads_with_400(string rawJson)
    {
        var csrf = await FetchCsrfAsync(_client, AdminUser);
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/admin/rewards")
        {
            Content = new StringContent(rawJson, Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("X-CSRF-TOKEN", csrf);
        req.Headers.Add(TestAuthHandler.UserHeader, AdminUser);

        using var res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Admin_rewards_rejects_cumulative_overflow_across_separate_requests_with_400()
    {
        var csrf = await FetchCsrfAsync(_client, AdminUser);

        using (var first = new HttpRequestMessage(HttpMethod.Post, "/api/admin/rewards")
        {
            Content = JsonContent.Create(new
            {
                keycloakUserIds = new[] { "w4-reward-overflow-target" },
                acquiredFrom = "Huge grant 1",
                cards = Array.Empty<object>(),
                boosters = new[] { new { boosterTypeKey = "UNIQUE_RANDOM", quantity = int.MaxValue } },
            }),
        })
        {
            first.Headers.Add("X-CSRF-TOKEN", csrf);
            first.Headers.Add(TestAuthHandler.UserHeader, AdminUser);
            using var firstRes = await _client.SendAsync(first);
            Assert.Equal(HttpStatusCode.NoContent, firstRes.StatusCode);
        }

        using (var second = new HttpRequestMessage(HttpMethod.Post, "/api/admin/rewards")
        {
            Content = JsonContent.Create(new
            {
                keycloakUserIds = new[] { "w4-reward-overflow-target" },
                acquiredFrom = "Overflow grant 2",
                cards = Array.Empty<object>(),
                boosters = new[] { new { boosterTypeKey = "UNIQUE_RANDOM", quantity = 1 } },
            }),
        })
        {
            second.Headers.Add("X-CSRF-TOKEN", csrf);
            second.Headers.Add(TestAuthHandler.UserHeader, AdminUser);
            using var secondRes = await _client.SendAsync(second);
            Assert.Equal(HttpStatusCode.BadRequest, secondRes.StatusCode);
        }
    }

    [Fact]
    public async Task Collection_import_rejects_malformed_zip_zip_bomb_and_unconfigured_decryption_key()
    {
        const string user = "w4-import-hardening-user";

        // 1. 9-byte "not a zip" must return 400 (previously threw ArgumentOutOfRangeException -> 500).
        var csrfUnenc = await FetchCsrfAsync(_unencryptedClient, user);
        using (var malformed = new MultipartFormDataContent())
        {
            malformed.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("not a zip")), "file", "bad.zip");
            malformed.Add(new StringContent("true"), "termsAccepted");
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/collection/import") { Content = malformed };
            req.Headers.Add("X-CSRF-TOKEN", csrfUnenc);
            req.Headers.Add(TestAuthHandler.UserHeader, user);
            using var res = await _unencryptedClient.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        // 2. Zip bomb (~20 KB compressed -> 17 MiB uncompressed > 16 MiB cap) must return 400 without OOM.
        var bombZip = BuildZipBomb("clear/collection.csv", CollectionEndpoints.MaxUncompressedEntryBytes + 1024 * 1024);
        using (var bombContent = new MultipartFormDataContent())
        {
            bombContent.Add(new ByteArrayContent(bombZip), "file", "bomb.zip");
            bombContent.Add(new StringContent("true"), "termsAccepted");
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/collection/import") { Content = bombContent };
            req.Headers.Add("X-CSRF-TOKEN", csrfUnenc);
            req.Headers.Add(TestAuthHandler.UserHeader, user);
            using var res = await _unencryptedClient.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        // 3. Unconfigured DecryptionKeyHex must return 503 BEFORE decompressing the zip bomb!
        var encryptedBombZip = BuildZipBomb("encrypted/collection.csv.enc", CollectionEndpoints.MaxUncompressedEntryBytes + 1024 * 1024);
        var csrfUnconf = await FetchCsrfAsync(_unconfiguredKeyClient, user);
        using (var unconfContent = new MultipartFormDataContent())
        {
            unconfContent.Add(new ByteArrayContent(encryptedBombZip), "file", "bomb.zip");
            unconfContent.Add(new StringContent("true"), "termsAccepted");
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/collection/import") { Content = unconfContent };
            req.Headers.Add("X-CSRF-TOKEN", csrfUnconf);
            req.Headers.Add(TestAuthHandler.UserHeader, user);
            using var res = await _unconfiguredKeyClient.SendAsync(req);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        }

        // 4. Truncated/malformed multipart body returns 400 (never 500 IOException).
        using (var truncated = new HttpRequestMessage(HttpMethod.Post, "/api/collection/import")
        {
            Content = new StringContent("--x\r\n", Encoding.UTF8),
        })
        {
            truncated.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=x");
            truncated.Headers.Add("X-CSRF-TOKEN", csrfUnenc);
            truncated.Headers.Add(TestAuthHandler.UserHeader, user);
            using var res = await _unencryptedClient.SendAsync(truncated);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }
    }

    [Fact]
    public async Task Booster_open_caps_quantity_and_rejects_unowned_before_drawing()
    {
        const string user = "w4-booster-cap-user";
        await SeedUserAsync(user);
        var csrf = await FetchCsrfAsync(_client, user);

        foreach (var badQty in new[] { 0, -1, BoosterEndpoints.MaxOpenQuantity + 1, 200_000, int.MaxValue })
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/boosters/ALT_RANDOM_EOLECB/open")
            {
                Content = JsonContent.Create(new { quantity = badQty }),
            };
            req.Headers.Add("X-CSRF-TOKEN", csrf);
            req.Headers.Add(TestAuthHandler.UserHeader, user);
            using var res = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        // Owning 0 boosters with valid quantity=100 fails fast with 409 Conflict.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/boosters/ALT_RANDOM_EOLECB/open")
        {
            Content = JsonContent.Create(new { quantity = BoosterEndpoints.MaxOpenQuantity }),
        })
        {
            req.Headers.Add("X-CSRF-TOKEN", csrf);
            req.Headers.Add(TestAuthHandler.UserHeader, user);
            using var res = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        }
    }

    [Fact]
    public async Task Batch_post_endpoints_reject_oversized_arrays_with_400()
    {
        const string user = "w4-batch-cap-user";
        var oversizedCount = AltArtEndpoints.MaxBatchItems + 1;

        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/alt-arts/resolve-references")
        {
            Content = JsonContent.Create(Enumerable.Repeat("ALT_ALIZE_B_LY_45_R1", oversizedCount).ToList()),
        })
        {
            req.Headers.Add(TestAuthHandler.UserHeader, user);
            using var res = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/alt-arts/options")
        {
            Content = JsonContent.Create(Enumerable.Repeat(new { familyId = 4, faction = "LY", rarity = "R" }, oversizedCount).ToList()),
        })
        {
            req.Headers.Add(TestAuthHandler.UserHeader, user);
            using var res = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/alt-arts/apply-to-deck")
        {
            Content = JsonContent.Create(Enumerable.Repeat(new { reference = "ALT_ALIZE_B_LY_45_R1", quantity = 1 }, oversizedCount).ToList()),
        })
        {
            req.Headers.Add(TestAuthHandler.UserHeader, user);
            using var res = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/collection/verify-ownership")
        {
            Content = JsonContent.Create(Enumerable.Repeat(new { reference = "ALT_ALIZE_B_LY_45_R1", quantity = 1 }, CollectionEndpoints.MaxVerifyItems + 1).ToList()),
        })
        {
            req.Headers.Add(TestAuthHandler.UserHeader, user);
            using var res = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }
    }

    [Fact]
    public async Task AltArt_search_skip_plus_take_int32_overflow_returns_hasMore_false()
    {
        const string user = "w4-search-overflow-user";
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/alt-arts/search?skip=2147483647&take=25");
        req.Headers.Add(TestAuthHandler.UserHeader, user);
        using var res = await _client.SendAsync(req);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var result = (await res.Content.ReadFromJsonAsync<AltArtSearchResultDto>())!;
        Assert.Empty(result.Families);
        Assert.Empty(result.Options);
        Assert.False(result.HasMore);
    }

    [Fact]
    public async Task Null_bytes_in_query_and_json_bodies_return_400_while_binary_zip_import_succeeds()
    {
        const string user = "w4-nullbyte-user";

        foreach (var url in new[]
        {
            "/api/collection?set[]=%00",
            "/api/collection?faction[]=%00",
            "/api/alt-arts/families?faction[]=%00",
            "/api/alt-arts/search?faction[]=%00",
        })
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add(TestAuthHandler.UserHeader, user);
            using var res = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        // JSON \u0000 in verify-ownership, resolve-references, and PUT preferences.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/collection/verify-ownership")
        {
            Content = new StringContent("""[{"reference":"ALT_ALIZE_A_AX_35_C\u0000","quantity":1}]""", Encoding.UTF8, "application/json"),
        })
        {
            req.Headers.Add(TestAuthHandler.UserHeader, user);
            using var res = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/alt-arts/resolve-references")
        {
            Content = new StringContent("""["ALT\u0000"]""", Encoding.UTF8, "application/json"),
        })
        {
            req.Headers.Add(TestAuthHandler.UserHeader, user);
            using var res = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        var csrf = await FetchCsrfAsync(_client, user);
        using (var req = new HttpRequestMessage(HttpMethod.Put, "/api/alt-arts/preferences")
        {
            Content = new StringContent("""{"familyId":4,"faction":"LY\u0000","rarity":"R","slotReferences":[null,null,null]}""", Encoding.UTF8, "application/json"),
        })
        {
            req.Headers.Add("X-CSRF-TOKEN", csrf);
            req.Headers.Add(TestAuthHandler.UserHeader, user);
            using var res = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        // Escaped literal "\\u0000" is NOT a null byte and passes middleware cleanly.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/alt-arts/resolve-references")
        {
            Content = new StringContent("""["literal\\u0000ref"]""", Encoding.UTF8, "application/json"),
        })
        {
            req.Headers.Add(TestAuthHandler.UserHeader, user);
            using var res = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        // Multipart binary zip import (which naturally contains 0x00 bytes!) is NOT blocked.
        var csv = "\"2026-06-01 12:00:00\";;;\ncard_reference;card_name;rarity;quantity\nALT_ALIZE_A_AX_95_C;Valid Zip;Commun;1\n";
        using var zipStream = new MemoryStream();
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = archive.CreateEntry("clear/collection.csv").Open();
            entry.Write(Encoding.UTF8.GetBytes(csv));
        }
        var zipBytes = zipStream.ToArray();
        Assert.Contains((byte)0, zipBytes); // Confirm binary zip genuinely has 0x00 bytes.

        var csrfUnenc = await FetchCsrfAsync(_unencryptedClient, user);
        using var content = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(zipBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        content.Add(fileContent, "file", "collection.zip");
        content.Add(new StringContent("true"), "termsAccepted");

        using var importReq = new HttpRequestMessage(HttpMethod.Post, "/api/collection/import") { Content = content };
        importReq.Headers.Add("X-CSRF-TOKEN", csrfUnenc);
        importReq.Headers.Add(TestAuthHandler.UserHeader, user);
        using var importRes = await _unencryptedClient.SendAsync(importReq);
        Assert.Equal(HttpStatusCode.NoContent, importRes.StatusCode);
    }

    private static byte[] BuildZipBomb(string entryName, int uncompressedBytes)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry(entryName, CompressionLevel.SmallestSize);
            using var stream = entry.Open();
            var block = new byte[64 * 1024];
            var remaining = uncompressedBytes;
            while (remaining > 0)
            {
                var toWrite = Math.Min(block.Length, remaining);
                stream.Write(block, 0, toWrite);
                remaining -= toWrite;
            }
        }
        return ms.ToArray();
    }
}
