namespace AlteredOwnership.Server.Domain.Boosters;

// A booster type's random-draw scope, name and cover art. Fixed in code
// for now — no admin UI to author these, per current scope. A type draws exactly
// one card per booster: either a unique from UniqueCardStock, filtered by Set
// and/or Faction (either or both may be null to mean "any"), or — when
// AltArtReferences is set — a uniform pick from that fixed pool of non-unique alt
// art printings instead (Set/Faction are unused for those; unlimited copies exist,
// so there's no stock to reserve from). ImagePath is nullable when no cover art
// exists yet, and the frontend falls back to a generic icon.
//
// RareAltArtReferences optionally adds a second, rarer pool to an alt art type:
// each booster draws from it with probability RareAltArtChance (0..1), and from
// AltArtReferences otherwise — still a uniform pick within whichever pool is chosen.
public record BoosterType(
    string Key, LocalizedText Name, string? Set, string? Faction, string? ImagePath,
    IReadOnlyList<string>? AltArtReferences = null,
    IReadOnlyList<string>? RareAltArtReferences = null,
    double RareAltArtChance = 0)
{
    // Picks one reference from the alt art pools, or null when this type draws uniques.
    public string? DrawAltArt(Random random)
    {
        if (AltArtReferences is not { Count: > 0 } pool)
            return null;
        if (RareAltArtReferences is { Count: > 0 } rare && random.NextDouble() < RareAltArtChance)
            pool = rare;
        return pool[random.Next(pool.Count)];
    }
}

public static class BoosterCatalog
{
    // Set codes match UniqueCardStock.Set / Card.Set (CardsData's Sets.csv
    // Reference column) — every set known to contain uniques as of 2026-08-24.
    //
    // Cover art: /img/boosters/unique-booster-template.webp (fan-made "Unique"
    // pack art) composited with, per pool: the official card-back swirl for the
    // fully-random pool, set key-art + logo for a set-scoped pool (FUGUE has no
    // official set logo yet, so it's key-art only), or a faction banner crop for
    // a faction-scoped pool.
    public static readonly IReadOnlyList<BoosterType> All =
    [
        new("UNIQUE_RANDOM", UniqueName(), null, null, "/img/boosters/unique-random.webp"),
        new("UNIQUE_RANDOM_ALIZE", UniqueName("Trial by Frost"), "ALIZE", null, "/img/boosters/unique-random-alize.webp"),
        new("UNIQUE_RANDOM_BISE", UniqueName("Whispers from the Maze"), "BISE", null, "/img/boosters/unique-random-bise.webp"),
        new("UNIQUE_RANDOM_CORE", UniqueName("Beyond the Gates"), "CORE", null, "/img/boosters/unique-random-core.webp"),
        new("UNIQUE_RANDOM_COREKS", UniqueName("Beyond the Gates - KS Edition"), "COREKS", null, "/img/boosters/unique-random-coreks.webp"),
        new("UNIQUE_RANDOM_CYCLONE", UniqueName("Skybound Odyssey"), "CYCLONE", null, "/img/boosters/unique-random-cyclone.webp"),
        new("UNIQUE_RANDOM_DUSTER", UniqueName("Seeds of Unity"), "DUSTER", null, "/img/boosters/unique-random-duster.webp"),
        new("UNIQUE_RANDOM_EOLE", UniqueName("Roots of Corruption"), "EOLE", null, "/img/boosters/unique-random-eole.webp"),
        new("UNIQUE_RANDOM_FUGUE", UniqueName("Neverending Journey"), "FUGUE", null, "/img/boosters/unique-random-fugue.webp"),
        new("UNIQUE_RANDOM_AXIOM", UniqueName("Axiom"), null, "AX", "/img/boosters/unique-random-axiom.webp"),
        new("UNIQUE_RANDOM_BRAVOS", UniqueName("Bravos"), null, "BR", "/img/boosters/unique-random-bravos.webp"),
        new("UNIQUE_RANDOM_LYRA", UniqueName("Lyra"), null, "LY", "/img/boosters/unique-random-lyra.webp"),
        new("UNIQUE_RANDOM_MUNA", UniqueName("Muna"), null, "MU", "/img/boosters/unique-random-muna.webp"),
        new("UNIQUE_RANDOM_ORDIS", UniqueName("Ordis"), null, "OR", "/img/boosters/unique-random-ordis.webp"),
        new("UNIQUE_RANDOM_YZMIR", UniqueName("Yzmir"), null, "YZ", "/img/boosters/unique-random-yzmir.webp"),

        // Alt art booster: draws one of the 24 known EOLECB (Roots of Corruption —
        // Collector's Box) printings, confirmed by the user as of 2026-09-18. Cover
        // art: /img/boosters/alt-art-random-eolecb.webp (fan-made "Alt Art" pack art
        // composited with the "evil-eye" medallion).
        new("ALT_RANDOM_EOLECB", new("Evil Eye booster", "Booster Evil Eye"), null, null,
            "/img/boosters/alt-art-random-eolecb.webp", AltArtReferences:
            [
                "ALT_EOLECB_A_LY_107_R1",
                "ALT_EOLECB_A_LY_113_R1",
                "ALT_EOLECB_A_BR_107_C",
                "ALT_EOLECB_A_BR_113_R1",
                "ALT_EOLECB_A_LY_106_C",
                "ALT_EOLECB_A_BR_117_C",
                "ALT_EOLECB_A_OR_113_C",
                "ALT_EOLECB_A_BR_108_R1",
                "ALT_EOLECB_A_OR_112_C",
                "ALT_EOLECB_A_LY_108_C",
                "ALT_EOLECB_A_OR_110_R1",
                "ALT_EOLECB_A_AX_122_R1",
                "ALT_EOLECB_A_OR_114_R1",
                "ALT_EOLECB_A_AX_118_C",
                "ALT_EOLECB_A_AX_106_C",
                "ALT_EOLECB_A_AX_108_R1",
                "ALT_EOLECB_A_YZ_118_R1",
                "ALT_EOLECB_A_YZ_114_R1",
                "ALT_EOLECB_A_MU_120_C",
                "ALT_EOLECB_A_MU_108_R1",
                "ALT_EOLECB_A_MU_116_R1",
                "ALT_EOLECB_A_MU_110_C",
                "ALT_EOLECB_A_YZ_108_C",
                "ALT_EOLECB_A_YZ_117_C",
            ]),

        // Alt art booster: draws one of the 12 full-art base heroes (DUSTER + EOLE
        // promo printings), confirmed by the user as of 2026-11-27. Cover art:
        // /img/boosters/alt-art-random-heroes-full-art.webp (fan-made "Alt Art" pack
        // art composited with the "Heros Full Alt Art" medallion).
        //
        // 25% of these boosters instead draw the alt art printing of one of the
        // same 12 heroes (DUSTER "A" alt art + EOLETOP), per the
        // user as of 2026-12-15.
        new("ALT_RANDOM_HEROES_FULL_ART", new("Full art base hero", "Héros de base full art"), null, null,
            "/img/boosters/alt-art-random-heroes-full-art.webp",
            RareAltArtChance: 0.25,
            RareAltArtReferences:
            [
                "ALT_DUSTER_A_AX_85_C",
                "ALT_DUSTER_A_BR_65_C",
                "ALT_DUSTER_A_LY_65_C",
                "ALT_DUSTER_A_MU_85_C",
                "ALT_DUSTER_A_OR_85_C",
                "ALT_DUSTER_A_YZ_65_C",
                "ALT_EOLETOP_A_MU_65_C",
                "ALT_EOLETOP_A_LY_105_C",
                "ALT_EOLETOP_A_BR_105_C",
                "ALT_EOLETOP_A_AX_65_C",
                "ALT_EOLETOP_A_OR_65_C",
                "ALT_EOLETOP_A_YZ_105_C",
            ],
            AltArtReferences:
            [
                "ALT_DUSTER_P_AX_85_C",
                "ALT_DUSTER_P_BR_65_C",
                "ALT_DUSTER_P_LY_65_C",
                "ALT_DUSTER_P_MU_85_C",
                "ALT_DUSTER_P_OR_85_C",
                "ALT_DUSTER_P_YZ_65_C",
                "ALT_EOLE_P_MU_65_C",
                "ALT_EOLE_P_LY_105_C",
                "ALT_EOLE_P_BR_105_C",
                "ALT_EOLE_P_AX_65_C",
                "ALT_EOLE_P_OR_65_C",
                "ALT_EOLE_P_YZ_105_C",
            ]),
    ];

    public static BoosterType? Find(string key) => All.FirstOrDefault(b => b.Key == key);

    // `scope` is a set or a faction: proper names, the same in both languages.
    private static LocalizedText UniqueName(string? scope = null) => scope is null
        ? new("Random Unique", "Unique aléatoire")
        : new($"Random Unique ({scope})", $"Unique aléatoire {scope}");
}
