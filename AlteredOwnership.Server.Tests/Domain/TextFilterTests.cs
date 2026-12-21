using AlteredOwnership.Server.Domain;

namespace AlteredOwnership.Server.Tests.Domain;

public class TextFilterTests
{
    [Theory]
    [InlineData("Martengale", "mar", true)]
    [InlineData("Amarok", "MAR", true)]
    [InlineData("Élémentaire de Kélon", "elementaire", true)]
    [InlineData("Élémentaire de Kélon", "elementaire kelon", true)]
    [InlineData("E\u0301le\u0301mentaire de Ke\u0301lon", "elementaire kelon", true)]
    [InlineData("Vaike, l’Énergéticienne", "l'energeticienne", true)]
    [InlineData("Dédale", "dedale", true)]
    [InlineData("Cœur de la Forêt", "coeur foret", true)]
    [InlineData("Großer Bwa", "grosser", true)]
    [InlineData("GROẞER BWA", "grosser", true)]
    [InlineData("Søren Łódź Đorđe Ștefan", "soren lodz dorde stefan", true)]
    [InlineData("Élémentaire de Kélon", "elementaire bravos", false)]
    [InlineData(null, "mar", false)]
    [InlineData(null, "   ", true)]
    [InlineData(null, "\u0301", true)]
    public void Matches_folds_case_accents_ligatures_and_multi_word_queries(string? haystack, string query, bool expected)
    {
        var filter = TextFilter.Parse(query);
        Assert.Equal(expected, filter.Matches(haystack));
    }

    [Fact]
    public void Parse_deduplicates_and_caps_terms()
    {
        var deduped = TextFilter.Parse("Élémentaire ELEMENTAIRE elementaire \u0301");
        Assert.Equal(["Élémentaire"], deduped.Terms);

        var capped = TextFilter.Parse("t1 t2 t3 t4 t5 t6 t7 t8 t9 t10 t11 t12");
        Assert.Equal(TextFilter.MaxTerms, capped.Terms.Count);

        Assert.True(TextFilter.Parse("   ").IsEmpty);
        Assert.True(TextFilter.Parse("\u0301").IsEmpty);
    }
}
