/** @file
  Copyright (c) 2026, Cory Bennett. All rights reserved.
  SPDX-License-Identifier: Apache-2.0
**/

using System;
using System.Collections.Generic;
using System.Linq;


namespace Scraper;

/// <summary>
/// Resolves rows from MTGO and MTGGoldfish without trusting anonymized display
/// names as the only identity signal.
/// </summary>
public static class GoldfishDeckMatcher
{
  public record DeckCandidate(
    int Id,
    string Player,
    int? Place = null,
    string? Record = null,
    string? Fingerprint = null);

  /// <summary>
  /// Returns unambiguous MTGO-deck-ID to Goldfish-deck-ID matches.
  /// </summary>
  /// <remarks>
  /// Matching is intentionally conservative. A signal is used only when it
  /// identifies exactly one remaining row on each side. Identical decklists,
  /// tied placements, and duplicate display names are left unmatched.
  /// </remarks>
  public static IReadOnlyDictionary<int, int> Match(
    IEnumerable<DeckCandidate> mtgoDecks,
    IEnumerable<DeckCandidate> goldfishDecks)
  {
    var remainingMtgo = mtgoDecks.ToList();
    var remainingGoldfish = goldfishDecks.ToList();
    var matches = new Dictionary<int, int>();

    void AddMatches(
      IEnumerable<(DeckCandidate Mtgo, DeckCandidate Goldfish)> pairs)
    {
      foreach (var pair in pairs.ToArray())
      {
        matches[pair.Mtgo.Id] = pair.Goldfish.Id;
        remainingMtgo.Remove(pair.Mtgo);
        remainingGoldfish.Remove(pair.Goldfish);
      }
    }

    AddMatches(UniqueMatches(
      remainingMtgo,
      remainingGoldfish,
      deck => Normalize(deck.Player),
      row => Normalize(row.Player)));

    // A player can publish several lists. Record is used only together with
    // the same display name, so it cannot accidentally cross-match players.
    AddMatches(UniqueMatches(
      remainingMtgo,
      remainingGoldfish,
      deck => deck.Record == null ? null : $"{Normalize(deck.Player)}\0{Normalize(deck.Record)}",
      row => row.Record == null ? null : $"{Normalize(row.Player)}\0{Normalize(row.Record)}"));

    AddMatches(UniqueMatches(
      remainingMtgo,
      remainingGoldfish,
      deck => deck.Place,
      row => row.Place));

    AddMatches(UniqueMatches(
      remainingMtgo,
      remainingGoldfish,
      deck => deck.Fingerprint,
      row => row.Fingerprint));

    return matches;
  }

  /// <summary>
  /// Creates a stable fingerprint for a mainboard and sideboard card list.
  /// Card order is ignored while quantities and board boundaries are retained.
  /// </summary>
  public static string Fingerprint(
    IEnumerable<(string Name, int Quantity)> mainBoard,
    IEnumerable<(string Name, int Quantity)> sideBoard)
  {
    var mainCards = mainBoard.ToArray();
    if (mainCards.Length == 0)
      throw new ArgumentException("A deck fingerprint requires a mainboard.");

    return $"M:{BoardFingerprint(mainCards)};S:{BoardFingerprint(sideBoard)}";
  }

  private static IEnumerable<(DeckCandidate Mtgo, DeckCandidate Goldfish)> UniqueMatches(
    IReadOnlyCollection<DeckCandidate> mtgoDecks,
    IReadOnlyCollection<DeckCandidate> goldfishDecks,
    Func<DeckCandidate, object?> mtgoKey,
    Func<DeckCandidate, object?> goldfishKey)
  {
    var mtgoGroups = mtgoDecks
      .Select(deck => (Deck: deck, Key: mtgoKey(deck)))
      .Where(item => item.Key is not null)
      .GroupBy(item => item.Key!)
      .ToDictionary(group => group.Key, group => group.Select(item => item.Deck).ToArray());
    var goldfishGroups = goldfishDecks
      .Select(deck => (Deck: deck, Key: goldfishKey(deck)))
      .Where(item => item.Key is not null)
      .GroupBy(item => item.Key!)
      .ToDictionary(group => group.Key, group => group.Select(item => item.Deck).ToArray());

    foreach (var key in mtgoGroups.Keys.Intersect(goldfishGroups.Keys))
    {
      var mtgoMatches = mtgoGroups[key];
      var goldfishMatches = goldfishGroups[key];
      if (mtgoMatches.Length == 1 && goldfishMatches.Length == 1)
        yield return (mtgoMatches[0], goldfishMatches[0]);
    }
  }

  private static string Normalize(string value) =>
    value.Trim().ToUpperInvariant();

  private static string BoardFingerprint(IEnumerable<(string Name, int Quantity)> cards)
  {
    return string.Join(
      "|",
      cards
        .GroupBy(card => Normalize(card.Name), StringComparer.Ordinal)
        .Select(group => (Name: group.Key, Quantity: group.Sum(card => card.Quantity)))
        .OrderBy(card => card.Name, StringComparer.Ordinal)
        .Select(card => $"{card.Quantity}:{card.Name}"));
  }
}
