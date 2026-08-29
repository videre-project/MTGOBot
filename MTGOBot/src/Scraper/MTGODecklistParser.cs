/** @file
  Copyright (c) 2026, Cory Bennett. All rights reserved.
  SPDX-License-Identifier: Apache-2.0
**/

using System;

using Newtonsoft.Json.Linq;


namespace Scraper;

/// <summary>
/// Extracts MTGO's embedded decklist payload without making network requests.
/// </summary>
public static class MTGODecklistParser
{
  public static JObject? Extract(string html)
  {
    const string marker = "window.MTGO.decklists.data";
    int markerIndex = html.IndexOf(marker, StringComparison.Ordinal);
    if (markerIndex < 0) return null;

    int equalsIndex = html.IndexOf("=", markerIndex, StringComparison.Ordinal);
    if (equalsIndex < 0) return null;

    int index = equalsIndex + 1;
    while (index < html.Length && char.IsWhiteSpace(html[index]))
      index++;

    if (index >= html.Length || html[index] != '{') return null;

    int start = index;
    int depth = 0;
    bool inString = false;
    bool escaped = false;

    for (; index < html.Length; index++)
    {
      char current = html[index];

      if (inString)
      {
        if (escaped)
          escaped = false;
        else if (current == '\\')
          escaped = true;
        else if (current == '"')
          inString = false;
        continue;
      }

      if (current == '"')
        inString = true;
      else if (current == '{')
        depth++;
      else if (current == '}')
      {
        depth--;
        if (depth == 0)
        {
          index++;
          break;
        }
      }
    }

    if (depth != 0) return null;

    try
    {
      return JObject.Parse(html[start..index]);
    }
    catch
    {
      return null;
    }
  }
}
