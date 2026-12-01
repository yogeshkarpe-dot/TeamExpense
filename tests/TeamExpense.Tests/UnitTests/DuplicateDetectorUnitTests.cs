using TeamExpense.Api.Services;

namespace TeamExpense.Tests.UnitTests;

public sealed class DuplicateDetectorUnitTests
{
    [Fact]
    public void Tokenize_NormalizesCasePunctuationWhitespace_AndDeduplicatesTokens()
    {
        var tokens = DuplicateDetector.Tokenize("  Uber:  Airport,   RIDE!!  uber   ride  ");

        Assert.Equal(3, tokens.Count);
        Assert.Contains("uber", tokens);
        Assert.Contains("airport", tokens);
        Assert.Contains("ride", tokens);
    }

    [Fact]
    public void ComputeJaccardSimilarity_IsCaseAndPunctuationInsensitive()
    {
        var similarity = DuplicateDetector.ComputeJaccardSimilarity(
            "Team Lunch - Chipotle (Downtown)!",
            "team   lunch chipotle downtown");

        Assert.Equal(1.0, similarity, precision: 6);
    }

    [Fact]
    public void ComputeJaccardSimilarity_MatchesExact060Threshold_AndRejectsBelowThreshold()
    {
        // {lunch, team, meeting} (3) vs {lunch, team, meeting, downtown, austin} (5) => 3 / 5 = 0.60
        var atThreshold = DuplicateDetector.ComputeJaccardSimilarity(
            "Lunch team meeting",
            "Lunch team meeting downtown austin");
        Assert.Equal(0.60, atThreshold, precision: 6);
        Assert.True(atThreshold >= DuplicateDetector.DefaultSimilarityThreshold);

        // {uber} (1) vs {uber, ride} (2) => 1 / 2 = 0.50 (< 0.60)
        var belowThreshold = DuplicateDetector.ComputeJaccardSimilarity(
            "Uber",
            "Uber ride");
        Assert.Equal(0.50, belowThreshold, precision: 6);
        Assert.True(belowThreshold < DuplicateDetector.DefaultSimilarityThreshold);
    }

    [Fact]
    public void ComputeJaccardSimilarity_ReturnsZero_WhenEitherHasNoAlphanumericTokens()
    {
        Assert.Equal(0.0, DuplicateDetector.ComputeJaccardSimilarity("--- !!!", "--- !!!"));
        Assert.Equal(0.0, DuplicateDetector.ComputeJaccardSimilarity("Uber ride", "   "));
    }
}

