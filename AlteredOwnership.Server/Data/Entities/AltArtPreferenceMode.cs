namespace AlteredOwnership.Server.Data.Entities;

// Deprecated legacy preference-mode enum retained for backwards compatibility with
// GET/PUT /api/alt-arts/preference-mode and existing Users.AltArtPreferenceMode rows.
// AltArtService.ApplyToDeckAsync no longer branches on this setting: art precedence is
// determined per deck line via OwnershipCheckItem.Pinned (unpinned lines always apply
// the player's global UserCardArtPreference slots; pinned lines keep the deck's chosen
// print subject to ownership).
public enum AltArtPreferenceMode
{
    PerDeck = 0,
    Global = 1,
}
