/** @file
  Copyright (c) 2025, Cory Bennett. All rights reserved.
  SPDX-License-Identifier: Apache-2.0
**/

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Newtonsoft.Json.Linq;

using Database.Types;
using Scraper;
using static Database.Sql;


namespace Database.Schemas;

public struct DeckEntry
{
  public int                Id        { get; set; }
  public int                EventId   { get; set; }
  public string             Player    { get; set; }
  public CardQuantityPair[] MainBoard { get; set; }
  public CardQuantityPair[] SideBoard { get; set; }

  public DeckEntry(
    int id,
    int eventId,
    string playerName,
    CardQuantityPair[] mainBoard,
    CardQuantityPair[] sideBoard)
  {
    this.Id        = id;
    this.EventId   = eventId;
    this.Player    = playerName;
    this.MainBoard = mainBoard;
    this.SideBoard = sideBoard;
  }

  public DeckEntry(int eventId, string playerName, JToken json)
    : this(
      GetDeckId(json),
      eventId,
      playerName,
      GetBoard(json, "main"),
      GetBoard(json, "sideboard"))
  { }

  private static int GetDeckId(JToken json)
  {
    int? deckTournamentId = json["decktournamentid"]?.ToObject<int?>();
    if (deckTournamentId.HasValue)
      return deckTournamentId.Value;

    int? leagueDeckId = GetLeagueDeckId(json);
    if (leagueDeckId.HasValue)
      return leagueDeckId.Value;

    throw new ArgumentException(
      "Deck JSON does not contain decktournamentid or leaguedeckid."
    );
  }

  private static CardQuantityPair[] GetBoard(JToken json, string key)
  {
    var cards = new List<CardQuantityPair>();
    foreach (var card in json[$"{key}_deck"] ?? new JArray())
      cards.Add(new CardQuantityPair(card));
    return cards.ToArray();
  }

  private static int? GetLeagueDeckId(JToken deck)
  {
    foreach (var board in new[] { "main_deck", "sideboard_deck" })
    {
      foreach (var card in deck[board] ?? new JArray())
      {
        int? value = card["leaguedeckid"]?.ToObject<int?>();
        if (value.HasValue) return value.Value;
      }
    }
    return null;
  }

  /// <summary>
  /// Extracts deck entries for a persisted event and participant collection.
  /// </summary>
  /// <param name="eventEntry">The persisted event metadata.</param>
  /// <param name="participants">Players persisted from the MTGO event.</param>
  /// <returns>A collection of deck entries.</returns>
  /// <exception cref="Exception">Thrown if the API call fails.</exception>
  public static async Task<ICollection<DeckEntry>> FromEvent(
    EventEntry eventEntry,
    IEnumerable<PlayerEntry> participants)
  {
    var playerIds = participants.Select(player => player.Id).ToHashSet();
    var playerNames = participants
      .Select(player => player.Name)
      .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Extract the decklists posted on the DayBreak Census API.
    var decks = new List<DeckEntry>();
    var json = await MTGODecklistScraper.GetDecklists(
      eventEntry.Id,
      eventEntry.Name,
      eventEntry.Date
    );

    if (json == null)
    {
      throw new Exception($"Failed to fetch decklists for event {eventEntry.Id}");
    }

    foreach (var deck in json)
    {
      int? playerId = deck["loginid"]?.ToObject<int?>();
      string? playerName = deck["player"]?.ToObject<string>()?.Trim();

      // Player IDs can be replaced by stable synthetic IDs when MTGO reuses an
      // ID after a rename. Match either persisted identity component so the
      // worker can reconstruct the event whitelist without a live Tournament.
      if ((!playerId.HasValue || !playerIds.Contains(playerId.Value)) &&
          (string.IsNullOrWhiteSpace(playerName) || !playerNames.Contains(playerName)))
        continue;

      var deckEntry = new DeckEntry(eventEntry.Id, playerName!, deck);
      decks.Add(deckEntry);
    }

    return decks;
  }

  public override string ToString() =>
    string.Format(
      "({0}, {1}, {2}, {3}, {4})",
      Id, EventId, Literal(Player), MainBoard.FormatArray(), SideBoard.FormatArray()
    );
}
