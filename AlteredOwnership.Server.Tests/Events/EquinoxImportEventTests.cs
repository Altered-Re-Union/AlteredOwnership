using System.Text.Json;
using AlteredOwnership.Server.Domain.Events;
using AlteredOwnership.Server.Infrastructure.EventSourcing;

namespace AlteredOwnership.Server.Tests.Events;

public class EquinoxImportEventTests
{
    private static EquinoxImportEvent.PayloadV1 Payload(params (string Ref, int Qty)[] cards) =>
        EquinoxImportEvent.Build(
            termsAccepted: true,
            cards.Select(c => new EquinoxImportEvent.PayloadV1.Item(c.Ref, c.Qty)).ToList());

    private static Dictionary<string, int> Apply(EquinoxImportEvent.PayloadV1 payload)
    {
        var state = new ProjectionState();
        var json = JsonSerializer.SerializeToDocument(payload);
        EquinoxImportEvent.Apply(state, json);
        return state.Cards;
    }

    [Fact]
    public void Apply_keeps_alt_art_cards()
    {
        var payload = Payload(
            ("ALT_ALIZE_A_AX_35_C", 3),
            ("ALT_DUSTERTOP_B_AX_01_C", 1));

        var state = Apply(payload);

        Assert.Equal(3, state["ALT_ALIZE_A_AX_35_C"]);
        Assert.Equal(1, state["ALT_DUSTERTOP_B_AX_01_C"]);
    }

    [Fact]
    public void Apply_keeps_unique_cards()
    {
        var payload = Payload(("ALT_ALIZE_B_AX_32_U_4624", 1));

        var state = Apply(payload);

        Assert.Equal(1, state["ALT_ALIZE_B_AX_32_U_4624"]);
    }

    [Fact]
    public void Apply_drops_non_alt_non_unique_cards()
    {
        var payload = Payload(
            ("ALT_ALIZE_B_AX_32_C", 6),
            ("ALT_ALIZE_B_AX_32_R1", 2));

        var state = Apply(payload);

        Assert.Empty(state);
    }

    [Fact]
    public void Apply_drops_rows_with_zero_or_negative_quantity()
    {
        var payload = Payload(
            ("ALT_ALIZE_A_AX_35_C", 0),
            ("ALT_ALIZE_A_AX_36_C", -1));

        var state = Apply(payload);

        Assert.Empty(state);
    }

    [Fact]
    public void Apply_accumulates_quantities_for_same_reference()
    {
        var payload = Payload(
            ("ALT_ALIZE_A_AX_35_C", 2),
            ("ALT_ALIZE_A_AX_35_C", 3));

        var state = Apply(payload);

        Assert.Equal(5, state["ALT_ALIZE_A_AX_35_C"]);
    }

    [Fact]
    public void Apply_unsupported_version_throws()
    {
        var json = JsonSerializer.SerializeToDocument(new { Version = 99, Cards = Array.Empty<object>() });
        Assert.Throws<NotSupportedException>(() => EquinoxImportEvent.Apply(new ProjectionState(), json));
    }

    [Fact]
    public void ComputeHash_is_deterministic_regardless_of_order()
    {
        var a = Payload(("ALT_ALIZE_A_AX_35_C", 2), ("ALT_ALIZE_A_AX_36_C", 4));
        var b = Payload(("ALT_ALIZE_A_AX_36_C", 4), ("ALT_ALIZE_A_AX_35_C", 2));

        Assert.Equal(EquinoxImportEvent.ComputeHash(a), EquinoxImportEvent.ComputeHash(b));
    }

    [Fact]
    public void ComputeHash_changes_when_quantity_changes()
    {
        var a = Payload(("ALT_ALIZE_A_AX_35_C", 2));
        var b = Payload(("ALT_ALIZE_A_AX_35_C", 3));

        Assert.NotEqual(EquinoxImportEvent.ComputeHash(a), EquinoxImportEvent.ComputeHash(b));
    }

    private static EventDescription Describe(EquinoxImportEvent.PayloadV1 payload, string locale = "en") =>
        EquinoxImportEvent.Describe(JsonSerializer.SerializeToDocument(payload), locale);

    [Theory]
    [InlineData("en", "Collection import")]
    [InlineData("fr", "Import de collection")]
    [InlineData("es", "Collection import")]
    public void Describe_is_in_the_reader_s_language(string locale, string expected)
        => Assert.Equal(expected, Describe(Payload(("ALT_ALIZE_A_AX_35_C", 2)), locale).Name);

    [Fact]
    public void Describe_matches_apply_filtering()
    {
        var payload = Payload(
            ("ALT_ALIZE_A_AX_35_C", 3),
            ("ALT_ALIZE_B_AX_32_U_4624", 1),
            ("ALT_ALIZE_B_AX_32_C", 6),
            ("ALT_ALIZE_A_AX_36_C", -1));

        var description = Describe(payload);

        Assert.Equal(2, description.Items.Count);
        Assert.Contains(description.Items, i => i is { Reference: "ALT_ALIZE_A_AX_35_C", Quantity: 3 });
        Assert.Contains(description.Items, i => i is { Reference: "ALT_ALIZE_B_AX_32_U_4624", Quantity: 1 });
    }

    [Fact]
    public void Describe_preserves_payload_order_for_preview()
    {
        var payload = Payload(
            ("ALT_ALIZE_A_AX_35_C", 1),
            ("ALT_ALIZE_A_AX_36_C", 1),
            ("ALT_ALIZE_A_AX_37_C", 1));

        var description = Describe(payload);

        Assert.Equal(
            ["ALT_ALIZE_A_AX_35_C", "ALT_ALIZE_A_AX_36_C", "ALT_ALIZE_A_AX_37_C"],
            description.Items.Select(i => i.Reference));
    }
}
