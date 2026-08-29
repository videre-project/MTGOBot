/** @file
  Copyright (c) 2026, Cory Bennett. All rights reserved.
  SPDX-License-Identifier: Apache-2.0
**/

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using AngleSharp;
using AngleSharp.Dom;


namespace Scraper;

/// <summary>
/// Pure HTML parsing for MTGGoldfish tournament result rows.
/// </summary>
public static class GoldfishHtmlParser
{
  public sealed record EventDeckRow(
    int GoldfishDeckId,
    string Label,
    string Player,
    int? Place,
    string Archetype,
    int? ArchetypeId);

  public static async Task<IReadOnlyList<EventDeckRow>> ParseEventDeckRowsAsync(
    string html,
    IReadOnlyDictionary<string, int> archetypes)
  {
    var context = BrowsingContext.New(Configuration.Default);
    var document = await context.OpenAsync(request => request.Content(html));
    var table = document.QuerySelectorAll("table.table-tournament")
      .FirstOrDefault(t =>
        t.QuerySelector("th")?.TextContent.Contains(
          "Place",
          StringComparison.OrdinalIgnoreCase) == true);

    if (table == null)
      return [];

    var rows = new List<EventDeckRow>();
    foreach (var row in table.QuerySelectorAll("tr")
      .Where(r => r.GetAttribute("style") != "display: none;"))
    {
      var links = row.QuerySelectorAll("td > a").ToList();
      if (links.Count < 3)
        continue;

      string label = links[0].TextContent.Trim();
      string player = links[1].TextContent.Trim();
      if (label.Length == 0 || player.Length == 0)
        continue;

      var idMatch = Regex.Match(
        links[2].GetAttribute("href") ?? "",
        @"\((\d+)\)");
      if (!idMatch.Success ||
          !int.TryParse(idMatch.Groups[1].Value, out int deckId) ||
          deckId == 0 ||
          rows.Any(deck => deck.GoldfishDeckId == deckId))
      {
        continue;
      }

      string? fallback = label.Split(' ').Length > 1
        ? string.Join(" ", label.Split(' ').Skip(1))
        : null;
      string? archetype = archetypes.ContainsKey(label)
        ? label
        : fallback != null && archetypes.ContainsKey(fallback)
          ? fallback
          : null;

      rows.Add(new EventDeckRow(
        deckId,
        label,
        player,
        ParsePlace(row.QuerySelector("td")?.TextContent),
        archetype ?? label,
        archetype != null ? archetypes[archetype] : null));
    }

    return rows;
  }

  private static int? ParsePlace(string? value)
  {
    var match = Regex.Match(value ?? "", @"\d+");
    return match.Success && int.TryParse(match.Value, out int place)
      ? place
      : null;
  }
}
