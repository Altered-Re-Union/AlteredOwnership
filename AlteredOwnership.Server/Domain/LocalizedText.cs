namespace AlteredOwnership.Server.Domain;

// A text written by this service itself (booster names, history titles), in the two
// languages of the interfaces that show it. Card names come from the catalog instead:
// see CardLocalization, which also falls back to English.
public record LocalizedText(string En, string Fr)
{
    public string For(string locale) =>
        locale.StartsWith("fr", StringComparison.OrdinalIgnoreCase) ? Fr : En;
}
