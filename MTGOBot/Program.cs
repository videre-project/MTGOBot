/** @file
  Copyright (c) 2025, Cory Bennett. All rights reserved.
  SPDX-License-Identifier: Apache-2.0
**/

using System;

using Microsoft.Extensions.Logging;
using MTGOSDK.Core.Logging;
using MTGOSDK.Core.Security;

using Bot;


// Every runner uses the same database configuration, including workers that
// never construct a BotClient.
DotEnv.LoadFile();


//
// Parse CLI arguments to control the bot's startup behavior.
// --norestart: Prevents the bot from restarting automatically.
// --pollidle: Enables polling for idle status instead of using event-driven updates.
// --ignore-status-check: Ignores the status check when starting the bot, useful for
//
bool norestart = false;
bool pollIdle = true;
foreach (var arg in Environment.GetCommandLineArgs())
{
  if (arg.Equals("--norestart", StringComparison.OrdinalIgnoreCase))
  {
    norestart = true;
  }
  if (arg.Equals("--pollidle", StringComparison.OrdinalIgnoreCase))
  {
    pollIdle = true;
  }
}

// Initialize the logging system.
ILoggerFactory factory = LoggerFactory.Create(builder =>
{
  builder.AddSimpleConsole(options =>
  {
    options.IncludeScopes = false;
    options.SingleLine = true;
    options.TimestampFormat = "[HH:mm:ss] ";
  });
  builder.SetMinimumLevel(LogLevel.Debug);
});
LoggerBase.SetFactoryInstance(factory);

// Define each independently supervised workload. Only the factory selected by
// '--runner <name>' executes in a child process.
var botRunner = new Runner("BotClient", async () =>
{
  // Main entry point for the MTGO Bot.
  using (var client = new BotClient(!norestart, pollIdle, loggerFactory: factory))
  {
    Log.Information("Finished loading.");
    await client.StartEventQueue();
  }
  
  // If norestart is set, exit with code 99 to signal clean shutdown
  if (norestart)
  {
    Environment.Exit(99);
  }
});

var decklistRunner = new Runner("DecklistWorker", async () =>
{
  await new DecklistWorker().RunAsync();
});

var goldfishRunner = new Runner("GoldfishWorker", async () =>
{
  await new GoldfishWorker().RunAsync();
});

// Subscribe to the runner exit event to exit the program cleanly.
botRunner.OnExitRequested += () => Environment.Exit(0);
decklistRunner.OnExitRequested += () => Environment.Exit(0);
goldfishRunner.OnExitRequested += () => Environment.Exit(0);

botRunner.Start();
decklistRunner.Start();
goldfishRunner.Start();

// If provided a console, block the main thread until a key is pressed.
if (!Console.IsInputRedirected && Console.KeyAvailable)
{
  Log.Information("Press any key to exit.");
  Console.ReadKey();
}

return 0;
