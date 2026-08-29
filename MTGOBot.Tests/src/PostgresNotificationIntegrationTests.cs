using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Npgsql;

using Xunit;


namespace MTGOBot.Tests;

/// <summary>
/// Opt-in PostgreSQL integration tests.
/// Run with MTGOBOT_INTEGRATION=1 in an environment containing PG* settings.
/// </summary>
[Trait("Category", "Integration")]
public class PostgresNotificationIntegrationTests
{
  [IntegrationFact]
  public async Task NotificationIsDeliveredOnlyAfterCommit()
  {
    string host = GetSetting("PGHOST")!;
    string database = GetSetting("PGDATABASE")!;
    string username = GetSetting("PGUSER")!;
    string password = GetSetting("PGPASSWORD")!;

    var connectionString = new NpgsqlConnectionStringBuilder
    {
      Host = host,
      Port = int.TryParse(GetSetting("PGPORT"), out int port)
        ? port
        : 5432,
      Database = database,
      Username = username,
      Password = password
    }.ConnectionString;
    string channel = $"mtgobot_test_{Guid.NewGuid():N}";
    var received = new TaskCompletionSource<string>(
      TaskCreationOptions.RunContinuationsAsynchronously);

    await using var listener = new NpgsqlConnection(connectionString);
    await listener.OpenAsync();
    listener.Notification += (_, args) => received.TrySetResult(args.Payload);
    await using (var listenCommand = new NpgsqlCommand($"LISTEN {channel}", listener))
      await listenCommand.ExecuteNonQueryAsync();

    await using var publisher = new NpgsqlConnection(connectionString);
    await publisher.OpenAsync();
    await using var transaction = await publisher.BeginTransactionAsync();
    await using (var notifyCommand = new NpgsqlCommand(
      $"SELECT pg_notify('{channel}', 'committed-payload')",
      publisher,
      transaction))
    {
      await notifyCommand.ExecuteNonQueryAsync();
    }

    using (var beforeCommit = new CancellationTokenSource(
      TimeSpan.FromMilliseconds(250)))
    {
      await Assert.ThrowsAnyAsync<OperationCanceledException>(
        () => listener.WaitAsync(beforeCommit.Token));
    }

    await transaction.CommitAsync();
    await listener.WaitAsync(
      new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
    Assert.Equal("committed-payload", await received.Task);
  }

  internal static string? GetSetting(string name)
  {
    string? value = Environment.GetEnvironmentVariable(name);
    if (!string.IsNullOrWhiteSpace(value))
      return value;

    string prefix = name + "=";
    for (var directory = new DirectoryInfo(Directory.GetCurrentDirectory());
         directory != null;
         directory = directory.Parent)
    {
      string path = Path.Combine(directory.FullName, ".env");
      if (!File.Exists(path))
        continue;

      return File.ReadLines(path)
        .Select(line => line.Trim())
        .Where(line => line.StartsWith(prefix, StringComparison.Ordinal))
        .Select(line => line[prefix.Length..].Trim().Trim('"'))
        .FirstOrDefault();
    }

    return null;
  }
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class IntegrationFactAttribute : FactAttribute
{
  public IntegrationFactAttribute()
  {
    if (Environment.GetEnvironmentVariable("MTGOBOT_INTEGRATION") != "1")
    {
      Skip = "Set MTGOBOT_INTEGRATION=1 to run PostgreSQL integration tests.";
      return;
    }

    string[] requiredSettings = ["PGHOST", "PGDATABASE", "PGUSER", "PGPASSWORD"];
    if (requiredSettings.Any(setting =>
      PostgresNotificationIntegrationTests.GetSetting(setting) == null))
    {
      Skip = "PGHOST, PGDATABASE, PGUSER, and PGPASSWORD are required.";
    }
  }
}
