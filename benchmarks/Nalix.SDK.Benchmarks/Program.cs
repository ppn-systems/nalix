// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Codec.DataFrames;
using Nalix.SDK.Benchmarks;

// A stopwatch harness rather than BenchmarkDotNet: the loopback rows need the server in another process (so the
// allocations counted are the client's alone), and two builds have to be run alternately, row by row.
//   dotnet Nalix.SDK.Benchmarks.dll [dispatch|predicate|cycle|events|loopback|send|receive]...
if (args is ["server", ..])
{
    LoopbackServer.Run();
    return;
}

PacketRegistry.Build();
string[] suites = args.Length > 0 ? args : ["dispatch", "predicate", "cycle", "events", "loopback", "send", "receive"];

foreach (string suite in suites)
{
    switch (suite)
    {
        case "dispatch":
            TableBenchmarks.Dispatch();
            break;
        case "predicate":
            TableBenchmarks.Predicate();
            break;
        case "stream":
            StreamBenchmarks.Run();
            break;
        case "cycle":
            TableBenchmarks.Cycle();
            break;
        case "events":
            TableBenchmarks.Events();
            break;
        case "loopback":
            await LoopbackBenchmarks.RequestsAsync().ConfigureAwait(false);
            break;
        case "send":
            await LoopbackBenchmarks.SendsAsync().ConfigureAwait(false);
            break;
        case "receive":
            await LoopbackBenchmarks.ReceiveAsync().ConfigureAwait(false);
            break;
        default:
            throw new ArgumentException($"Unknown suite '{suite}'.", nameof(args));
    }
}
