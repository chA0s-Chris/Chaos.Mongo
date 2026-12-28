# Event store: append to multiple aggregate streams atomically

> Issue: [#366](https://github.com/chA0s-Chris/Chaos.Mongo/issues/366)

## Rationale

Some business operations change several aggregates that must never disagree, for example two `Account` aggregates of one store, or an `Order` and an `InventoryItem` of different stores. `IEventStore<TAggregate>.AppendEventsAsync` accepts events for one aggregate and always opens its own transaction, so the public API cannot commit such an operation atomically. This plan adds an API that appends to several event streams in one MongoDB transaction and keeps the guarantees of a single append for each of them.

The work stays one issue because the engine has no purpose without the new API. It is delivered as a stack so that the refactoring of the existing append path can be reviewed separately from the new behavior.

## Acceptance Criteria

### Layer 1: Engine

- [x] `IEventStore<TAggregate>.AppendEventsAsync` runs through an internal engine that prepares, persists and retries a list of event streams, with the single append as a list of one.
- [x] The behavior of `AppendEventsAsync` and the public API are unchanged. The existing tests pass without changed expectations.
- [x] Integration tests call the internal engine with two streams. A write failure in the second stream rolls back the writes of the first, and a retryable conflict in one stream reloads and retries both.
- [x] On this branch, `bash ./build.sh Test` passes, including the coverage gate.

### Layer 2: API

- [x] One `IMultiEventStreamAppender.AppendAsync` call appends atomically to several streams of the same store and to streams of different stores.
- [x] An error in any stream or in `onBeforeCommit` that ends the append leaves no events, read models or checkpoints of any stream behind. It also undoes integrity data that the append added to older events, and writes that the callback made through its session.
- [x] When all versions in the batch are store-assigned, a retryable conflict in one stream reloads all streams, executes all events again and retries within the retry budget. When any stream uses explicit versions, a conflict fails the append immediately.
- [x] `expectedRevision` is optional for each stream. In a batch whose versions are all store-assigned, a concurrent write to a stream without `expectedRevision` causes no concurrency error within the retry budget and no lost update. The batch still fails when an event's `Execute` rejects the reloaded state or another stream's `expectedRevision` no longer matches.
- [x] Stores with different `MaxAppendRetries` values limit the batch to the lowest one.
- [x] With store-assigned versions, an already stored event ID in a later stream throws `MongoDuplicateEventException` for that stream, even when an earlier stream has new event IDs and a stale `expectedRevision`. No event is executed.
- [x] These inputs throw before any database access:
  - `ArgumentException` for an empty batch, for a stream added twice, and for every input that a single append rejects without reading the stream;
  - `InvalidOperationException` naming the aggregate type when no event store is registered for it.
- [x] A stale explicit version, a gap in explicit versions, a mismatching `expectedRevision`, a duplicate event ID and a failed event validation in any stream reject the whole batch with the same exception types as a single append and are not retried.
- [x] Errors identify the affected stream, for single and multi-stream appends:
  - a `MongoEventStoreException` caused by a stream exposes the type and ID of the aggregate, including the final `MongoConcurrencyException` after the retry budget is exhausted;
  - an `ArgumentException` that the library throws for one stream, including a stream added twice and every input rejected before database access, names both in its message; an empty event list has no ID to name.
- [x] When the append throws, store-assigned versions are reset to `0` on the events of all streams that use them.
- [x] Observational events, checkpoints, integrity protection and the bulk-write optimization work in one batch across stores with different settings:
  - every protected stream passes verification and, with integrity anchoring configured, yields an anchor candidate;
  - on MongoDB 8 or later, the commands of one transaction show a client bulk write for a store that enables the optimization and ordinary writes for a store that does not.
- [x] An observational event with `expectedRevision` guards an aggregate that the operation does not change. If the batch commits, the guarded stream gains that event, and its read model and checkpoints stay unchanged. If a state change of the guarded aggregate commits first, the batch fails with `MongoConcurrencyException` and persists nothing.
- [x] A test double for `IMultiEventStreamAppender` can read the submitted streams, events and expected revisions from the batch, return a result of its choice, and throw event store exceptions that name a stream.
- [x] Integration tests cover these behaviors, including concurrent batches with overlapping streams.
- [x] `docs/event-store.md`, `docs/testing.md` for test doubles, and the XML documentation cover:
  - the new API and when to prefer the outbox;
  - when to supply `expectedRevision` and when to omit it;
  - the retry budget of a batch;
  - the `AggregateType` and `AggregateId` properties on exceptions, including when they are `null`;
  - how to guard an aggregate that the operation does not change, and why not to guard heavily shared aggregates this way;
  - the contract of `onBeforeCommit`;
  - that an error can leave the outcome of the commit unknown, and that the caller confirms the original operation by its event IDs before treating a retry or a duplicate as success;
  - that `Execute` must throw a new exception instance each time, because the event store adds the stream details to it;
  - that decorators of `IEventStore<TAggregate>` do not apply to multi-stream appends;
  - that hash chains do not link streams, and how a shared operation ID on the events records the relation;
  - why a nested `AppendEventsAsync` in `onBeforeCommit` is not atomic.
- [x] On this branch, `bash ./build.sh PackCheck` passes against the 1.0.0 baseline, and `bash ./build.sh Test` passes, including the coverage gate.

## Technical Details

### Stack Design

1. `0366-event-store-append-to-multiple-aggregate-engine` — move the append path of `MongoEventStore<TAggregate>` into an internal engine that works on a list of streams, without a public change.
2. `0366-event-store-append-to-multiple-aggregate-api` — expose multi-stream appends, with registration, stream details on exceptions, tests and documentation; depends on the engine layer. Layer 1 verifies the engine's coordination of two streams through internal access; this layer verifies the complete behavior through the public API.

### API

The contract, with new types in the `Chaos.Mongo.EventStore` namespace:

```csharp
public interface IMultiEventStreamAppender
{
    Task<MultiEventStreamAppendResult> AppendAsync(
        MultiEventStreamAppendBatch batch,
        Func<IClientSessionHandle, MultiEventStreamAppendResult, IMongoHelper, CancellationToken, Task>? onBeforeCommit = null,
        CancellationToken cancellationToken = default);
}

public sealed class MultiEventStreamAppendBatch
{
    public IReadOnlyList<MultiEventStreamAppendEntry> Entries { get; }

    public MultiEventStreamAppendBatch Add<TAggregate>(IEnumerable<Event<TAggregate>> events, Int64? expectedRevision = null)
        where TAggregate : class, IAggregate, new();
}

public abstract class MultiEventStreamAppendEntry
{
    public Guid AggregateId { get; }
    public Type AggregateType { get; }
    public Int64? ExpectedRevision { get; }
}

public sealed class MultiEventStreamAppendEntry<TAggregate> : MultiEventStreamAppendEntry
    where TAggregate : class, IAggregate, new()
{
    public IReadOnlyList<Event<TAggregate>> Events { get; }
}

public sealed class MultiEventStreamAppendResult
{
    public MultiEventStreamAppendResult(IEnumerable<IAggregate> aggregates);

    public TAggregate Get<TAggregate>(Guid aggregateId) where TAggregate : class, IAggregate, new();
}
```

- The API is a new interface, because adding a member to `IEventStore<TAggregate>` would need a default implementation under the compatibility policy.
- A stream is identified by aggregate type and ID everywhere, including the result lookup and the check for a stream added twice. Aggregates of different types may share an ID. Event IDs are unique per store, also across its streams; different stores may use the same event ID.
- `Add` copies the events, takes the entry's `AggregateId` from the first one and throws `ArgumentException` when there is none or when an event is `null`. `AppendAsync` performs all other validation. It checks every event against the entry's `AggregateId`, because the events stay mutable after `Add`, and rejects a mismatch with `ArgumentException`.
- Entries are created only by `Add`; their types have no public or protected constructors.
- `Get` throws `KeyNotFoundException` when the result holds no aggregate of exactly that type and ID. The result's constructor is public for test doubles and rejects duplicates with `ArgumentException`.
- `WithEventStore<TAggregate>` registers the service once as scoped, whatever the number of stores. All stores of a container share one `IMongoHelper`, so one session covers them.
- The appender resolves the store options itself. It does not call `IEventStore<TAggregate>`, so consumer decorators of that interface do not apply.

### Append and retry

- Each stream keeps the split between preparation and persistence that `AppendOnceAsync` has today. Preparation runs outside the transaction.
- Preparation runs in two passes. The first reads the head, assigns or validates versions and checks stored event IDs for every stream. The second loads the read models, checks `expectedRevision` and executes the events. With store-assigned versions, retrying a committed batch therefore reports `MongoDuplicateEventException` when any of its events keeps its ID, even when a revision is stale by now.
- Stored event IDs are looked up in the same cases as today: for store-assigned versions and for a stale explicit version. A duplicate ID at a fresh explicit position is still detected by the insert. For a single stream, the order of checks stays as it is.
- Before the transaction starts, the concurrency index is verified for each store that has the verification enabled, and MongoDB 8 support is verified if any participating store enables the bulk-write optimization.
- Retryable conflicts are the ones that `AppendOnceAsync` returns today: a read model whose revision differs from the stream head, and a duplicate key on the `(AggregateId, Version)` index. A `MongoConcurrencyException` from sealing predecessors during the append propagates without a retry. The driver's own transaction retries do not count against the budget.
- `expectedRevision` states that the caller's decision depended on that revision. Without it, the events are executed against the current state of each attempt, and the unique `(AggregateId, Version)` index still prevents lost updates. Rules enforced in `Execute` are checked again on every retry.
- The retry budget of a batch is the lowest `MaxAppendRetries` of the participating stores.
- Each stream is written separately with its own store's bulk-write setting. This supports mixed settings and attributes write errors to a stream, at the cost of at least one round trip per stream.
- `onBeforeCommit` runs once per transaction attempt, after the writes of all streams. When the callback throws a transient transaction error, the driver may retry the transaction within its own time limits. An exception that ends the append propagates unchanged and is never classified as a stream conflict or attributed to a stream. Otherwise it follows the contract of the single append: it leaves the commit to the appender, must be safe to repeat, treats the aggregates as read-only and throws to signal failure. If it aborts the transaction itself and returns normally, the append returns the result although nothing was persisted.
- If the driver cannot confirm the commit, its error propagates as in a single append. The batch stays atomic, but it may have been committed.
- The deterministic test hook `AfterStreamHeadRead` keeps its position between reading the head and the read model. Multi-stream tests need an equivalent.

### Exceptions

`MongoEventStoreException` gets the new nullable properties `AggregateType` (`Type?`) and `AggregateId` (`Guid?`) with public `init` accessors, so that test doubles can set them. The engine fills them in through internal access, because it annotates exceptions that already exist. It does so at the boundary of each stream's work, which also covers a `MongoEventValidationException` thrown by `Execute`. The exception created when the retry budget is exhausted carries the stream of the last conflict. A `MongoConcurrencyIndexMissingException` concerns a store rather than a stream, so only `AggregateType` is set. Other exceptions from `Execute`, including an `ArgumentException`, propagate unchanged. The messages of the library's own `ArgumentException`s gain the aggregate type and ID in layer 2, for single appends too.

### Guarding an unchanged aggregate

No separate API is needed. The caller adds an `ObservationalEvent<TAggregate>` with `expectedRevision` to the batch. A state change that commits first takes the event's position, and the append fails: on the revision check of the retry, or immediately when a stream uses explicit versions. The guard costs one event in that stream and requires an existing aggregate. Batches that guard the same aggregate compete for its next position and can exhaust the retry budget.

### Tamper evidence

Every stream keeps its own hash chain, and the stored format does not change. The chains do not prove that events of different streams belong together. Applications record that relation with a shared operation ID as a regular event property, which the chain then covers.
