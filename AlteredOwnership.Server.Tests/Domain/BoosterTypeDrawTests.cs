using AlteredOwnership.Server.Domain.Boosters;

namespace AlteredOwnership.Server.Tests.Domain;

public class BoosterTypeDrawTests
{
    [Fact]
    public void Unique_booster_draws_no_alt_art()
    {
        var type = BoosterCatalog.Find("UNIQUE_RANDOM")!;
        Assert.Null(type.DrawAltArt(new Random(1)));
    }

    [Fact]
    public void Hero_full_art_booster_draws_the_rare_alt_art_pool_about_a_quarter_of_the_time()
    {
        var type = BoosterCatalog.Find("ALT_RANDOM_HEROES_FULL_ART")!;
        var random = new Random(42);
        const int draws = 20_000;

        var rare = 0;
        for (var i = 0; i < draws; i++)
        {
            var reference = type.DrawAltArt(random)!;
            if (type.RareAltArtReferences!.Contains(reference)) rare++;
            else Assert.Contains(reference, type.AltArtReferences!);
        }

        Assert.InRange(rare / (double)draws, 0.23, 0.27);
    }
}
