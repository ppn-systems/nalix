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
- Derived rates are recorded too: `Process.CpuPercent`, `Process.AllocationBytesPerSecond`, `Process.GcPerSecond`,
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
