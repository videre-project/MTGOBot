/** @file
  Copyright (c) 2026, Cory Bennett. All rights reserved.
  SPDX-License-Identifier: Apache-2.0
**/

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using MTGOSDK.Core.Logging;

using Database;
using Database.Schemas;
using Scraper;


namespace Bot;

public sealed class DecklistWorker
{
  private static readonly TimeSpan[] RetryDelays =
  [
    TimeSpan.FromMinutes(5),
    TimeSpan.FromMinutes(10),
    TimeSpan.FromMinutes(20),
    TimeSpan.FromMinutes(40),
    TimeSpan.FromHours(1)
  ];

  private readonly Channel<int> _events = Channel.CreateUnbounded<int>(
    new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
  private readonly ConcurrentDictionary<int, byte> _queued = new();
  private readonly ConcurrentDictionary<int, byte> _retryScheduled = new();
  private readonly ConcurrentDictionary<int, int> _attempts = new();

  private readonly Channel<LeagueScraper.LeagueCandidate> _leagues =
    Channel.CreateUnbounded<LeagueScraper.LeagueCandidate>(
      new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
  private readonly ConcurrentDictionary<int, byte> _leagueQueued = new();
  private readonly ConcurrentDictionary<int, byte> _leagueRetryScheduled = new();
  private readonly ConcurrentDictionary<int, byte> _leagueRetryExhausted = new();
  private readonly ConcurrentDictionary<int, int> _leagueAttempts = new();

  public async Task RunAsync(CancellationToken cancellationToken = default)
  {
    await EventRepository.WaitForConnectionAsync();
    Log.Information("Starting decklist worker.");

    var listener = DatabaseNotifications.ListenAsync(
      DatabaseNotifications.EventAddedChannel,
      HandleEventNotification,
      ReconcileMissingEvents,
      cancellationToken);
    var normalEvents = ProcessNormalEvents(cancellationToken);
    var leagueDiscovery = RunLeagueDiscovery(cancellationToken);
    var leagueImports = ProcessLeagues(cancellationToken);

    await Task.WhenAll(listener, normalEvents, leagueDiscovery, leagueImports);
  }

  private Task HandleEventNotification(string payload)
  {
    if (int.TryParse(payload, out int eventId))
      Enqueue(eventId);
    else
      Log.Warning("Ignoring invalid event notification payload {Payload}.", payload);

    return Task.CompletedTask;
  }

  private async Task ReconcileMissingEvents()
  {
    var missingEvents = await EventRepository.GetEventsMissingDecklistsAsync();
    int count = 0;
    foreach (var @event in missingEvents)
    {
      if (Enqueue(@event.Id)) count++;
    }

    if (count > 0)
      Log.Information("Queued {Count} event(s) missing decklists.", count);
  }

  private bool Enqueue(int eventId)
  {
    if (!_queued.TryAdd(eventId, 0)) return false;
    if (_events.Writer.TryWrite(eventId)) return true;

    _queued.TryRemove(eventId, out _);
    return false;
  }

  private async Task ProcessNormalEvents(CancellationToken cancellationToken)
  {
    await foreach (int eventId in _events.Reader.ReadAllAsync(cancellationToken))
    {
      _queued.TryRemove(eventId, out _);

      try
      {
        if (await EventRepository.EventHasDecklistsAsync(eventId))
        {
          Complete(eventId);
          continue;
        }

        EventEntry? @event = await EventRepository.GetEventAsync(eventId);
        if (!@event.HasValue)
        {
          Log.Warning("Decklist event {EventId} no longer exists; dropping it.", eventId);
          Complete(eventId);
          continue;
        }

        var participants = (await EventRepository.GetEventPlayersAsync(eventId)).ToArray();
        if (participants.Length == 0)
          throw new InvalidOperationException($"Event {eventId} has no persisted participants.");

        Log.Information(
          "Fetching decklists for {Name} #{EventId} from MTGO.com.",
          @event.Value.Name,
          eventId);
        var decks = await DeckEntry.FromEvent(@event.Value, participants);
        if (decks.Count == 0)
          throw new InvalidOperationException($"MTGO.com returned no importable decklists for event {eventId}.");

        await EventRepository.AddEventDecklistsAsync(eventId, decks);
        Complete(eventId);
        Log.Information(
          "Imported {Count} decklist(s) for {Name} #{EventId}.",
          decks.Count,
          @event.Value.Name,
          eventId);
      }
      catch (Exception ex)
      {
        int attempt = _attempts.AddOrUpdate(eventId, 1, (_, current) => current + 1);
        TimeSpan delay = GetRetryDelay(attempt);
        Log.Warning(
          "Decklist import for event {EventId} failed: {Message}. Retrying in {DelayMinutes:F0} minutes.",
          eventId,
          ex.Message,
          delay.TotalMinutes);
        ScheduleRetry(eventId, delay, cancellationToken);
      }
    }
  }

  private static TimeSpan GetRetryDelay(int attempt) =>
    RetryDelays[Math.Min(Math.Max(0, attempt - 1), RetryDelays.Length - 1)];

  private void Complete(int eventId)
  {
    _attempts.TryRemove(eventId, out _);
    _retryScheduled.TryRemove(eventId, out _);
  }

  private void ScheduleRetry(
    int eventId,
    TimeSpan delay,
    CancellationToken cancellationToken)
  {
    if (!_retryScheduled.TryAdd(eventId, 0)) return;

    _ = Task.Run(async () =>
    {
      try
      {
        await Task.Delay(delay, cancellationToken);
        _retryScheduled.TryRemove(eventId, out _);
        Enqueue(eventId);
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        _retryScheduled.TryRemove(eventId, out _);
      }
    }, cancellationToken);
  }

  private async Task RunLeagueDiscovery(CancellationToken cancellationToken)
  {
    int failures = 0;
    while (!cancellationToken.IsCancellationRequested)
    {
      try
      {
        var result = await LeagueScraper.DiscoverAsync(14);
        foreach (var candidate in result.Candidates)
        {
          // A fresh discovery pass is the durable retry boundary for a League
          // candidate. Candidates with an active timer remain queued there;
          // exhausted candidates are allowed one new retry window.
          if (_leagueRetryExhausted.TryRemove(candidate.GoldfishTournamentId, out _))
            _leagueAttempts.TryRemove(candidate.GoldfishTournamentId, out _);
          EnqueueLeague(candidate);
        }

        TimeSpan delay;
        if (result.HadFailures)
        {
          delay = GetRetryDelay(++failures);
          Log.Warning(
            "League discovery was incomplete. Retrying in {DelayMinutes:F0} minutes.",
            delay.TotalMinutes);
        }
        else
        {
          failures = 0;
          delay = TimeSpan.FromHours(6);
        }

        await Task.Delay(delay, cancellationToken);
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        break;
      }
      catch (Exception ex)
      {
        TimeSpan delay = GetRetryDelay(++failures);
        Log.Warning(
          "League discovery failed: {Message}. Retrying in {DelayMinutes:F0} minutes.",
          ex.Message,
          delay.TotalMinutes);
        await Task.Delay(delay, cancellationToken);
      }
    }
  }

  private bool EnqueueLeague(LeagueScraper.LeagueCandidate candidate)
  {
    int candidateId = candidate.GoldfishTournamentId;
    if (_leagueRetryScheduled.ContainsKey(candidateId) ||
        _leagueRetryExhausted.ContainsKey(candidateId))
      return false;

    if (!_leagueQueued.TryAdd(candidateId, 0)) return false;
    if (_leagues.Writer.TryWrite(candidate)) return true;

    _leagueQueued.TryRemove(candidateId, out _);
    return false;
  }

  private async Task ProcessLeagues(CancellationToken cancellationToken)
  {
    // League imports are isolated from the normal-event channel. Goldfish can
    // time out or throttle this consumer without delaying normal MTGO decks.
    await foreach (var candidate in _leagues.Reader.ReadAllAsync(cancellationToken))
    {
      int candidateId = candidate.GoldfishTournamentId;
      _leagueQueued.TryRemove(candidateId, out _);

      try
      {
        var result = await LeagueScraper.ImportAsync(candidate);
        if (result.State == LeagueScraper.LeagueImportState.Complete)
        {
          CompleteLeague(candidateId);
          continue;
        }

        HandleIncompleteLeague(candidate, cancellationToken);
      }
      catch (Exception ex)
      {
        HandleLeagueFailure(candidate, ex, cancellationToken);
      }
    }
  }

  private void CompleteLeague(int candidateId)
  {
    _leagueAttempts.TryRemove(candidateId, out _);
    _leagueRetryScheduled.TryRemove(candidateId, out _);
    _leagueRetryExhausted.TryRemove(candidateId, out _);
  }

  private void HandleIncompleteLeague(
    LeagueScraper.LeagueCandidate candidate,
    CancellationToken cancellationToken)
  {
    int attempt = RecordLeagueAttempt(candidate.GoldfishTournamentId);
    if (TryScheduleLeagueRetry(candidate, attempt, cancellationToken)) return;

    if (_leagueRetryExhausted.TryAdd(candidate.GoldfishTournamentId, 0))
    {
      Log.Warning(
        "League import {Name} exhausted its retry window; pausing until the next discovery pass.",
        candidate.Name);
    }
  }

  private void HandleLeagueFailure(
    LeagueScraper.LeagueCandidate candidate,
    Exception exception,
    CancellationToken cancellationToken)
  {
    int attempt = RecordLeagueAttempt(candidate.GoldfishTournamentId);
    if (TryScheduleLeagueRetry(candidate, attempt, cancellationToken))
    {
      Log.Trace(
        "League import {Name} failed on attempt {Attempt}: {Message}",
        candidate.Name,
        attempt,
        exception.Message);
      return;
    }

    if (_leagueRetryExhausted.TryAdd(candidate.GoldfishTournamentId, 0))
    {
      Log.Warning(
        "League import {Name} exhausted its retry window after {Attempt} attempts: {Message}",
        candidate.Name,
        attempt,
        exception.Message);
    }
  }

  private int RecordLeagueAttempt(int candidateId) =>
    _leagueAttempts.AddOrUpdate(candidateId, 1, (_, current) => current + 1);

  private bool TryScheduleLeagueRetry(
    LeagueScraper.LeagueCandidate candidate,
    int attempt,
    CancellationToken cancellationToken)
  {
    if (attempt > RetryDelays.Length) return false;

    ScheduleLeagueRetry(
      candidate,
      GetRetryDelay(attempt),
      cancellationToken);
    return true;
  }

  private void ScheduleLeagueRetry(
    LeagueScraper.LeagueCandidate candidate,
    TimeSpan delay,
    CancellationToken cancellationToken)
  {
    int candidateId = candidate.GoldfishTournamentId;
    if (!_leagueRetryScheduled.TryAdd(candidateId, 0)) return;

    _ = Task.Run(async () =>
    {
      try
      {
        await Task.Delay(delay, cancellationToken);
        _leagueRetryScheduled.TryRemove(candidateId, out _);
        EnqueueLeague(candidate);
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        _leagueRetryScheduled.TryRemove(candidateId, out _);
      }
    }, cancellationToken);
  }
}
