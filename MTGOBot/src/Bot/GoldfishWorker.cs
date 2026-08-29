/** @file
  Copyright (c) 2026, Cory Bennett. All rights reserved.
  SPDX-License-Identifier: Apache-2.0
**/

using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using MTGOSDK.Core.Logging;

using Database;
using Scraper;


namespace Bot;

public sealed class GoldfishWorker
{
  private readonly Channel<bool> _updates = Channel.CreateBounded<bool>(
    new BoundedChannelOptions(1)
    {
      SingleReader = true,
      SingleWriter = false,
      FullMode = BoundedChannelFullMode.DropWrite
    });
  private int _retryScheduled;
  private int _retryCount;
  private int _retryExhausted;

  public async Task RunAsync(CancellationToken cancellationToken = default)
  {
    await EventRepository.WaitForConnectionAsync();
    Log.Information("Starting MTGGoldfish worker.");

    var listener = DatabaseNotifications.ListenAsync(
      DatabaseNotifications.DecklistsAddedChannel,
      _ => TriggerUpdate(resetRetries: true),
      () => TriggerUpdate(resetRetries: true),
      cancellationToken);
    var processor = ProcessUpdates(cancellationToken);

    await Task.WhenAll(listener, processor);
  }

  private Task TriggerUpdate(bool resetRetries)
  {
    if (resetRetries)
    {
      Interlocked.Exchange(ref _retryCount, 0);
      Interlocked.Exchange(ref _retryExhausted, 0);
    }

    _updates.Writer.TryWrite(true);
    return Task.CompletedTask;
  }

  private Task TriggerRetryUpdate() => TriggerUpdate(resetRetries: false);

  private async Task ProcessUpdates(CancellationToken cancellationToken)
  {
    await foreach (bool _ in _updates.Reader.ReadAllAsync(cancellationToken))
    {
      try
      {
        var result = await GoldfishScraper.UpdateArchetypesAsync();
        if (result.UnresolvedEvents > 0 || result.Failures > 0)
          ScheduleRetry(cancellationToken);
        else
        {
          Interlocked.Exchange(ref _retryScheduled, 0);
          Interlocked.Exchange(ref _retryCount, 0);
          Interlocked.Exchange(ref _retryExhausted, 0);
        }
      }
      catch (Exception ex)
      {
        Log.Warning(
          "MTGGoldfish archetype update failed: {Message}.",
          ex.Message);
        ScheduleRetry(cancellationToken);
      }
    }
  }

  private void ScheduleRetry(CancellationToken cancellationToken)
  {
    if (Volatile.Read(ref _retryExhausted) == 1) return;
    if (Interlocked.Exchange(ref _retryScheduled, 1) == 1) return;

    int retry = Interlocked.Increment(ref _retryCount);
    if (!GoldfishRetryPolicy.TryGetDelay(retry, out TimeSpan delay))
    {
      Interlocked.Exchange(ref _retryScheduled, 0);
      Interlocked.Exchange(ref _retryExhausted, 1);
      Log.Warning(
        "MTGGoldfish retries exhausted after {Attempts} attempts. " +
        "Waiting for the next decklist notification or service restart.",
        GoldfishRetryPolicy.Delays.Length + 1);
      return;
    }

    _ = Task.Run(async () =>
    {
      try
      {
        Log.Information(
          "Scheduling MTGGoldfish retry {Retry}/{MaxRetries} in {Delay}.",
          retry,
          GoldfishRetryPolicy.Delays.Length,
          delay);
        await Task.Delay(delay, cancellationToken);
        Interlocked.Exchange(ref _retryScheduled, 0);
        if (Volatile.Read(ref _retryExhausted) == 0)
          await TriggerRetryUpdate();
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        Interlocked.Exchange(ref _retryScheduled, 0);
      }
    }, cancellationToken);
  }
}
