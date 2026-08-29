using Scraper;

using Xunit;


namespace MTGOBot.Tests;

public class GoldfishDeckMatcherTests
{
  [Fact]
  public void MatchesAnonymizedPlayerByUniquePlacement()
  {
    var mtgo = new[]
    {
      new GoldfishDeckMatcher.DeckCandidate(10, "VidereBot1", Place: 3),
      new GoldfishDeckMatcher.DeckCandidate(11, "KnownPlayer", Place: 1)
    };
    var goldfish = new[]
    {
      new GoldfishDeckMatcher.DeckCandidate(20, "Anonymous", Place: 3),
      new GoldfishDeckMatcher.DeckCandidate(21, "KnownPlayer", Place: 1)
    };

    var matches = GoldfishDeckMatcher.Match(mtgo, goldfish);

    Assert.Equal(20, matches[10]);
    Assert.Equal(21, matches[11]);
  }

  [Fact]
  public void MatchesAnonymizedPlayerByUniqueDeckFingerprint()
  {
    var mtgo = new[]
    {
      new GoldfishDeckMatcher.DeckCandidate(10, "VidereBot1", Fingerprint: "VIDERE_DECK")
    };
    var goldfish = new[]
    {
      new GoldfishDeckMatcher.DeckCandidate(20, "Anonymous", Fingerprint: "VIDERE_DECK")
    };

    var matches = GoldfishDeckMatcher.Match(mtgo, goldfish);

    Assert.Equal(20, matches[10]);
  }

  [Fact]
  public void DoesNotGuessWhenDeckFingerprintIsAmbiguous()
  {
    var mtgo = new[]
    {
      new GoldfishDeckMatcher.DeckCandidate(10, "PlayerOne", Fingerprint: "SAME"),
      new GoldfishDeckMatcher.DeckCandidate(11, "PlayerTwo", Fingerprint: "SAME")
    };
    var goldfish = new[]
    {
      new GoldfishDeckMatcher.DeckCandidate(20, "Anonymous", Fingerprint: "SAME"),
      new GoldfishDeckMatcher.DeckCandidate(21, "Anonymous", Fingerprint: "SAME")
    };

    var matches = GoldfishDeckMatcher.Match(mtgo, goldfish);

    Assert.Empty(matches);
  }

  [Fact]
  public void UsesRecordOnlyToDisambiguateSamePlayer()
  {
    var mtgo = new[]
    {
      new GoldfishDeckMatcher.DeckCandidate(10, "Player", Record: "4-1-0"),
      new GoldfishDeckMatcher.DeckCandidate(11, "Player", Record: "3-2-0")
    };
    var goldfish = new[]
    {
      new GoldfishDeckMatcher.DeckCandidate(20, "Player", Record: "3-2-0"),
      new GoldfishDeckMatcher.DeckCandidate(21, "Player", Record: "4-1-0")
    };

    var matches = GoldfishDeckMatcher.Match(mtgo, goldfish);

    Assert.Equal(21, matches[10]);
    Assert.Equal(20, matches[11]);
  }

  [Fact]
  public void FingerprintIgnoresCardOrderAndCase()
  {
    string first = GoldfishDeckMatcher.Fingerprint(
      new[] { ("Island", 2), ("Lightning Bolt", 4) },
      new[] { ("Negate", 2) });
    string second = GoldfishDeckMatcher.Fingerprint(
      new[] { ("LIGHTNING BOLT", 4), ("ISLAND", 2) },
      new[] { ("NEGATE", 2) });

    Assert.Equal(first, second);
  }
}
