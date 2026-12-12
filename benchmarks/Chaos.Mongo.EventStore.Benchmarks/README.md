# Benchmarking Bulk Writes

Run the Event Store append benchmarks from the repository root with Docker available.

```bash
dotnet run -c Release --project benchmarks/Chaos.Mongo.EventStore.Benchmarks/Chaos.Mongo.EventStore.Benchmarks.csproj -- --filter "*EventStoreAppendBenchmarks*"
```

This uses BenchmarkDotNet's default job, which is the one to use for reported results. For a fast smoke test while
iterating, append `--job short` — it runs far fewer iterations and its numbers are **not** statistically meaningful:

```bash
dotnet run -c Release --project benchmarks/Chaos.Mongo.EventStore.Benchmarks/Chaos.Mongo.EventStore.Benchmarks.csproj -- --filter "*EventStoreAppendBenchmarks*" --job short
```

What it measures:

- `AppendWithoutBulkWrite` — the current append path without `WithBulkWriteOptimization()`
- `AppendWithBulkWrite` — the opt-in MongoDB 8+ client bulk-write append path

Each path runs with `ProtectionMode` set to `Off` (no sealing), `Chain` (seal events), or
`ChainWithChangeStream` (also run the change-stream candidate consumer continuously so the append
measurement includes its server-side load).

| Scenario | Events per append | Stream | Checkpoints |
|---|---:|---|---|
| `SingleEventNoCheckpoint` | 1 | `NewStream` or `ExistingStream` | Disabled |
| `MediumBatchNoCheckpoint` | 10 | `NewStream` or `ExistingStream` | Disabled |
| `CheckpointForcingBatch` | 50 | `NewStream` or `ExistingStream` | Interval 1, one checkpoint at the end of the append |
| `SingleObservationalEvent` | 1 | `ExistingStream` | Disabled |

What to expect:

For `SingleEventNoCheckpoint` and `MediumBatchNoCheckpoint`, bulk write combines the event inserts
and the read-model upsert in one round trip. `CheckpointForcingBatch` also includes one checkpoint
insert, so it can save the most round trips. `SingleObservationalEvent` only inserts an event and
has no other write to combine. Allocation savings per append can have a larger proportional effect
on small batches.

The benchmarks run against a local container, where a round trip costs microseconds against a per-append cost dominated
by transaction coordination and replica-set commit. This understates the optimization — treat local results as a
floor, and expect a larger gain against a remote replica set with real network latency.

Notes:

- The benchmark uses the real `MongoEventStore<TAggregate>` implementation from this repository.
- A MongoDB 8 replica set container is started automatically via Testcontainers, so Docker must be available locally.
- The single-event and medium-batch scenarios run without checkpoints; the checkpoint-forcing scenario exercises the
  three-collection EventStore write path.
- The single-observational-event scenario appends one observational event, which writes only the events collection.
  Observational events require a preceding state-changing event, so it runs against existing streams only.
