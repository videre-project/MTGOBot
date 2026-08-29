/** @file
  Copyright (c) 2025, Cory Bennett. All rights reserved.
  SPDX-License-Identifier: Apache-2.0
**/

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Dapper;
using Npgsql;

using MTGOSDK.Core.Security;
using MTGOSDK.Core.Logging;

using Database.Schemas;
using Database.Types;


namespace Database;

public class EventRepository
{
  private static readonly NpgsqlDataSource dataSource = GetDataSource();

  private static NpgsqlDataSource GetDataSource()
  {
    NpgsqlDataSourceBuilder dbDataSource = new(
      string.Join(";", new string[] {
        $"Host={DotEnv.Get("PGHOST")}",
        $"Port={DotEnv.Get("PGPORT") ?? "5432"}",
        $"Database={DotEnv.Get("PGDATABASE")}",
        $"Username={DotEnv.Get("PGUSER")}",
        $"Password={DotEnv.Get("PGPASSWORD")}",
        "Keepalive=15",
        "IncludeErrorDetail=true",
        "CommandTimeout=0",
      })
    );

    dbDataSource.MapEnum<FormatType>();
    dbDataSource.MapEnum<EventType>();
    dbDataSource.MapEnum<ResultType>();

    dbDataSource.MapComposite<CardQuantityPair>("cardquantitypair");
    dbDataSource.MapComposite<GameResult>("gameresult");

    var dataSource = dbDataSource.Build()
      ?? throw new Exception("Failed to build data source.");

    SqlMapper.AddTypeHandler(new DateOnlyTypeHandler());
    SqlMapper.AddTypeHandler(new CardQuantityPairArrayHandler());
    SqlMapper.AddTypeHandler(new GameResultArrayHandler());

    return dataSource;
  }

  /// <summary>
  /// Handler to convert between Postgres cardquantitypair[] and C# CardQuantityPair[].
  /// </summary>
  private class CardQuantityPairArrayHandler : SqlMapper.TypeHandler<CardQuantityPair[]>
  {
    public override void SetValue(System.Data.IDbDataParameter parameter, CardQuantityPair[] value)
    {
      parameter.Value = value;
    }

    public override CardQuantityPair[] Parse(object value)
    {
      return (CardQuantityPair[])value;
    }
  }

  /// <summary>
  /// Handler to convert between Postgres gameresult[] and C# GameResult[].
  /// </summary>
  private class GameResultArrayHandler : SqlMapper.TypeHandler<GameResult[]>
  {
    public override void SetValue(System.Data.IDbDataParameter parameter, GameResult[] value)
    {
      parameter.Value = value;
    }

    public override GameResult[] Parse(object value)
    {
      return (GameResult[])value;
    }
  }

  /// <summary>
  /// Handler to convert between Postgres DateOnly and C# DateTime.
  /// </summary>
  private class DateOnlyTypeHandler : SqlMapper.TypeHandler<DateTime>
  {
    public override void SetValue(System.Data.IDbDataParameter parameter, DateTime value)
    {
      parameter.Value = DateOnly.FromDateTime(value);
    }

    public override DateTime Parse(object value)
    {
      if (value is DateOnly dateOnly)
        return dateOnly.ToDateTime(TimeOnly.MinValue);
      
      if (value is DateTime dateTime)
        return dateTime;

      return Convert.ToDateTime(value);
    }
  }

  /// <summary>
  /// Retrieves a pooled connection to the database.
  /// </summary>
  /// <remarks>
  /// This connection should be disposed of after use to return it to the pool.
  /// </remarks>
  private static NpgsqlConnection GetConnection() => dataSource.OpenConnection();

  internal static async Task<NpgsqlConnection> GetConnectionAsync(
    CancellationToken cancellationToken = default) =>
    await dataSource.OpenConnectionAsync(cancellationToken);

  /// <summary>
  /// Waits until a database connection can be established, retrying on socket
  /// errors (e.g. pgpool not yet ready after system restart).
  /// </summary>
  public static async Task WaitForConnectionAsync()
  {
    var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(10);
    while (DateTime.UtcNow < deadline)
    {
      try
      {
        using var conn = dataSource.OpenConnection();
        return;
      }
      catch (NpgsqlException ex) when (ex.InnerException is System.Net.Sockets.SocketException)
      {
        Log.Information("Database not reachable, retrying in 30s...");
        await Task.Delay(TimeSpan.FromSeconds(30));
      }
    }
    throw new NpgsqlException("Database unavailable after 10 minutes.");
  }

  //
  // Database CRUD Operations
  //

  /// <summary>
  /// Checks whether an event with the given ID exists in the database.
  /// </summary>
  /// <param name="eventId">The ID of the event to check for.</param>
  /// <returns>Whether the event already exists in the database.</returns>
  public static async Task<bool> EventExists(int eventId)
  {
    using (var connection = GetConnection())
    {
      return await EventExists(connection, transaction: null, eventId);
    }
  }

  private static Task<bool> EventExists(
    NpgsqlConnection connection,
    NpgsqlTransaction? transaction,
    int eventId) =>
    connection.ExecuteScalarAsync<bool>(@"
      SELECT EXISTS (
        SELECT 1 FROM Events
        WHERE id = @EventId
      )
    ", new { EventId = eventId }, transaction);

  public static async Task<EventEntry?> GetEventAsync(int eventId)
  {
    using (var connection = GetConnection())
    {
      var events = await connection.QueryAsync<EventEntry>(@"
        SELECT *
        FROM Events
        WHERE id = @EventId
      ", new { EventId = eventId });
      return events.Select(@event => (EventEntry?)@event).SingleOrDefault();
    }
  }

  /// <summary>
  /// Returns current-month normal MTGO events whose decklists have not yet been
  /// imported. Preliminary events intentionally have no published decklists,
  /// while Leagues are reconciled by the League scraper. Limiting recovery to
  /// the current month avoids treating legacy database rows as worker jobs.
  /// </summary>
  public static async Task<IEnumerable<EventEntry>> GetEventsMissingDecklistsAsync()
  {
    using (var connection = GetConnection())
    {
      return await connection.QueryAsync<EventEntry>(@"
        SELECT e.*
        FROM Events e
        WHERE e.kind IN (
            'Challenge'::EventType,
            'Showcase'::EventType,
            'Qualifier'::EventType,
            'Championship'::EventType
          )
          AND e.date >= date_trunc('month', CURRENT_DATE)
          AND NOT EXISTS (
            SELECT 1
            FROM Decks d
            WHERE d.event_id = e.id
          )
        ORDER BY e.date DESC, e.id DESC
      ");
    }
  }

  public static async Task<IEnumerable<PlayerEntry>> GetEventPlayersAsync(int eventId)
  {
    using (var connection = GetConnection())
    {
      return await connection.QueryAsync<PlayerEntry>(@"
        SELECT p.id, p.name
        FROM Players p
        JOIN Standings s ON s.player = p.name
        WHERE s.event_id = @EventId
        ORDER BY s.rank NULLS LAST, p.name
      ", new { EventId = eventId });
    }
  }

  public static async Task<bool> EventHasDecklistsAsync(int eventId)
  {
    using (var connection = GetConnection())
    {
      return await connection.ExecuteScalarAsync<bool>(@"
        SELECT EXISTS (
          SELECT 1
          FROM Decks
          WHERE event_id = @EventId
        )
      ", new { EventId = eventId });
    }
  }

  /// <summary>
  /// Finds an existing League event by deck IDs when the source event ID has
  /// changed between publications. Deck IDs are globally unique, so this is
  /// a safer fallback than matching only on format and date (which can have
  /// multiple League publications).
  /// </summary>
  public static async Task<int?> FindLeagueEventByDeckIdsAsync(
    IEnumerable<int> deckIds,
    FormatType format,
    DateTime date)
  {
    int[] ids = deckIds.Distinct().ToArray();
    if (ids.Length == 0)
      return null;

    using (var connection = GetConnection())
    {
      return await connection.ExecuteScalarAsync<int?>(@"
        SELECT d.event_id
        FROM Decks d
        JOIN Events e ON e.id = d.event_id
        WHERE d.id = ANY(@DeckIds)
          AND e.kind = CAST(@Kind AS EventType)
          AND e.format = CAST(@Format AS FormatType)
          AND e.date = @Date
        GROUP BY d.event_id
        ORDER BY COUNT(*) DESC
        LIMIT 1
      ", new
      {
        DeckIds = ids,
        Kind = EventType.League.ToString(),
        Format = format.ToString(),
        Date = date.Date
      });
    }
  }

  public sealed class LeagueMergeResult
  {
    public int EventId { get; init; }
    public bool EventCreated { get; init; }
    public int DecksAdded { get; init; }
    public int DecksPresent { get; init; }

    public bool Changed => EventCreated || DecksAdded > 0;
  }

  /// <summary>
  /// Creates or completes a League event without duplicating payload rows.
  /// MTGO may publish a League page incrementally, so this operation is
  /// intentionally additive and can be called repeatedly for the same event.
  /// </summary>
  public static async Task<LeagueMergeResult> MergeLeagueEventPayload(
    EventEntry @event,
    IEnumerable<PlayerEntry> players,
    IEnumerable<StandingEntry> standings,
    IEnumerable<DeckEntry> decklists,
    IEnumerable<ArchetypeEntry> archetypes)
  {
    var playerEntries = players.ToArray();
    var standingEntries = standings.ToArray();
    var deckEntries = decklists.ToArray();
    var archetypeEntries = archetypes.ToArray();
    int decksAdded;
    int decksPresent;

    await using var connection = await dataSource.OpenConnectionAsync();
    await using var transaction = await connection.BeginTransactionAsync();
    bool eventExists = await EventExists(connection, transaction, @event.Id);
    try
    {
      if (eventExists)
        await UpdateLeagueEventEntry(connection, transaction, @event);
      else
        await AddEventEntry(connection, transaction, @event);

      await AddPlayerEntries(connection, transaction, playerEntries);
      await AddLeagueStandingEntries(connection, transaction, standingEntries);
      decksAdded = await AddLeagueDeckEntries(connection, transaction, deckEntries);

      var validDeckIds = await GetDeckIdsForEventAsync(
        connection,
        transaction,
        @event.Id,
        deckEntries.Select(deck => deck.Id));
      decksPresent = validDeckIds.Count;

      // If this was supposed to create a new event but every deck conflicted
      // with another event, roll back rather than leaving an empty event row.
      // The scraper normally resolves this case by deck ID before calling us.
      if (!eventExists && decksAdded == 0)
      {
        throw new InvalidOperationException(
          $"League event {@event.Id} had no new decklists to insert.");
      }

      await AddArchetypeEntries(
        connection,
        transaction,
        archetypeEntries.Where(arch => validDeckIds.Contains(arch.DeckId)));

      await transaction.CommitAsync();
    }
    catch
    {
      await transaction.RollbackAsync();
      throw;
    }

    return new LeagueMergeResult
    {
      EventId = @event.Id,
      EventCreated = !eventExists,
      DecksAdded = decksAdded,
      DecksPresent = decksPresent
    };
  }

  private static async Task UpdateLeagueEventEntry(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    EventEntry @event)
  {
    await connection.ExecuteAsync(@"
      UPDATE Events
        SET name = @Name,
            date = @Date,
            format = CAST(@Format AS FormatType),
            kind = CAST(@Kind AS EventType),
            rounds = GREATEST(rounds, @Rounds),
            players = GREATEST(players, @Players)
        WHERE id = @Id
    ", new
    {
      Name = @event.Name,
      Date = @event.Date,
      Format = @event.Format.ToString(),
      Kind = @event.Kind.ToString(),
      Rounds = @event.Rounds,
      Players = @event.Players,
      Id = @event.Id
    }, transaction);
  }

  private static async Task AddLeagueStandingEntries(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    IEnumerable<StandingEntry> standings)
  {
    foreach (var standing in standings)
    {
      await connection.ExecuteAsync($@"
          INSERT INTO Standings
          VALUES {standing}
          ON CONFLICT (event_id, player) DO UPDATE SET
            rank = EXCLUDED.rank,
            record = EXCLUDED.record,
            points = EXCLUDED.points,
            omwp = EXCLUDED.omwp,
            gwp = EXCLUDED.gwp,
            owp = EXCLUDED.owp
      ", transaction: transaction);
    }
  }

  private static async Task<int> AddLeagueDeckEntries(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    IEnumerable<DeckEntry> decks)
  {
    int added = 0;
    foreach (var deck in decks)
    {
      added += await connection.ExecuteAsync($@"
          INSERT INTO Decks
          VALUES {deck}
          ON CONFLICT (id) DO NOTHING
      ", transaction: transaction);
    }

    return added;
  }

  private static async Task<HashSet<int>> GetDeckIdsForEventAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    int eventId,
    IEnumerable<int> deckIds)
  {
    int[] ids = deckIds.Distinct().ToArray();
    if (ids.Length == 0)
      return [];

    var result = await connection.QueryAsync<int>(@"
        SELECT id
        FROM Decks
        WHERE event_id = @EventId
          AND id = ANY(@DeckIds)
    ", new { EventId = eventId, DeckIds = ids }, transaction);
    return result.ToHashSet();
  }

  /// <summary>
  /// Adds entries from an EventComposite view to the database.
  /// </summary>
  /// <param name="entry">The EventComposite instance to pull records from.</param>
  /// <remarks>
  /// This method uses one database connection and a local transaction to ensure
  /// that all records are added atomically. If any record fails, the entire
  /// transaction is rolled back.
  /// <para/>
  /// Usage of this method is preferred over usage of individual Add* methods in
  /// this class when adding a new event and its associated records to the
  /// database.
  /// </remarks>
  public static async Task AddEvent(EventComposite entry)
  {
    Log.Information("Adding event {DisplayName}:\n{Entry}", entry.DisplayName, entry);
    await AddEventPayload(
      entry.@event,
      entry.players,
      entry.standings,
      entry.matches,
      [],
      []
    );
  }

  public static async Task AddEventPayload(
    EventEntry @event,
    IEnumerable<PlayerEntry> players,
    IEnumerable<StandingEntry> standings,
    IEnumerable<MatchEntry> matches,
    IEnumerable<DeckEntry> decklists,
    IEnumerable<ArchetypeEntry> archetypes)
  {
    var playerEntries = players.ToArray();
    var standingEntries = standings.ToArray();
    var matchEntries = matches.ToArray();
    var deckEntries = decklists.ToArray();
    var archetypeEntries = archetypes.ToArray();

    Log.Information(
      "Adding event {Name} #{Id}: Players={Players}, Standings={Standings}, Matches={Matches}, Decklists={Decklists}, Archetypes={Archetypes}",
      @event.Name,
      @event.Id,
      playerEntries.Length,
      standingEntries.Length,
      matchEntries.Length,
      deckEntries.Length,
      archetypeEntries.Length
    );

    await using var connection = await dataSource.OpenConnectionAsync();
    await using var transaction = await connection.BeginTransactionAsync();
    try
    {
      await AddEventEntry(connection, transaction, @event);
      await AddPlayerEntries(connection, transaction, playerEntries);
      await AddStandingEntries(connection, transaction, standingEntries);
      await AddMatchEntries(connection, transaction, matchEntries);
      await AddDeckEntries(connection, transaction, deckEntries);
      await AddArchetypeEntries(connection, transaction, archetypeEntries);

      if (@event.Kind != EventType.Preliminary &&
          @event.Kind != EventType.League &&
          deckEntries.Length == 0)
      {
        await DatabaseNotifications.PublishAsync(
          connection,
          transaction,
          DatabaseNotifications.EventAddedChannel,
          @event.Id.ToString());
      }

      await transaction.CommitAsync();
    }
    catch
    {
      await transaction.RollbackAsync();
      throw;
    }
  }

  /// <summary>
  /// Atomically inserts a complete normal-event decklist payload. Keeping the
  /// operation all-or-nothing makes an event with zero deck rows a durable
  /// pending-work marker.
  /// </summary>
  public static async Task AddEventDecklistsAsync(
    int eventId,
    IEnumerable<DeckEntry> decklists)
  {
    var deckEntries = decklists.ToArray();
    if (deckEntries.Length == 0)
      throw new ArgumentException("A decklist import must contain at least one deck.");

    if (deckEntries.Any(deck => deck.EventId != eventId))
      throw new ArgumentException("Every deck must belong to the requested event.");

    await using var connection = await dataSource.OpenConnectionAsync();
    await using var transaction = await connection.BeginTransactionAsync();
    try
    {
      await AddDeckEntries(connection, transaction, deckEntries);
      await DatabaseNotifications.PublishAsync(
        connection,
        transaction,
        DatabaseNotifications.DecklistsAddedChannel,
        eventId.ToString());
      await transaction.CommitAsync();
    }
    catch
    {
      await transaction.RollbackAsync();
      throw;
    }
  }

  /// <summary>
  /// Adds an EventEntry instance to the database.
  /// </summary>
  public static async Task AddEventEntry(EventEntry @event)
  {
    using (var connection = GetConnection())
    {
      await AddEventEntry(connection, transaction: null, @event);
    }
  }

  private static Task AddEventEntry(
    NpgsqlConnection connection,
    NpgsqlTransaction? transaction,
    EventEntry @event) =>
    connection.ExecuteAsync($@"
        INSERT INTO Events
        VALUES {@event}
      ", transaction: transaction);

  /// <summary>
  /// Adds a collection of PlayerEntry instances to the database.
  /// </summary>
  public static async Task AddPlayerEntries(IEnumerable<PlayerEntry> players)
  {
    using (var connection = GetConnection())
    {
      await AddPlayerEntries(connection, transaction: null, players);
    }
  }

  private static async Task AddPlayerEntries(
    NpgsqlConnection connection,
    NpgsqlTransaction? transaction,
    IEnumerable<PlayerEntry> players)
  {
    foreach(var player in players)
    {
        // Try to insert with the official ID first. Either unique key can
        // already be present: id can be reused after a rename, while name can
        // appear with a different scraped id. The name is the FK target used by
        // event payload tables, so an existing name already satisfies the import
        // without adding a duplicate player row.
        int rows = await connection.ExecuteAsync($@"
          INSERT INTO Players (id, name)
          VALUES (@Id, @Name)
          ON CONFLICT DO NOTHING
        ", player, transaction);

        // If no rows were affected, the ID is already in the database.
        // We check if the name is also present; if not, we have a name change
        // conflict and must use a synthetic ID to record the new name.
        if (rows == 0)
        {
          bool nameExists = await connection.ExecuteScalarAsync<bool>($@"
            SELECT EXISTS(SELECT 1 FROM Players WHERE name = @Name)
          ", player, transaction);

          if (!nameExists)
          {
            await connection.ExecuteAsync($@"
              INSERT INTO Players (id, name)
              VALUES (@Id, @Name)
              ON CONFLICT DO NOTHING
            ", new { Id = PlayerEntry.GenerateStableId(player.Name), Name = player.Name },
            transaction);
          }
        }

        bool playerNameExists = await connection.ExecuteScalarAsync<bool>($@"
          SELECT EXISTS(SELECT 1 FROM Players WHERE name = @Name)
        ", player, transaction);

        if (!playerNameExists)
        {
          throw new Exception($"Failed to insert or find player name '{player.Name}'.");
        }
    }
  }

  /// <summary>
  /// Adds a collection of StandingEntry instances to the database.
  /// </summary>
  public static async Task AddStandingEntries(IEnumerable<StandingEntry> standings)
  {
    using (var connection = GetConnection())
    {
      await AddStandingEntries(connection, transaction: null, standings);
    }
  }

  private static async Task AddStandingEntries(
    NpgsqlConnection connection,
    NpgsqlTransaction? transaction,
    IEnumerable<StandingEntry> standings)
  {
    foreach(var standing in standings)
    {
      await connection.ExecuteAsync($@"
          INSERT INTO Standings
          VALUES {standing}
        ", transaction: transaction);
    }
  }

  /// <summary>
  /// Adds a collection of MatchEntry instances to the database.
  /// </summary>
  public static async Task AddMatchEntries(IEnumerable<MatchEntry> matches)
  {
    using (var connection = GetConnection())
    {
      await AddMatchEntries(connection, transaction: null, matches);
    }
  }

  private static async Task AddMatchEntries(
    NpgsqlConnection connection,
    NpgsqlTransaction? transaction,
    IEnumerable<MatchEntry> matches)
  {
    foreach(var match in matches)
    {
      await connection.ExecuteAsync($@"
          INSERT INTO Matches
          VALUES {match}
        ", transaction: transaction);
    }
  }

  /// <summary>
  /// Adds a collection of DeckEntry instances to the database.
  /// </summary>
  public static async Task AddDeckEntries(IEnumerable<DeckEntry> decks)
  {
    using (var connection = GetConnection())
    {
      await AddDeckEntries(connection, transaction: null, decks);
    }
  }

  private static async Task AddDeckEntries(
    NpgsqlConnection connection,
    NpgsqlTransaction? transaction,
    IEnumerable<DeckEntry> decks)
  {
    foreach(var deck in decks)
    {
      await connection.ExecuteAsync($@"
          INSERT INTO Decks
          VALUES {deck}
        ", transaction: transaction);
    }
  }

  /// <summary>
  /// Adds a collection of ArchetypeEntry instances to the database.
  /// </summary>
  public static async Task AddArchetypeEntries(IEnumerable<ArchetypeEntry> archetypes)
  {
    using (var connection = GetConnection())
    {
      await AddArchetypeEntries(connection, transaction: null, archetypes);
    }
  }

  private static async Task AddArchetypeEntries(
    NpgsqlConnection connection,
    NpgsqlTransaction? transaction,
    IEnumerable<ArchetypeEntry> archetypes)
  {
    foreach(var arch in archetypes)
    {
        int updatedRows = await connection.ExecuteAsync(@"
          UPDATE Archetypes
          SET
            name = @Name,
            archetype = @Archetype,
            archetype_id = @ArchetypeId,
            provider = @Provider
          WHERE deck_id = @DeckId
        ", arch, transaction);

        if (updatedRows > 0)
          continue;

        int insertId = await GetArchetypeInsertId(connection, transaction, arch);

        await connection.ExecuteAsync(@"
          INSERT INTO Archetypes (id, deck_id, name, archetype, archetype_id, provider)
          VALUES (@Id, @DeckId, @Name, @Archetype, @ArchetypeId, @Provider)
          ON CONFLICT (deck_id) DO UPDATE SET
            name = EXCLUDED.name,
            archetype = EXCLUDED.archetype,
            archetype_id = EXCLUDED.archetype_id,
            provider = EXCLUDED.provider
        ", new
        {
          Id = insertId,
          arch.DeckId,
          arch.Name,
          arch.Archetype,
          arch.ArchetypeId,
          arch.Provider
        }, transaction);
    }
  }

  private static async Task<int> GetArchetypeInsertId(
    NpgsqlConnection connection,
    NpgsqlTransaction? transaction,
    ArchetypeEntry arch)
  {
    bool idTakenByOtherDeck = await connection.ExecuteScalarAsync<bool>(@"
      SELECT EXISTS (
        SELECT 1
        FROM Archetypes
        WHERE id = @Id
          AND deck_id <> @DeckId
      )
    ", arch, transaction);

    if (!idTakenByOtherDeck)
      return arch.Id;

    for (int attempt = 0; attempt < 100; attempt++)
    {
      int candidate = StableNegativeId($"archetype:{arch.DeckId}:{attempt}");
      bool candidateTaken = await connection.ExecuteScalarAsync<bool>(@"
        SELECT EXISTS (
          SELECT 1
          FROM Archetypes
          WHERE id = @Id
        )
      ", new { Id = candidate }, transaction);

      if (!candidateTaken)
        return candidate;
    }

    throw new Exception($"Could not allocate archetype ID for deck {arch.DeckId}.");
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

  /// <summary>
  /// Retrieves a list of current-month events that still need archetype
  /// backfill. The rolling window can narrow that range, but never extends
  /// recovery into a previous month.
  /// </summary>
  /// <param name="days">The number of days to look back for unresolved events.</param>
  public static async Task<IEnumerable<EventEntry>> GetUnlabeledEventsAsync(int days = 7)
  {
    using (var connection = GetConnection())
    {
      return await connection.QueryAsync<EventEntry>(@"
        SELECT e.*
        FROM Events e
        JOIN Decks d ON e.id = d.event_id
        LEFT JOIN Archetypes a ON d.id = a.deck_id
        WHERE e.date >= GREATEST(
            date_trunc('month', CURRENT_DATE),
            CURRENT_DATE - (@days * INTERVAL '1 day')
          )
          AND e.kind <> 'League'::EventType
        GROUP BY e.id, e.name, e.date, e.format, e.kind, e.rounds, e.players
        HAVING
          BOOL_OR(a.deck_id IS NULL)
          OR BOOL_AND(a.archetype_id IS NULL)
      ", new { days });
    }
  }

  /// <summary>
  /// Retrieves the deck entries associated with the given event ID.
  /// </summary>
  public static async Task<IEnumerable<DeckEntry>> GetDecksByEventAsync(int eventId)
  {
    using (var connection = GetConnection())
    {
      return await connection.QueryAsync<DeckEntry>(@"
        SELECT * FROM Decks
        WHERE event_id = @eventId
      ", new { eventId });
    }
  }

  /// <summary>
  /// Retrieves the unique MTGO standing rank for each player in an event.
  /// This is source metadata used to match anonymized Goldfish rows; it does
  /// not alter the database schema or persisted player names.
  /// </summary>
  public static async Task<IReadOnlyDictionary<string, int>> GetStandingRanksByEventAsync(int eventId)
  {
    using (var connection = GetConnection())
    {
      var rows = await connection.QueryAsync<StandingRankRow>(@"
        SELECT player, rank
        FROM Standings
        WHERE event_id = @eventId
          AND rank IS NOT NULL
      ", new { eventId });

      return rows
        .GroupBy(row => row.Player, StringComparer.OrdinalIgnoreCase)
        .Where(group => group.Count() == 1)
        .ToDictionary(
          group => group.Key,
          group => group.Single().Rank!.Value,
          StringComparer.OrdinalIgnoreCase);
    }
  }

  private sealed class StandingRankRow
  {
    public string Player { get; set; } = "";
    public int? Rank { get; set; }
  }
}
