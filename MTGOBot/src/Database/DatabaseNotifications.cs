/** @file
  Copyright (c) 2026, Cory Bennett. All rights reserved.
  SPDX-License-Identifier: Apache-2.0
**/

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

using Dapper;
using Npgsql;

using MTGOSDK.Core.Logging;


namespace Database;

public static class DatabaseNotifications
{
  public const string EventAddedChannel = "mtgobot_event_added";
  public const string DecklistsAddedChannel = "mtgobot_decklists_added";

  /// <summary>
  /// Publishes a PostgreSQL notification. When called inside an ambient
  /// transaction, PostgreSQL delivers the notification only after commit.
  /// </summary>
  public static async Task PublishAsync(string channel, string payload)
  {
    using var connection = await EventRepository.GetConnectionAsync();
    await PublishAsync(connection, transaction: null, channel, payload);
  }

  /// <summary>
  /// Publishes on an existing connection so the notification participates in
  /// the caller's transaction and is delivered only after that transaction
  /// commits.
  /// </summary>
  internal static Task PublishAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction? transaction,
    string channel,
    string payload) =>
    connection.ExecuteAsync(
      "SELECT pg_notify(@Channel, @Payload)",
      new { Channel = channel, Payload = payload },
      transaction);

  /// <summary>
  /// Maintains a LISTEN connection and invokes a fast callback for each payload.
  /// The listener reconnects after transient failures and lets callers reconcile
  /// durable database state after LISTEN is established.
  /// </summary>
  public static async Task ListenAsync(
    string channel,
    Func<string, Task> onNotification,
    Func<Task> onConnected,
    CancellationToken cancellationToken = default)
  {
    if (channel != EventAddedChannel && channel != DecklistsAddedChannel)
      throw new ArgumentException($"Unknown notification channel '{channel}'.");

    while (!cancellationToken.IsCancellationRequested)
    {
      try
      {
        using var connection = await EventRepository.GetConnectionAsync(cancellationToken);
        var payloads = new ConcurrentQueue<string>();
        connection.Notification += (_, args) => payloads.Enqueue(args.Payload);

        await connection.ExecuteAsync($"LISTEN {channel}");
        await onConnected();
        Log.Information("Listening for PostgreSQL notifications on {Channel}.", channel);

        while (!cancellationToken.IsCancellationRequested)
        {
          await connection.WaitAsync(cancellationToken);
          while (payloads.TryDequeue(out string? payload))
            await onNotification(payload);
        }
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        break;
      }
      catch (Exception ex)
      {
        Log.Warning(
          "PostgreSQL notification listener {Channel} failed: {Message}. Reconnecting in 5 seconds...",
          channel,
          ex.Message);
        await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
      }
    }
  }
}
