# Throttling and Rate Limiting

`RateLimitMiddleware` (`Nalix.Runtime`) throttles inbound packets with a token-bucket engine
(`TokenBucketLimiter`). Handlers opt into a per-handler policy with `[PacketRateLimit]`
(evaluated by `PolicyRateLimiter`); handlers without the attribute share a global fallback bucket
configured by `TokenBucketOptions`. A denied packet gets the usual `FAIL / RATE_LIMITED / RETRY` directive
(with the retry-after). A request (a packet with a sequence id) is always answered, up to 1024 per connection
within `DirectiveGuardOptions.DefaultCooldownMs`; beyond that the refusal is only logged. A packet without a
sequence id is told at most once per cooldown.

Escalation: soft throttle (`RetryAfterMs`) → hard lockout once `MaxSoftViolations` soft denials land inside
`SoftViolationWindowSeconds`.

## Partitioning

| `TokenBucketOptions.Partition` | Buckets are keyed by | Use when |
| :--- | :--- | :--- |
| `Endpoint` (default) | remote endpoint (IP) + opcode / policy | clients have distinct addresses |
| `Connection` | connection id + opcode / policy | many clients share one address (NAT, office, mobile carrier) |

The default is byte-for-byte the historical behavior. Nothing changes unless you set `Partition`.

## NAT / shared-IP deployments

With `Endpoint` partitioning every user behind one NAT address shares one bucket per opcode plus one global
bucket. A large office reconnecting after a server restart can trip soft violations and the hard lockout, and
then everyone behind that address is locked out.

Set `Partition = Connection`:

- `[PacketRateLimit]` policies and the global fallback bucket are keyed per connection, with the same capacity,
  refill, soft-violation and lockout semantics. A misbehaving connection locks out only itself.
- `EndpointAggregateMultiplier` (default `0` = off) adds a per-endpoint **aggregate ceiling**: a packet must also
  pass a per-endpoint bucket (same opcode / policy scope) whose capacity and refill are *multiplier ×* the policy
  values (rates are rounded to whole tokens per second, minimum 1). The aggregate is soft throttle only and never
  triggers a lockout, so one abuser cannot lock out the whole NAT. It still bounds an attacker who opens many
  connections from one IP. Choose a multiplier at least as large as the number of legitimate users you expect
  behind one address.
- A packet denied by its own connection bucket does not consume aggregate tokens, and a packet denied by the
  aggregate does not consume the connection's own tokens.

```csharp
using Nalix.Environment.Configuration;
using Nalix.Runtime.Options;

// Before the first rate-limited packet (for example during startup configuration).
TokenBucketOptions options = ConfigurationManager.Instance.Get<TokenBucketOptions>();
options.Partition = RateLimitPartition.Connection;
options.EndpointAggregateMultiplier = 50;
```

or in the configuration file (section `TokenBucket`):

```ini
Partition = Connection
EndpointAggregateMultiplier = 50
```

### Bounded state

- Per-connection entries are removed when the connection closes (`IConnection.ConnectionClosed`).
- They live in the same shard maps as endpoint entries, so the stale-entry sweep
  (`StaleEntrySeconds`, `CleanupIntervalSeconds`) and the `MaxTrackedEndpoints` cap apply unchanged. Past the cap,
  new keys are denied (existing behavior), so size `MaxTrackedEndpoints` for connections × distinct limited
  opcodes when using `Connection`.
- The aggregate entry is shared per endpoint and opcode / policy and is released by the stale sweep.
- The allowed hot path does not allocate; per-connection subjects are created once per connection and opcode.
