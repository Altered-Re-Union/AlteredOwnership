using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AlteredOwnership.Server.Infrastructure.Cards;

// Client for the card catalog, CardApi (cardapi.altered.re). It answers the batch endpoint of
// the old cards API it replaces, same request and same shape. With no locale requested it
// returns each localized field as an object keyed by language, so a single call yields
// the card text in every language.
public interface IAlteredCardsClient
{
    Task<IReadOnlyList<CardDto>> FetchBatchAsync(IReadOnlyCollection<string> references, CancellationToken ct);
}

public sealed class AlteredCardsClient(HttpClient http) : IAlteredCardsClient
{
    // The catalog API expects/returns camelCase field names (e.g. "references", "imagePath");
    // System.Net.Http.Json's parameterless overloads default to case-sensitive, PascalCase-only
    // (de)serialization, which silently mismatches every field on both sides of this call — the
    // request body sends "References" (the API 400s: "references array is required") and, were
    // that fixed, the response's "reference"/"imagePath"/... would still bind to nothing.
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<CardDto>> FetchBatchAsync(
        IReadOnlyCollection<string> references, CancellationToken ct)
    {
        if (references.Count == 0)
            return [];

        var response = await http.PostAsJsonAsync("api/cards/batch", new BatchRequest(references), JsonOptions, ct);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<List<CardDto>>(JsonOptions, ct) ?? [];
    }

    private sealed record BatchRequest(IReadOnlyCollection<string> References);
}

// Shape of one card in the batch response (camelCase matched case-insensitively).
// Name/ImagePath are language-keyed maps (e.g. {"fr":"...","en":"..."}).
public sealed record CardDto
{
    public string Reference { get; init; } = default!;

    [JsonConverter(typeof(LanguageMapConverter))]
    public Dictionary<string, string>? Name { get; init; }

    [JsonConverter(typeof(LanguageMapConverter))]
    public Dictionary<string, string>? ImagePath { get; init; }

    public RefValue? Set { get; init; }
    public FactionValue? Faction { get; init; }
    public RefValue? Rarity { get; init; }
    public RefValue? CardType { get; init; }
    public IReadOnlyList<RefValue>? CardSubTypes { get; init; }
    public string? Variation { get; init; }
    public bool IsBanned { get; init; }
    public bool IsSuspended { get; init; }
    public int? MainCost { get; init; }
    public int? RecallCost { get; init; }
    public int? OceanPower { get; init; }
    public int? MountainPower { get; init; }
    public int? ForestPower { get; init; }
}

public sealed record RefValue(string? Reference);

public sealed record FactionValue(string? Code);

// Reads a language-keyed map. The catalog keeps the shape of the old PHP API: an empty map
// comes back as `[]`, not `{}` — e.g. `"echoEffect": []` for a card without one.
// Without this, that one card fails the deserialization of its whole batch, and the hourly
// backfill — which batches the missing cards of every user together — never gets past it.
public sealed class LanguageMapConverter : JsonConverter<Dictionary<string, string>>
{
    public override Dictionary<string, string> Read(
        ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var map = new Dictionary<string, string>();
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return map;
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var language = reader.GetString()!;
            reader.Read();
            if (reader.TokenType == JsonTokenType.String)
                map[language] = reader.GetString()!;
            else
                reader.Skip();
        }

        return map;
    }

    public override void Write(
        Utf8JsonWriter writer, Dictionary<string, string> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (language, text) in value)
            writer.WriteString(language, text);
        writer.WriteEndObject();
    }
}
