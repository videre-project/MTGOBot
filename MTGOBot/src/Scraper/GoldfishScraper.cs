/** @file
  Copyright (c) 2026, Cory Bennett. All rights reserved.
  SPDX-License-Identifier: Apache-2.0
**/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using AngleSharp;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;

using MTGOSDK.Core.Logging;

using Database.Schemas;

using EventDeckRow = Scraper.GoldfishHtmlParser.EventDeckRow;

namespace Scraper;

public class GoldfishScraper
{
  public record LeagueDeckRow(
    int GoldfishDeckId,
    string Label,
    string Player,
    string Record,
    string Archetype,
    int? ArchetypeId);

  public record LeagueData(
    string? MtgoUrl,
    IReadOnlyList<LeagueDeckRow> Rows);

  public record DeckContents(
    IReadOnlyDictionary<string, int> MainBoard,
    IReadOnlyDictionary<string, int> SideBoard);

  public record ArchetypeUpdateResult(
    int EligibleEvents,
    int MatchedEvents,
    int UpdatedEvents,
    int UpdatedDecks,
    int UnresolvedEvents,
    int Failures);

  private static readonly HttpClient _httpClient = new HttpClient(new HttpClientHandler
  {
    AllowAutoRedirect = true
  })
  {
    Timeout = TimeSpan.FromSeconds(30)
  };

  static GoldfishScraper()
  {
    _httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/110.0.0.0 Safari/537.36");
    _httpClient.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/apng,*/*;q=0.8");
    _httpClient.DefaultRequestHeaders.Add("Referer", "https://www.mtggoldfish.com/tournament_searches/new");
  }

  private static async Task<IDocument> CreateDocumentAsync(string html)
  {
    var config = Configuration.Default;
    var context = BrowsingContext.New(config);
    return await context.OpenAsync(req => req.Content(html));
  }

  private static async Task<string> GetStringAsync(string url, Action<HttpRequestMessage>? configureRequest = null)
  {
    int retryCount = 0;
    while (retryCount < 3)
    {
      try
      {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        configureRequest?.Invoke(request);

        using var response = await _httpClient.SendAsync(request);
        var content = await response.Content.ReadAsStringAsync();

        if (content.Trim().Equals("Throttled", StringComparison.OrdinalIgnoreCase) ||
            response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
          Log.Trace("MTGGoldfish throttled {Url}; retrying after 30 seconds.", url);
          await Task.Delay(TimeSpan.FromSeconds(30));
          retryCount++;
          continue;
        }

        response.EnsureSuccessStatusCode();
        return content;
      }
      catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.BadRequest)
      {
        throw;
      }
      catch (Exception e) when (e is TaskCanceledException || e is HttpRequestException)
      {
        Log.Trace(
          "MTGGoldfish request {Url} failed on attempt {RetryCount}: {Message}",
          url,
          retryCount + 1,
          e.Message);
        retryCount++;
        await Task.Delay(TimeSpan.FromSeconds(5 * retryCount));
      }
    }

    throw new InvalidOperationException($"Request to {url} failed after 3 retries");
  }

  private static async Task<IDocument> GetDocumentAsync(string url)
  {
    var html = await GetStringAsync(url);
    return await CreateDocumentAsync(html);
  }

  private static async Task<IDocument> GetDeckWidgetDocumentAsync(int deckId)
  {
    var widgetUrl = $"https://www.mtggoldfish.com/widgets/deck/js?deckId={deckId}";
    var response = await GetStringAsync(widgetUrl, request =>
    {
      request.Headers.TryAddWithoutValidation("Accept", "text/javascript, application/javascript, */*; q=0.01");
      request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
    });

    // The widget endpoint returns JavaScript that injects the rendered deck HTML.
    var match = Regex.Match(
      response,
      @"elem\.innerHTML\s*=\s*""(?<html>(?:\\.|[^""\\])*)"";",
      RegexOptions.Singleline
    );

    if (!match.Success)
      throw new InvalidOperationException($"Could not extract deck widget HTML for deck {deckId}");

    var html = Regex.Unescape(match.Groups["html"].Value);
    return await CreateDocumentAsync(html);
  }

  public static async IAsyncEnumerable<(int Id, string Name)> GetEventsAsync(string? name, string? format, DateTime startDate, DateTime endDate)
  {
    var dateRange = $"{startDate:MM/dd/yyyy} - {endDate:MM/dd/yyyy}";

    var query = new Dictionary<string, string>();
    if (!string.IsNullOrEmpty(name))
      query.Add("tournament_search[name]", name);
    if (!string.IsNullOrEmpty(format))
      query.Add("tournament_search[format]", format.ToLower());

    query.Add("tournament_search[date_range]", dateRange);
    query.Add("commit", "Search");

    using var content = new FormUrlEncodedContent(query);
    var queryString = await content.ReadAsStringAsync();
    var baseUrl = "https://www.mtggoldfish.com/tournament_searches/create";
    var url = $"{baseUrl}?{queryString}";

    int page = 1;
    while (true)
    {
      IDocument doc;
      try
      {
        doc = await GetDocumentAsync($"{url}&page={page}");
      }
      catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.BadRequest)
      {
        // MTGGoldfish returns 400 if the page number is out of range.
        break;
      }

      page++;

      var table = doc.QuerySelector("table.table.table-striped");
      if (table == null) break;

      var rows = table.QuerySelectorAll("tr > td:nth-child(2) > a");
      if (!rows.Any()) break;

      foreach (var node in rows)
      {
        var href = node.GetAttribute("href");
        if (href == null) continue;

        var id = int.Parse(href.Split('/').Last());
        var eventName = node.TextContent.Trim();
        yield return (id, eventName);
      }

      // Rate limiting: wait between requests to avoid overwhelming the server
      await Task.Delay(TimeSpan.FromSeconds(2));
    }
  }

  public static async Task<Dictionary<string, int>> GetEventArchetypesAsync(string url)
  {
    var archetypes = new Dictionary<string, int>();
    var doc = await GetDocumentAsync(url);

    var table = doc.QuerySelectorAll("table")
      .FirstOrDefault(t =>
      {
        var headers = t.QuerySelectorAll("th")
          .Select(h => h.TextContent.Trim())
          .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return headers.Contains("Deck")
          && headers.Contains("Percentage")
          && headers.Contains("Total");
      });

    if (table == null) return archetypes;

    var rows = table.QuerySelectorAll("tr > td:first-child > a[href*='/archetype/']");
    foreach (var node in rows)
    {
      var href = node.GetAttribute("href");
      if (href == null) continue;

      var match = Regex.Match(href, @"/archetype/(\d+)");
      if (!match.Success) continue;

      var id = int.Parse(match.Groups[1].Value);
      var name = node.TextContent.Trim();
      archetypes[name] = id;
    }

    return archetypes;
  }

  public static async Task<IReadOnlyList<EventDeckRow>> GetPlayerArchetypesAsync(string url)
  {
    var playerArchetypes = new List<EventDeckRow>();
    var archetypes = await GetEventArchetypesAsync(url);

    int pageNum = 1;
    int maxPages = 10; // Default fallback
    bool hasMaxPages = false;

    while (pageNum <= maxPages)
    {
      var pagedUrl = pageNum == 1 ? url : $"{url}?page={pageNum}";
      var doc = await GetDocumentAsync(pagedUrl);

      var parsedRows = await GoldfishHtmlParser.ParseEventDeckRowsAsync(
        doc.DocumentElement?.OuterHtml ?? "",
        archetypes);
      if (parsedRows.Count == 0) break;

      // Try to find pagination info to get actual max pages
      if (!hasMaxPages)
      {
        var pagination = doc.QuerySelector(".pagination, .paginate, div.pagination, .pagination-controls, .paging, .tournament-pagination-info");
        if (pagination != null)
        {
          var paginationText = pagination.TextContent;
          var match = System.Text.RegularExpressions.Regex.Match(paginationText, @"(\d+)\s+pages?|page\s+(\d+)\s+of\s+(\d+)|(\d+)/(\d+)|(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
          if (match.Success)
          {
            // Try to extract max page from various formats
            var total = match.Groups[6].Success ? int.Parse(match.Groups[6].Value) :
                        match.Groups[3].Success ? int.Parse(match.Groups[3].Value) :
                        match.Groups[5].Success ? int.Parse(match.Groups[5].Value) :
                        maxPages;

            maxPages = total;
            hasMaxPages = true;
          }
        }
        else
        {
          // No pagination element found - assume single page tournament
          hasMaxPages = true;
          maxPages = 1;
        }
      }

      int initialPlayerCount = playerArchetypes.Count;
      foreach (var row in parsedRows)
      {
        if (playerArchetypes.Any(deck => deck.GoldfishDeckId == row.GoldfishDeckId))
          continue;

        playerArchetypes.Add(row);
      }

      if (playerArchetypes.Count == initialPlayerCount) break;

      pageNum++;

      // Rate limiting: wait between paginated requests
      await Task.Delay(TimeSpan.FromSeconds(2));
    }

    // For unmatched decks, fetch individual deck pages.
    for (int index = 0; index < playerArchetypes.Count; index++)
    {
      var data = playerArchetypes[index];
      if (data.GoldfishDeckId > 0 && data.ArchetypeId == null)
      {
        try
        {
          var deckDoc = await GetDeckWidgetDocumentAsync(data.GoldfishDeckId);
          var info = deckDoc.QuerySelector("p.deck-container-information");
          var archLink = info?.QuerySelectorAll("a").FirstOrDefault(l => l.GetAttribute("href").Contains("/archetype/"));

          if (archLink != null)
          {
            string archName = archLink.TextContent.Trim();
            int? archId = (archName != null && archetypes.TryGetValue(archName, out int id)) ? id : (int?)null;
            playerArchetypes[index] = data with
            {
              Archetype = archName ?? "",
              ArchetypeId = archId
            };
          }
        }
        catch (Exception ex)
        {
          Log.Trace(
            "Could not inspect MTGGoldfish deck {DeckId} for {Player}: {Message}",
            data.GoldfishDeckId,
            data.Player,
            ex.Message);
        }
      }

      // Rate limiting: wait between individual deck fetches.
      await Task.Delay(TimeSpan.FromSeconds(2));
    }

    return playerArchetypes;
  }

  /// <summary>
  /// Matches MTGO decks to Goldfish rows without requiring the display names
  /// to agree. Goldfish can publish a player as Anonymous, so names are only
  /// the first matching signal; placement and exact deck contents are stable
  /// fallbacks.
  /// </summary>
  private static async Task<Dictionary<int, EventDeckRow>> MatchEventDecksAsync(
    IEnumerable<DeckEntry> mtgoDecks,
    IEnumerable<EventDeckRow> goldfishRows,
    IReadOnlyDictionary<string, int> standingRanks,
    string eventName)
  {
    var allMtgo = mtgoDecks.ToArray();
    var allGoldfish = goldfishRows
      .Where(row => row.GoldfishDeckId > 0)
      .ToArray();
    var allMtgoCandidates = allMtgo.Select(deck =>
      new GoldfishDeckMatcher.DeckCandidate(
        deck.Id,
        deck.Player,
        standingRanks.TryGetValue(deck.Player, out int rank) ? rank : null));
    var allGoldfishCandidates = allGoldfish.Select(row =>
      new GoldfishDeckMatcher.DeckCandidate(
        row.GoldfishDeckId,
        row.Player,
        row.Place));

    var matchedIds = new Dictionary<int, int>(
      GoldfishDeckMatcher.Match(allMtgoCandidates, allGoldfishCandidates));
    var unmatchedMtgo = allMtgo
      .Where(deck => !matchedIds.ContainsKey(deck.Id))
      .ToArray();
    var unmatchedGoldfish = allGoldfish
      .Where(row => !matchedIds.Values.Contains(row.GoldfishDeckId))
      .ToArray();

    if (unmatchedMtgo.Length == 0 || unmatchedGoldfish.Length == 0)
      return ToRows(matchedIds, allGoldfish);

    // Finally compare the complete mainboard/sideboard export. Do not force
    // a match when multiple lists are identical; that would attach a valid
    // archetype to the wrong deck ID.
    var goldfishFingerprints = new Dictionary<int, string>();
    foreach (var row in unmatchedGoldfish)
    {
      try
      {
        var contents = await GetDeckContentsAsync(row.GoldfishDeckId);
        string fingerprint = GoldfishDeckMatcher.Fingerprint(
          contents.MainBoard.Select(card => (card.Key, card.Value)),
          contents.SideBoard.Select(card => (card.Key, card.Value)));
        if (contents.MainBoard.Count > 0)
          goldfishFingerprints[row.GoldfishDeckId] = fingerprint;
        await Task.Delay(TimeSpan.FromSeconds(2));
      }
      catch (Exception ex)
      {
        Log.Trace(
          "Could not compare MTGGoldfish deck {DeckId} in {Event}: {Message}",
          row.GoldfishDeckId,
          eventName,
          ex.Message);
      }
    }

    var contentMtgoCandidates = unmatchedMtgo.Select(deck =>
      new GoldfishDeckMatcher.DeckCandidate(
        deck.Id,
        deck.Player,
        standingRanks.TryGetValue(deck.Player, out int rank) ? rank : null,
        Fingerprint: GoldfishDeckMatcher.Fingerprint(
          deck.MainBoard.Select(card => (card.Name, card.Quantity)),
          deck.SideBoard.Select(card => (card.Name, card.Quantity)))));
    var contentGoldfishCandidates = unmatchedGoldfish
      .Where(row => goldfishFingerprints.ContainsKey(row.GoldfishDeckId))
      .Select(row => new GoldfishDeckMatcher.DeckCandidate(
        row.GoldfishDeckId,
        row.Player,
        row.Place,
        Fingerprint: goldfishFingerprints[row.GoldfishDeckId]));

    foreach (var pair in GoldfishDeckMatcher.Match(
      contentMtgoCandidates,
      contentGoldfishCandidates))
    {
      matchedIds[pair.Key] = pair.Value;
    }

    return ToRows(matchedIds, allGoldfish);

    static Dictionary<int, EventDeckRow> ToRows(
      IReadOnlyDictionary<int, int> matchedIds,
      IEnumerable<EventDeckRow> rows)
    {
      var rowsById = rows.ToDictionary(row => row.GoldfishDeckId);
      return matchedIds
        .Where(pair => rowsById.ContainsKey(pair.Value))
        .ToDictionary(pair => pair.Key, pair => rowsById[pair.Value]);
    }
  }

  public static async Task<LeagueData> GetLeagueDataAsync(int tournamentId)
  {
    string goldfishTournamentUrl = $"https://www.mtggoldfish.com/tournament/{tournamentId}";
    var firstPage = await GetDocumentAsync(goldfishTournamentUrl);
    var mtgoUrl = firstPage.QuerySelectorAll("a")
      .Select(a => a.GetAttribute("href"))
      .FirstOrDefault(href => href?.Contains("mtgo.com/decklist/", StringComparison.OrdinalIgnoreCase) == true);

    var archetypes = new Dictionary<string, int>();
    var breakdown = firstPage.QuerySelectorAll("table")
      .FirstOrDefault(t =>
      {
        var headers = t.QuerySelectorAll("th")
          .Select(h => h.TextContent.Trim())
          .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return headers.Contains("Deck")
          && headers.Contains("Percentage")
          && headers.Contains("Total");
      });

    if (breakdown != null)
    {
      foreach (var node in breakdown.QuerySelectorAll("tr > td:first-child > a[href*='/archetype/']"))
      {
        var href = node.GetAttribute("href");
        var match = Regex.Match(href ?? "", @"/archetype/(\d+)");
        if (match.Success)
          archetypes[node.TextContent.Trim()] = int.Parse(match.Groups[1].Value);
      }
    }

    var rows = new List<LeagueDeckRow>();
    var seenDeckIds = new HashSet<int>();
    for (int page = 1; page <= 100; page++)
    {
      IDocument doc;
      try
      {
        if (page == 1)
        {
          doc = firstPage;
        }
        else
        {
          await Task.Delay(TimeSpan.FromSeconds(2));
          doc = await GetDocumentAsync($"{goldfishTournamentUrl}?page={page}");
        }
      }
      catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.BadRequest)
      {
        break;
      }

      var table = doc.QuerySelectorAll("table.table-tournament")
        .FirstOrDefault(t => t.QuerySelector("th")?.TextContent.Contains("Place", StringComparison.OrdinalIgnoreCase) == true);
      if (table == null) break;

      int rowsBeforePage = rows.Count;
      foreach (var row in table.QuerySelectorAll("tr").Where(r => r.GetAttribute("style") != "display: none;"))
      {
        var cells = row.QuerySelectorAll("td").ToList();
        if (cells.Count < 3) continue;

        var deckLink = cells[1].QuerySelector("a[href*='/deck/']");
        var playerLink = cells[2].QuerySelector("a[href*='/player/']");
        if (deckLink == null || playerLink == null) continue;

        var deckHref = deckLink.GetAttribute("href") ?? "";
        var idMatch = Regex.Match(deckHref, @"/deck/(?<id>\d+)");
        if (!idMatch.Success) continue;

        int deckId = int.Parse(idMatch.Groups["id"].Value);
        if (!seenDeckIds.Add(deckId)) continue;

        string label = deckLink.TextContent.Trim();
        string player = playerLink.TextContent.Trim();
        string record = NormalizeRecord(cells[0].TextContent);
        string? fallback = label.Split(' ').Length > 1 ? string.Join(" ", label.Split(' ').Skip(1)) : null;
        int? archetypeId = archetypes.ContainsKey(label)
          ? archetypes[label]
          : (fallback != null && archetypes.ContainsKey(fallback) ? archetypes[fallback] : (int?)null);
        string archetype = archetypeId.HasValue
          ? (archetypes.ContainsKey(label) ? label : fallback!)
          : label;

        rows.Add(new LeagueDeckRow(
          deckId,
          label,
          player,
          record,
          archetype,
          archetypeId));
      }

      // Some Goldfish pages repeat the last page instead of returning a clear
      // end marker. Stop as soon as pagination yields no new deck IDs.
      if (rows.Count == rowsBeforePage) break;
    }

    return new LeagueData(mtgoUrl, rows);

    static string NormalizeRecord(string? value)
    {
      var normalized = Regex.Replace(value ?? "", @"\s+", "");
      var match = Regex.Match(normalized, @"^(?<wins>\d+)-(?<losses>\d+)(?:-(?<draws>\d+))?$");
      return match.Success
        ? $"{match.Groups["wins"].Value}-{match.Groups["losses"].Value}-{(match.Groups["draws"].Success ? match.Groups["draws"].Value : "0")}"
        : "5-0-0";
    }
  }

  /// <summary>
  /// Downloads an MTGGoldfish text deck export for exact cross-source matching.
  /// The first block is the mainboard and the block after the blank line is the
  /// sideboard.
  /// </summary>
  public static async Task<DeckContents> GetDeckContentsAsync(int deckId)
  {
    string text = await GetStringAsync(
      $"https://www.mtggoldfish.com/deck/download/{deckId}");
    var mainBoard = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    var sideBoard = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    bool sideboard = false;

    foreach (string rawLine in text.Replace("\r", "").Split('\n'))
    {
      string line = rawLine.Trim();
      if (line.Length == 0)
      {
        if (mainBoard.Count > 0) sideboard = true;
        continue;
      }

      var match = Regex.Match(line, @"^(?<qty>\d+)\s+(?<name>.+)$");
      if (!match.Success) continue;

      int quantity = int.Parse(match.Groups["qty"].Value);
      string name = match.Groups["name"].Value.Trim();
      var board = sideboard ? sideBoard : mainBoard;
      board[name] = board.TryGetValue(name, out int existing)
        ? existing + quantity
        : quantity;
    }

    if (mainBoard.Count == 0)
      throw new InvalidOperationException(
        $"MTGGoldfish deck export {deckId} did not contain a mainboard.");

    return new DeckContents(mainBoard, sideBoard);
  }

  /// <summary>
  /// Updates archetype entries for events in the database.
  /// </summary>
  public static async Task<ArchetypeUpdateResult> UpdateArchetypesAsync()
  {
    var stopwatch = Stopwatch.StartNew();
    // Recover archetypes missed earlier this month. The repository enforces
    // the current-month lower bound even when this rolling window is longer.
    var unlabeledEvents = (await Database.EventRepository
      .GetUnlabeledEventsAsync(30))
      .ToArray();
    if (unlabeledEvents.Length > 0)
    {
      Log.Information(
        "Starting MTGGoldfish pass for {EventCount} event(s).",
        unlabeledEvents.Length);
    }
    int eligibleEvents = 0;
    int matchedEvents = 0;
    int updatedEvents = 0;
    int updatedDecks = 0;
    int unresolvedEvents = 0;
    int failures = 0;

    foreach (var @event in unlabeledEvents)
    {
      try
      {
        var decks = (await Database.EventRepository
          .GetDecksByEventAsync(@event.Id))
          .ToArray();
        if (decks.Length < 4)
        {
          unresolvedEvents++;
          continue;
        }
        eligibleEvents++;

        // Construct the source MTGO URL to match against (mimics GetMTGOUrl)
        var sourceUrl = $"https://www.mtgo.com/decklist/{@event.Name.ToLower().Replace(" ", "-")}-{@event.Date:yyyy-MM-dd}{@event.Id}";

        // Use the name prefix for searching (the part before the first " - ")
        string namePrefix = @event.Name.Split(" - ")[0];

        // Search for candidate matches on MTGGoldfish
        var startDate = @event.Date.AddDays(-1);
        var endDate = @event.Date.AddDays(2);

        string? matchedUrl = null;
        await foreach (var candidate in GetEventsAsync(namePrefix, @event.Format.ToString(), startDate, endDate))
        {
          // Optimization: Align with jobs.ts and FilterEventList logic.
          // Goldfish often formats tournament names as "Prefix #EventID" or "Prefix - Suffix #EventID".
          bool containsId = candidate.Name.Contains(@event.Id.ToString());
          bool startsWithPrefix = candidate.Name.StartsWith(namePrefix, StringComparison.OrdinalIgnoreCase);

          // If the Goldfish title has a different ID, it's definitely not our event.
          // MTGGoldfish IDs are prefixed with '#' in the tournament name list.
          if (candidate.Name.Contains("#") && !containsId)
          {
            continue;
          }

          // If it doesn't even contain the prefix, it's likely a false positive from the search.
          if (!startsWithPrefix && !candidate.Name.Contains(namePrefix, StringComparison.OrdinalIgnoreCase))
          {
            continue;
          }

          var url = $"https://www.mtggoldfish.com/tournament/{candidate.Id}";
          var doc = await GetDocumentAsync(url);
          var match = doc.QuerySelectorAll("div > p > a").FirstOrDefault(a => a.GetAttribute("href").Contains("mtgo.com/decklist/"))?.GetAttribute("href");

          if (match == sourceUrl || match?.EndsWith(@event.Id.ToString()) == true)
          {
            matchedUrl = url;
            break;
          }
        }

        if (matchedUrl != null)
        {
          matchedEvents++;
          var goldfishRows = await GetPlayerArchetypesAsync(matchedUrl);
          var standingRanks = await Database.EventRepository
            .GetStandingRanksByEventAsync(@event.Id);
          var matchedDecks = await MatchEventDecksAsync(
            decks,
            goldfishRows,
            standingRanks,
            @event.Name);

          var archetypeEntries = new List<Database.Schemas.ArchetypeEntry>();
          foreach (var deck in decks)
          {
            if (matchedDecks.TryGetValue(deck.Id, out var goldfishRow))
            {
              archetypeEntries.Add(new Database.Schemas.ArchetypeEntry(
                goldfishRow.GoldfishDeckId,
                deck.Id,
                goldfishRow.Label,
                goldfishRow.Archetype,
                goldfishRow.ArchetypeId
              ));
            }
          }

          if (archetypeEntries.Any())
          {
            await Database.EventRepository.AddArchetypeEntries(archetypeEntries);
            updatedEvents++;
            updatedDecks += archetypeEntries.Count;
            if (archetypeEntries.Count < decks.Length ||
                archetypeEntries.All(entry => !entry.ArchetypeId.HasValue))
            {
              unresolvedEvents++;
            }
          }
          else
          {
            unresolvedEvents++;
          }
        }
        else
        {
          unresolvedEvents++;
        }
      }
      catch (Exception ex)
      {
        failures++;
        Log.Warning(
          "MTGGoldfish update failed for {Name} #{EventId}: {Message}",
          @event.Name,
          @event.Id,
          ex.Message);
      }

      // Rate limiting: wait between search cycles for different events
      await Task.Delay(TimeSpan.FromSeconds(2));
    }

    if (eligibleEvents > 0)
    {
      Log.Information(
        "MTGGoldfish pass complete: matched {MatchedEvents}/{EventCount} events, wrote {UpdatedDecks} labels across {UpdatedEvents} events; unresolved={UnresolvedEvents}, failures={Failures}, duration={DurationSeconds:F1}s.",
        matchedEvents,
        eligibleEvents,
        updatedDecks,
        updatedEvents,
        unresolvedEvents,
        failures,
        stopwatch.Elapsed.TotalSeconds);
    }

    return new ArchetypeUpdateResult(
      eligibleEvents,
      matchedEvents,
      updatedEvents,
      updatedDecks,
      unresolvedEvents,
      failures);
  }
}
