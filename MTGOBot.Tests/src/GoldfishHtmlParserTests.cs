using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;

using Scraper;

using Xunit;


namespace MTGOBot.Tests;

[Trait("Category", "Live")]
public class GoldfishHtmlParserTests
{
  private const string GoldfishEventUrl =
    "https://www.mtggoldfish.com/tournament/standard-challenge-32-2026-07-26";

  private static readonly HttpClient HttpClient = new()
  {
    Timeout = TimeSpan.FromSeconds(30)
  };

  [Fact]
  public async Task ParsesDeckRowsFromTheCurrentGoldfishEventPage()
  {
    string html = await HttpClient.GetStringAsync(GoldfishEventUrl);
    var rows = await GoldfishHtmlParser.ParseEventDeckRowsAsync(
      html,
      new Dictionary<string, int>());

    Assert.True(rows.Count >= 4, "Goldfish event returned too few deck rows.");
    Assert.All(rows, row =>
    {
      Assert.True(row.GoldfishDeckId > 0);
      Assert.NotNull(row.Place);
      Assert.NotEmpty(row.Player);
    });
  }
}
