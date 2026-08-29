/** @file
  Copyright (c) 2026, Cory Bennett. All rights reserved.
  SPDX-License-Identifier: Apache-2.0
**/

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using Newtonsoft.Json.Linq;

using MTGOSDK.Core.Logging;

using Database;
using Database.Schemas;
using Database.Types;


namespace Scraper;

public class LeagueScraper
{
  public record LeagueCandidate(
    int GoldfishTournamentId,
    string Name,
    FormatType Format,
    DateTime Date);

  public record LeagueDiscoveryResult(
    IReadOnlyList<LeagueCandidate> Candidates,
    bool HadFailures);

  public enum LeagueImportState
  {
    Complete,
    Incomplete
  }

  public record LeagueImportResult(
    LeagueImportState State,
    bool Changed,
    int DecksAdded,
    int DecksPresent);

  private record ParsedMtgoDeck(
    string Player,
    JToken Json,
    DeckEntry Deck,
    string Record);

  private static readonly FormatType[] Formats =
  [
    FormatType.Standard,
    FormatType.Modern,
    FormatType.Pioneer,
    FormatType.Vintage,
    FormatType.Legacy,
    FormatType.Pauper
  ];

  /// <summary>
  /// Discovers official League publications over the rolling source window.
  /// Discovery is separate from import so failed or incomplete candidates can
  /// be retried without repeating every format search.
  /// </summary>
  public static async Task<LeagueDiscoveryResult> DiscoverAsync(int days = 14)
  {
    var endDate = DateTime.UtcNow.Date.AddDays(1);
    var monthStart = new DateTime(
      DateTime.UtcNow.Year,
      DateTime.UtcNow.Month,
      1,
      0,
      0,
      0,
      DateTimeKind.Utc);
    var startDate = DateTime.UtcNow.Date.AddDays(-days);
    if (startDate < monthStart)
      startDate = monthStart;
    var candidates = new Dictionary<int, LeagueCandidate>();
    bool hadFailures = false;

    foreach (var format in Formats)
    {
      try
      {
        await foreach (var candidate in GoldfishScraper.GetEventsAsync(
          "League",
          format.ToString(),
          startDate,
          endDate))
        {
          if (!TryParseOfficialLeague(candidate.Name, out var parsedFormat, out var date) ||
              parsedFormat != format)
          {
            continue;
          }

          candidates[candidate.Id] = new LeagueCandidate(
            candidate.Id,
            candidate.Name,
            format,
            date);
        }
      }
      catch (Exception ex)
      {
        hadFailures = true;
        Log.Error(
          "Failed to discover MTGGoldfish {Format} Leagues: {Message}",
          format,
          ex.Message);
      }
    }

    Log.Information(
      "League discovery complete: found {Count} candidate(s); failures={HadFailures}.",
      candidates.Count,
      hadFailures);
    return new LeagueDiscoveryResult(candidates.Values.ToArray(), hadFailures);
  }

  /// <summary>
  /// Reconciles one League publication. MTGO deck IDs are authoritative and
  /// additive; MTGGoldfish contributes standings and archetype metadata.
  /// </summary>
  public static async Task<LeagueImportResult> ImportAsync(LeagueCandidate candidate)
  {
    var goldfishData = await GoldfishScraper.GetLeagueDataAsync(
      candidate.GoldfishTournamentId);
    if (goldfishData.Rows.Count == 0)
    {
      Log.Trace(
        "MTGGoldfish League tournament {GoldfishId} had no deck rows.",
        candidate.GoldfishTournamentId);
      return Incomplete();
    }

    if (goldfishData.MtgoUrl == null)
    {
      Log.Trace(
        "MTGGoldfish League {Name} did not provide an MTGO decklist URL.",
        candidate.Name);
      return Incomplete();
    }

    JObject? mtgoData = await MTGODecklistScraper.GetDecklistDataFromUrl(
      goldfishData.MtgoUrl);
    if (mtgoData == null)
    {
      Log.Trace(
        "Could not load MTGO.com League page for {Name} at {Url}.",
        candidate.Name,
        goldfishData.MtgoUrl);
      return Incomplete();
    }

    var mtgoDecks = mtgoData["decklists"] as JArray;
    if (mtgoDecks == null || mtgoDecks.Count == 0)
    {
      Log.Trace(
        "MTGO.com League page for {Name} currently has no embedded decklists at {Url}.",
        candidate.Name,
        goldfishData.MtgoUrl);
      return Incomplete();
    }

    int sourceEventId = GetLeagueEventId(
      mtgoData,
      candidate.GoldfishTournamentId);
    var rawDecks = new Dictionary<int, ParsedMtgoDeck>();
    int invalidDecks = 0;

    foreach (var deckJson in mtgoDecks)
    {
      string? player = deckJson["player"]?.ToObject<string>()?.Trim();
      if (string.IsNullOrWhiteSpace(player))
      {
        invalidDecks++;
        continue;
      }

      try
      {
        var deck = new DeckEntry(sourceEventId, player, deckJson);
        if (deck.MainBoard.Length == 0)
        {
          invalidDecks++;
          continue;
        }

        rawDecks[deck.Id] = new ParsedMtgoDeck(
          player,
          deckJson,
          deck,
          GetMtgoRecord(deckJson));
      }
      catch (Exception ex)
      {
        invalidDecks++;
        Log.Trace(
          "Skipping invalid MTGO decklist for {Player} in League {Name}: {Message}",
          player,
          candidate.Name,
          ex.Message);
      }
    }

    if (rawDecks.Count == 0)
    {
      Log.Warning("League {Name} had no importable MTGO decklists.", candidate.Name);
      return Incomplete();
    }

    int eventId = sourceEventId;
    if (!await EventRepository.EventExists(eventId))
    {
      int? existingEventId = await EventRepository.FindLeagueEventByDeckIdsAsync(
        rawDecks.Keys,
        candidate.Format,
        candidate.Date);
      if (existingEventId.HasValue)
      {
        Log.Trace(
          "Matched League {Name} to existing event {EventId} by deck IDs; source event ID was {SourceEventId}.",
          candidate.Name,
          existingEventId.Value,
          eventId);
        eventId = existingEventId.Value;
      }
    }

    var metadataByMtgoDeck = await MatchGoldfishMetadataAsync(
      rawDecks.Values,
      goldfishData.Rows,
      candidate.Name);
    var players = new Dictionary<string, PlayerEntry>(StringComparer.OrdinalIgnoreCase);
    var decks = new Dictionary<int, DeckEntry>();
    var archetypes = new List<ArchetypeEntry>();

    foreach (var rawDeck in rawDecks.Values)
    {
      var deckEntry = new DeckEntry(eventId, rawDeck.Player, rawDeck.Json);
      players[rawDeck.Player] = new PlayerEntry(rawDeck.Player);
      decks[deckEntry.Id] = deckEntry;

      if (metadataByMtgoDeck.TryGetValue(rawDeck.Deck.Id, out var row))
      {
        archetypes.Add(new ArchetypeEntry(
          row.GoldfishDeckId,
          deckEntry.Id,
          row.Label,
          row.Archetype,
          row.ArchetypeId));
      }
    }

    // The current database shape permits one standing per player. When a
    // player has several published lists, retain one deterministic best record
    // while preserving every deck row above.
    var standings = rawDecks.Values
      .GroupBy(deck => deck.Player, StringComparer.OrdinalIgnoreCase)
      .Select(group => group
        .OrderByDescending(deck => RecordWins(deck.Record))
        .ThenBy(deck => RecordLosses(deck.Record))
        .ThenBy(deck => deck.Deck.Id)
        .First())
      .ToDictionary(
        deck => deck.Player,
        deck => new StandingEntry(eventId, deck.Player, deck.Record),
        StringComparer.OrdinalIgnoreCase);

    int rounds = standings.Values
      .Select(standing => standing.Record.Split('-').Select(int.Parse).Sum())
      .DefaultIfEmpty(5)
      .Max();

    var result = await EventRepository.MergeLeagueEventPayload(
      new EventEntry(
        eventId,
        $"{candidate.Format} League",
        candidate.Date,
        candidate.Format,
        EventType.League,
        Math.Max(5, rounds),
        Math.Max(4, Math.Max(goldfishData.Rows.Count, players.Count))),
      players.Values,
      standings.Values,
      decks.Values,
      archetypes);

    bool incomplete = invalidDecks > 0 || rawDecks.Count < goldfishData.Rows.Count;
    if (result.Changed)
    {
      Log.Information(
        "Imported {Name} as event {EventId}: decks={DecksPresent} (+{DecksAdded}), metadata={MetadataCount}, incomplete={Incomplete}.",
        candidate.Name,
        result.EventId,
        result.DecksPresent,
        result.DecksAdded,
        archetypes.Count,
        incomplete);
    }

    return new LeagueImportResult(
      incomplete ? LeagueImportState.Incomplete : LeagueImportState.Complete,
      result.Changed,
      result.DecksAdded,
      result.DecksPresent);
  }

  private static LeagueImportResult Incomplete() =>
    new(LeagueImportState.Incomplete, false, 0, 0);

  private static bool TryParseOfficialLeague(
    string name,
    out FormatType format,
    out DateTime date)
  {
    foreach (var candidateFormat in Formats)
    {
      var match = Regex.Match(
        name,
        $"^{Regex.Escape(candidateFormat.ToString())} League (?<date>20\\d{{2}}-\\d{{2}}-\\d{{2}})(?: \\(\\d+\\))?$",
        RegexOptions.IgnoreCase);

      if (match.Success && DateTime.TryParse(match.Groups["date"].Value, out date))
      {
        format = candidateFormat;
        date = date.Date;
        return true;
      }
    }

    format = default;
    date = default;
    return false;
  }

  private static string GetMtgoRecord(JToken deck)
  {
    var wins = deck["wins"];
    int? winCount = wins?["wins"]?.ToObject<int?>();
    int? lossCount = wins?["losses"]?.ToObject<int?>();
    return winCount.HasValue && lossCount.HasValue
      ? $"{winCount.Value}-{lossCount.Value}-0"
      : "5-0-0";
  }

  private static int RecordWins(string record) => RecordPart(record, 0);
  private static int RecordLosses(string record) => RecordPart(record, 1);

  private static int RecordPart(string record, int index)
  {
    string[] parts = record.Split('-');
    return parts.Length > index && int.TryParse(parts[index], out int value)
      ? value
      : 0;
  }

  private static async Task<Dictionary<int, GoldfishScraper.LeagueDeckRow>>
    MatchGoldfishMetadataAsync(
      IEnumerable<ParsedMtgoDeck> mtgoDecks,
      IEnumerable<GoldfishScraper.LeagueDeckRow> goldfishRows,
      string leagueName)
  {
    var allMtgo = mtgoDecks.ToArray();
    var allGoldfish = goldfishRows.ToArray();
    var matches = new Dictionary<int, GoldfishScraper.LeagueDeckRow>();

    var initialMatches = GoldfishDeckMatcher.Match(
      allMtgo.Select(deck => new GoldfishDeckMatcher.DeckCandidate(
        deck.Deck.Id,
        deck.Player,
        Record: deck.Record)),
      allGoldfish.Select(row => new GoldfishDeckMatcher.DeckCandidate(
        row.GoldfishDeckId,
        row.Player,
        Record: row.Record)));
    AddRows(initialMatches, allGoldfish, matches);

    var unmatchedMtgo = allMtgo
      .Where(deck => !initialMatches.ContainsKey(deck.Deck.Id))
      .ToArray();
    var unmatchedGoldfish = allGoldfish
      .Where(row => !initialMatches.Values.Contains(row.GoldfishDeckId))
      .ToArray();

    var goldfishFingerprints = new Dictionary<int, string>();
    foreach (var row in unmatchedGoldfish)
    {
      try
      {
        var contents = await GoldfishScraper.GetDeckContentsAsync(row.GoldfishDeckId);
        if (contents.MainBoard.Count > 0)
        {
          goldfishFingerprints[row.GoldfishDeckId] = GoldfishDeckMatcher.Fingerprint(
            contents.MainBoard.Select(card => (card.Key, card.Value)),
            contents.SideBoard.Select(card => (card.Key, card.Value)));
        }
        await Task.Delay(TimeSpan.FromSeconds(2));
      }
      catch (Exception ex)
      {
        Log.Trace(
          "Could not compare Goldfish deck {DeckId} in {League}: {Message}",
          row.GoldfishDeckId,
          leagueName,
          ex.Message);
      }
    }

    var contentMatches = GoldfishDeckMatcher.Match(
      unmatchedMtgo.Select(deck => new GoldfishDeckMatcher.DeckCandidate(
        deck.Deck.Id,
        deck.Player,
        Record: deck.Record,
        Fingerprint: GoldfishDeckMatcher.Fingerprint(
          deck.Deck.MainBoard.Select(card => (card.Name, card.Quantity)),
          deck.Deck.SideBoard.Select(card => (card.Name, card.Quantity))))),
      unmatchedGoldfish
        .Where(row => goldfishFingerprints.ContainsKey(row.GoldfishDeckId))
        .Select(row => new GoldfishDeckMatcher.DeckCandidate(
          row.GoldfishDeckId,
          row.Player,
          Record: row.Record,
          Fingerprint: goldfishFingerprints[row.GoldfishDeckId])));
    AddRows(contentMatches, allGoldfish, matches);
    return matches;

    static void AddRows(
      IReadOnlyDictionary<int, int> ids,
      IEnumerable<GoldfishScraper.LeagueDeckRow> rows,
      Dictionary<int, GoldfishScraper.LeagueDeckRow> destination)
    {
      var rowsById = rows.ToDictionary(row => row.GoldfishDeckId);
      foreach (var pair in ids)
      {
        if (rowsById.TryGetValue(pair.Value, out var row))
          destination[pair.Key] = row;
      }
    }
  }

  private static int GetLeagueEventId(JObject? mtgoData, int goldfishTournamentId)
  {
    string? siteName = mtgoData?["site_name"]?.ToObject<string>();
    if (!string.IsNullOrWhiteSpace(siteName))
      return StableNegativeId($"event:mtgo-league:{siteName.Trim()}");

    string? playEventId = mtgoData?["playeventid"]?.ToObject<string>();
    string? publishDate = mtgoData?["publish_date"]?.ToObject<string>();
    if (!string.IsNullOrWhiteSpace(playEventId) && !string.IsNullOrWhiteSpace(publishDate))
      return StableNegativeId($"event:mtgo-league:{playEventId.Trim()}:{publishDate.Trim()}");

    return StableNegativeId($"event:mtggoldfish-league:{goldfishTournamentId}");
  }

  private static int StableNegativeId(string value)
  {
    uint hash = 2166136261;
    foreach (char c in value)
    {
      hash ^= c;
      hash *= 16777619;
    }

    return -1 - (int)(hash % 2147483646);
  }
}
