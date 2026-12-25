# Nalix.Observability

Server-side observability for Nalix applications. Pairs with the [n12d dashboard](https://github.com/ppn-systems/n12d).

## Protocol

| Opcode | Packet | Permission | Purpose |
| :--- | :--- | :--- | :--- |
| `0x00FF` | `ObservabilityAccess` | `NONE` | Presents the 32-byte admin key; grants `OBSERVER` on match. `OBSERVER` grants nothing else. |
| `0x00FE` | `RuntimeObservation` | `OBSERVER` (exact match) | Samples every subsystem selected by the `RuntimeObservationTargets` mask in one round-trip, or queries recorded history. |

Each `RuntimeObservation` response chunk carries one UTF-8 JSON object whose top-level keys are the
`RuntimeObservationSections` names (`Process`, `Dispatch`, `Tasks`, …). Subsystems not registered on the
server are omitted, and each chunk's `Targets` lists only the sections it actually contains. `SampledAt` is the
server time in Unix milliseconds; the `Process` section reports cumulative counters (CPU time, allocations,
GC counts) so clients compute rates from consecutive samples.

`RuntimeObservation` requires exactly `OBSERVER` (`StrictMatch`), so a `USER`, `SUPERVISOR` or `OWNER` connection
must present the key to read observations; the key itself does not raise the connection above `OBSERVER`.

Both packets are encrypted; payloads above the compression threshold (`CompressionOptions.MinSizeToCompress`, 512 B by default) are compressed automatically.

### Payload budget

Every chunk stays under `ObservabilityOptions.MaxPayloadBytes` (96 KiB by default), below the 128 KiB transport
frame limit (`VarIntFramingOptions.MaxPayloadSize`). Sections are packed into as many chunks as needed, streamed
back in order, each listing its sections in `Targets`; no follow-up request is required. A single section larger
than the budget (long worker or instance lists) has its arrays capped and is marked `"_truncated": true`. History series lower their bucket count to fit, and a catalog cuts
its oldest days and its metric list (`"truncated": true`).

## The `Process` section

"Cumulative" figures only grow while the process runs: compare two samples to get a rate. A figure marked
"last GC" describes the most recent garbage collection and is `null` (text report: `-`) until there has been one.

| Field | Unit / type | Meaning |
| :--- | :--- | :--- |
| `Runtime` | string | .NET runtime description. |
| `Os` | string | Operating system description. |
| `AppName` | string or `null` | Name of the entry assembly. |
| `AppVersion` | string or `null` | Version of the entry assembly. |
| `NalixVersion` | string | Version of the Nalix libraries. |
| `StartedAt` | UTC, ISO 8601 | When the process started. |
| `ProcessorCount` | processors | What .NET sees; a fractional container quota is rounded up. |
| `CpuLimitCores` | cores (fraction) | `ProcessorCount` or, if smaller, the cgroup CPU quota (Linux). Read at most once a minute. |
| `UptimeMs` | ms | Time since the process started, on a monotonic clock. |
| `CpuTimeMs` | ms, cumulative | CPU time used, user and kernel. |
| `UserCpuTimeMs` | ms, cumulative | CPU time in user mode. |
| `KernelCpuTimeMs` | ms, cumulative | CPU time in kernel mode. |
| `WorkingSetBytes` | bytes | Physical memory of the process. |
| `ManagedHeapBytes` | bytes | Managed heap in use now, objects not yet collected included. |
| `HeapSizeBytes` | bytes or `null`, last GC | Size of the managed heap. |
| `CommittedBytes` | bytes or `null`, last GC | Memory committed by the garbage collector. |
| `FragmentedBytes` | bytes or `null`, last GC | Free space inside the heap. |
| `Gen0SizeBytes` | bytes or `null`, last GC | Size of generation 0 after the collection. |
| `Gen1SizeBytes` | bytes or `null`, last GC | Size of generation 1 after the collection. |
| `Gen2SizeBytes` | bytes or `null`, last GC | Size of generation 2 after the collection. |
| `LohSizeBytes` | bytes or `null`, last GC | Size of the large object heap after the collection. |
| `PohSizeBytes` | bytes or `null`, last GC | Size of the pinned object heap after the collection. |
| `MemoryLoadBytes` | bytes or `null`, last GC | Physical memory in use on the machine or in the container. |
| `HighMemoryLoadBytes` | bytes | Memory load above which the collector works harder to free memory. |
| `GcHeapLimitBytes` | bytes | Memory the collector may use (`TotalAvailableMemoryBytes`). In a container with a memory limit this is by default 75 % of that limit, not the limit itself. |
| `TotalAllocatedBytes` | bytes, cumulative | Bytes allocated on the managed heap. |
| `GcPauseTimePercent` | % or `null`, last GC | Share of time paused by the collector **since the process started** (an average, not a current value). For the current value use `Process.GcPausePercent` in the history. |
| `GcTotalPauseMs` | ms, cumulative | Time paused by the collector. |
| `LastGcPauseMs` | ms or `null`, last GC | Pause of that collection; a background collection pauses twice, both are added. |
| `Gen0Collections` | count, cumulative | Collections that included generation 0 (every collection). |
| `Gen1Collections` | count, cumulative | Collections that included generation 1. |
| `Gen2Collections` | count, cumulative | Full collections. |
| `PinnedObjects` | count or `null`, last GC | Pinned objects the collection met. |
| `FinalizationPending` | count or `null`, last GC | Objects that were ready for finalization. |
| `ServerGc` | boolean | Whether the server garbage collector is used. |
| `LatencyMode` | string | `GCSettings.LatencyMode` at the time of the report. |
| `ThreadPoolThreads` | threads | Threads that exist in the pool. |
| `ThreadPoolMinThreads` | threads | Worker threads the pool creates without delay. |
| `ThreadPoolMaxThreads` | threads | Most worker threads the pool may have. |
| `ThreadPoolBusyThreads` | threads | Worker threads in use. |
| `ThreadPoolPendingItems` | items | Work items waiting. |
| `ThreadPoolCompletedItems` | items, cumulative | Work items completed. |
| `ThreadPoolDelayMs` | ms or `null` | How long a queued work item waited for a thread: each report queues one probe unless one is still waiting, and shows the last measured delay, or the age of the waiting probe if longer. `null` until a probe has run or has waited since an earlier report. |
| `ExceptionCount` | throws, cumulative | Exceptions thrown since observability was switched on, caught or not. Like .NET's `dotnet.exceptions` it counts every throw, so an exception that passes through several `await`s counts more than once. |
| `LockContentions` | count, cumulative | Times a thread had to wait for a `Monitor` lock. |
| `ActiveTimers` | timers | Timers scheduled. |

## Events

The `Events` section (`RuntimeObservationTargets.EVENTS`) says which warnings and errors the server reported,
where, and since when. `UseObservability` starts keeping them at once; `ObservabilityOptions.EventsEnabled = false`
switches it off.

- **What arrives:** every warning, error and critical diagnostic event of the Nalix modules (Codec, Environment,
  Framework, Network, Runtime). The log calls of the application itself are **not** included. `UseLogger` is not
  needed, and does not change what is kept.
- **What a count means:** the number of **reports**, not of occurrences. Some places report once per packet (a
  handler that throws), others at most once per 5 or 20 seconds.
- **Bounds:** totals per level since the start, the last 50 events and at most 50 groups of equal events (level,
  source, event name, exception type). When a 51st group appears, the one silent longest is forgotten and counted in
  `ForgottenGroups`. Messages and exception texts are cut to 256 characters; no exception object is kept.
- **Event name:** the words of the message before the first one that holds `=` or a digit; when the first word is
  such a word, its part before `=`, or the whole word.
- **Addresses:** IP addresses, with or without a port, are written as `<address>`.

```json
{"Critical":0,"Errors":12,"Warnings":3,"ForgottenGroups":0,
 "Groups":[{"Key":"7","Level":"Error","Source":"…","Event":"handler-failed","Exception":"System.InvalidOperationException",
            "Count":12,"FirstUtc":"…","LastUtc":"…","LastMessage":"…"}],
 "Recent":[{"Key":"1201","TimeUtc":"…","Level":"Error","Source":"…","Message":"…",
            "Exception":"System.InvalidOperationException: …"}]}
```

Groups come latest report first and recent events newest first, so a report that is trimmed loses the oldest.
`Key` is a serial number that is never used again. History records the four numbers.

## History

Unless disabled, `UseObservability` also records numeric metrics to disk so a dashboard can browse past days:

- One append-only binary file per UTC day, `yyyyMMdd.nxh`, in `ObservabilityOptions.HistoryDirectory` (default
  `observability-history` under the Nalix data directory). One sample is written per interval, also when nothing
  changed. It stores the metrics whose value changed since the previous sample in that file (`u16` id + `f32` value;
  `f64` for whole numbers of 16 777 216 or more that an `f32` cannot hold), and the first sample after the file is
  opened, then at least every 64th, stores all of them; metric names are written once per file. File size therefore
  grows mostly with the number of metrics that change between samples.
- A metric that was not measured in a sample (its subsystem is gone or failed, the field is `null`, a rate cannot be
  computed yet) is recorded as unknown, and a bucket without any known value is `null`. Fields whose name ends in
  `Ticks` are points in time and are not recorded.
- A figure (value, average or maximum) of 16 777 216 or more that fits in 15 characters is answered rounded to a
  whole number, everything else with `f32` precision.
- Day files written by older versions are read, and continued in the new format. A server of an older version reads
  such a file only up to the first new record, and cuts it there when it writes to it.
- The file keeps the last `HistoryRetentionDays` UTC days (today included, 7 by default); older files are deleted.
- Sampling runs as a non-reentrant `TaskManager` recurring job (`HistoryInterval`, 10 s by default, never below 1 s):
  one `ObservationWriter` pass into a pooled buffer, one forward-only JSON walk (object fields only, per-item arrays
  skipped) and one file append.
- Samples are not kept in memory. The first query that needs a day file indexes it (where each run of at most 64
  samples that starts with all values lies, which times it holds, and the metric names); the index is extended as
  the file grows and rebuilt when the file was cut or replaced. The catalog is answered from the index, and a
  series reads only the parts of the files that overlap the range, folding samples into at most 2 000 buckets
  (average and maximum). A query's own memory use is bounded by the number of metrics times the bucket count.
- History queries run on the thread pool, one at a time, so they do not hold up packet dispatch. A connection has one
  query running or next in line; up to 32 more of its queries wait behind it, in order, so one connection cannot
  keep others waiting for more than one query. A further one is answered at once with `ProtocolReason.RATE_LIMITED`
  and no data.
- Derived figures are recorded too: `Process.CpuPercent` (of `CpuLimitCores`), `Process.GcPausePercent` (the increase
  of `GcTotalPauseMs` over the interval, 0 to 100), `Process.AllocationBytesPerSecond`, `Process.GcPerSecond`,
  `Buffers.RentsPerSecond`, `Buffers.BytesRentedPerSecond`, `Dispatch.ExecutionsPerSecond` and
  `Dispatch.ErrorsPerSecond`. Their interval is measured with a monotonic clock, so a correction of the wall clock
  does not distort them.

Query it with a `RuntimeObservation` at stage `HISTORY_REQUEST` whose `ObservationData` is a UTF-8 JSON query; the
reply is a `HISTORY_RESPONSE`. The JSON shapes are documented on `RuntimeObservationHistory`.

```csharp
builder.UseObservability(options =>
{
    options.HistoryInterval = TimeSpan.FromSeconds(5);
    options.HistoryRetentionDays = 14;
    options.HistoryTargets |= RuntimeObservationTargets.TASKS;
    // options.HistoryEnabled = false;  // live snapshots only
});
```

## Usage

```csharp
using Nalix.Hosting;
using Nalix.Observability;

NetworkApplication host = NetworkApplication.CreateBuilder()
    .UseObservability()                       // or .UseObservability("/etc/myapp/observability.private")
    .MapWebSocket<DefaultProtocol>()
        .OnPort(57207)
        .WithPath("/ws/")
        .Bind()
    .Build();
```

The key file holds one 64-character hex key (`#` comments allowed). When it is missing, a key is generated and
written there with private file permissions. Read the active key in code through `ObservabilityKey.Current`.
