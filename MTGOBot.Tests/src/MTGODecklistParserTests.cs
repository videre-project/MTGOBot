using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;

using Newtonsoft.Json.Linq;

using Scraper;

using Xunit;


namespace MTGOBot.Tests;

[Trait("Category", "Live")]
public class MTGODecklistParserTests
{
  private const string MtgoEventUrl =
    "https://www.mtgo.com/decklist/standard-challenge-32-2026-07-2612848225";

  private static readonly HttpClient HttpClient = CreateClient();

  [Fact]
  public async Task ExtractsDecklistsFromTheCurrentMtgoEventPage()
  {
    JObject payload = await GetPayloadWithRetries(MtgoEventUrl);

    Assert.Equal("12848225", (string?)payload["event_id"]);
    var decklists = Assert.IsType<JArray>(payload["decklists"]);
    Assert.NotEmpty(decklists);
    Assert.NotEmpty(Assert.IsType<JArray>(decklists[0]?["main_deck"]));
  }

  private static async Task<JObject> GetPayloadWithRetries(string url)
  {
    TimeSpan[] retryDelays =
    [
      TimeSpan.FromSeconds(5),
      TimeSpan.FromSeconds(15),
      TimeSpan.FromSeconds(30)
    ];
    Exception? last = null;
    for (int attempt = 0; attempt <= retryDelays.Length; attempt++)
    {
      try
      {
        string html = await HttpClient.GetStringAsync(url);
        if (MTGODecklistParser.Extract(html) is JObject payload &&
            payload["decklists"] is JArray decklists &&
            decklists.Count > 0)
        {
          return payload;
        }
        last = new InvalidOperationException(
          "MTGO.com returned an incomplete decklist payload.");
      }
      catch (Exception exception) when (
        exception is HttpRequestException or TaskCanceledException)
      {
        last = exception;
      }
      if (attempt < retryDelays.Length)
        await Task.Delay(retryDelays[attempt]);
    }
    throw new HttpRequestException(
      $"Could not fetch a complete decklist payload from {url}.",
      last);
  }

  private static HttpClient CreateClient()
  {
    var client = new HttpClient
    {
      Timeout = TimeSpan.FromSeconds(30)
    };
    client.DefaultRequestHeaders.UserAgent.Add(
      new ProductInfoHeaderValue("Mozilla", "5.0"));
    return client;
  }
}
