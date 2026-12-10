using AlteredOwnership.Server.Domain;

namespace AlteredOwnership.Server.Tests.Domain;

public class TextSearchTests
{
    [Theory]
    [InlineData("Martengale", "mar", true)]
    [InlineData("Amarok", "MAR", true)]
    [InlineData("Élémentaire de Kélon", "elementaire", true)]
    [InlineData("Élémentaire de Kélon", "elementaire kelon", true)]
    [InlineData("Vaike, l’Énergéticienne", "l'energeticienne", true)]
    [InlineData("Dédale", "dedale", true)]
    [InlineData("Cœur de la Forêt", "coeur foret", true)]
    [InlineData("Großer Bwa", "grosser", true)]
    [InlineData("GROẞER BWA", "grosser", true)]
    [InlineData("Élémentaire de Kélon", "elementaire bravos", false)]
    [InlineData(null, "mar", false)]
    [InlineData(null, "   ", true)]
    public void Matches_folds_case_accents_ligatures_and_multi_word_queries(string? haystack, string query, bool expected)
    {
        Assert.Equal(expected, TextSearch.Matches(haystack, query));
    }
}
