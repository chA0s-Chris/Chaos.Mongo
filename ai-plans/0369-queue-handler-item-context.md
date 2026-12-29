# Give queue handlers access to the item ID and attempt number

> Issue: [#369](https://github.com/chA0s-Chris/Chaos.Mongo/issues/369)

## Rationale

Queue processing is at-least-once, and the documentation asks for idempotent handlers. A handler receives only the payload and a cancellation token, though, so it can't recognize a repeated delivery unless the application puts its own identifier into the payload. It also can't log the attempt number or act differently on the last attempt. The subscription knows all of this.

This plan adds a handler interface, derived from the existing one, that receives a read-only context with the item ID, attempt number, last-attempt flag and creation time. The existing interface stays as it is, so existing handlers and calls keep working without changes.

## Acceptance Criteria

- [x] A handler can read the item ID, the attempt number starting at 1, the last-attempt flag and the creation time of the item it processes. It implements a single method for this and is registered by type or by factory with the existing builder methods.
- [x] The item ID stays the same across retries and the attempt number increases, both after a handled failure and after an expired lease.
- [x] The last-attempt flag is `true` exactly on attempt `N + 1` with `WithMaxRetries(N)`, `true` on the only attempt with `WithNoRetry()`, and always `false` with unlimited retries.
- [x] `IMongoQueuePayloadHandler<TPayload>` is unchanged. A handler that implements only this interface is still called through its existing method, with the same payload and cancellation token as before, whether registered by type or by factory.
- [x] A handler that uses the context can be unit tested without a database.
- [x] `docs/queues.md` and `docs/testing.md` cover the context and show how to use the item ID for idempotency, including that publishing the same payload twice creates two items with different IDs.
- [x] The documented idempotency pattern applies a handler's database changes only once, both when an attempt fails after its commit and when two attempts for the same item overlap.
- [x] Automated regression tests cover the context values, the choice of handler method and the idempotency pattern, including every scenario listed under "Tests" in Technical Details.
- [x] `bash ./build.sh Test` passes, including the coverage gate.
- [x] `bash ./build.sh PackCheck` passes, including package validation against 1.0.0.
- [x] `dotnet build -c Release Chaos.Mongo.slnx` completes without warnings.

## Technical Details

### API

Both types are new. The signatures are exact; documentation comments and the exception message are omitted.

```csharp
namespace Chaos.Mongo.Queues;

public sealed class MongoQueueItemContext
{
    public required Int64 AttemptNumber { get; init; }
    public required DateTime CreatedUtc { get; init; }
    public required Boolean IsLastAttempt { get; init; }
    public required ObjectId ItemId { get; init; }
}

public interface IMongoQueueContextPayloadHandler<in TPayload> : IMongoQueuePayloadHandler<TPayload>
    where TPayload : class
{
    Task HandlePayloadAsync(TPayload payload, MongoQueueItemContext context, CancellationToken cancellationToken = default);

    Task IMongoQueuePayloadHandler<TPayload>.HandlePayloadAsync(TPayload payload, CancellationToken cancellationToken)
        => throw new NotSupportedException();
}
```

- The issue prefers an overload on the existing interface as a starting point. The owner chose the derived interface instead on 2026-12-28, because the overload has two compatibility costs: `var f = handler.HandlePayloadAsync;` no longer compiles, and a loose mock of the existing interface silently stops running its setup.
- The derived interface needs no registration methods of its own, contrary to what the issue assumes. The existing `WithPayloadHandler` methods accept any handler that implements `IMongoQueuePayloadHandler<TPayload>`.
- The derived interface supplies the existing method, so a handler implements only the one with the context. The supplied method throws because there is no real context to pass on, and an invented one would give the handler a wrong item ID. The exception message names the handler type and says that the handler needs a context. A handler's own implementation of the existing method takes precedence, including an inherited one.
- The context has public `init` properties, like `GridFSFile<TMetadata, TFileId>`, so tests create it with an object initializer. All four are `required`, so neither the library nor a test can forget one. Properties added later must not be `required`, because the compatibility policy treats that as breaking.
- `AttemptNumber` is an `Int64` because `MongoQueueItem.AttemptCount` is one and can exceed `Int32.MaxValue`.
- A scratch build on .NET 10 and 11 with `PublicApiAnalyzers` 5.6.0 confirmed the interface shape and the precedence rule. It reported neither RS0026 nor RS0027, so no suppression is needed. The new members go into `PublicAPI.Unshipped.txt`.

### Subscription

- `ProcessQueueItemAsync` checks whether the resolved handler implements `IMongoQueueContextPayloadHandler<TPayload>`. If so, it calls the method with the context; otherwise it calls the existing method exactly as today. The check also matches a contravariant handler, for example an `IMongoQueueContextPayloadHandler<Object>` that a factory returns for a specific payload type.
- The subscription already has every value for the context: the attempt number it granted, and the item ID and creation time from the acquisition. No additional read or stored field is needed.
- The last-attempt flag must be the exact opposite of the retry decision in `HandleFailedQueueItemAsync`. Both should use one shared check, so they can't diverge.
- `MaxRetries` is the value configured on the processing subscription, not a stored one. The flag therefore means that this attempt is the last one that this subscription's retry budget allows. The documentation comment of `IsLastAttempt` must say this and must not promise that no further attempt follows.

### Behavior to document

In `docs/queues.md`:

- When to implement which interface, with an example of a handler that uses the context. The builder options keep their meaning for both.
- Calling the existing method on a handler that supports only the context throws `NotSupportedException`. This affects a wrapper that implements only the existing interface: its items fail visibly instead of losing the context unnoticed. A wrapper for such handlers must implement the new interface and forward the context.
- The item ID identifies a queue item, not a business operation. Publishing the same payload twice creates two items with different IDs. Detecting that needs a business key in the payload.
- The idempotency example inserts a record for the item in the same transaction as the handler's database changes, and skips the work when the record already exists. The item ID must be the record's `_id`, or have a unique index. After an expired lease, an earlier attempt can still be running while the next one starts, so both can find no record. Uniqueness lets only one of them commit. The other transaction is rolled back, and its retry finds the record.
- The example needs a replica set or sharded cluster because of the transaction, although queues also run on a standalone server.
- The records must be kept for as long as an item can be delivered again, which includes a later requeue of a dead-lettered item.
- For effects outside the database, the handler can pass the item ID on as an idempotency key if the receiver supports one.
- The section on publishing within a lease recommends an identifier derived from the source work. It should name the source item's ID as one such identifier.
- The attempt number counts granted acquisitions, not handler calls. A handler may never see attempt 1, for example when resolving it failed on that attempt. Requeueing a dead-lettered item keeps the ID and restarts the number at 1, so attempt 1 doesn't prove that the item was never delivered before.
- The last-attempt flag says that this attempt is the last one allowed by the retry budget of the subscription that processes the item. If it fails, no further attempt follows as long as all instances use the same budget and nobody requeues the item. If the lease expires before the attempt is finished, an instance with a larger budget can still grant another one, for example during a rolling deployment that changes `WithMaxRetries`.
- The flag doesn't guarantee that a handler sees it: the last attempt can also be used up before the handler runs, or be cut off by a crash or a shutdown. A notification sent on the last attempt is therefore best effort, and monitoring dead-lettered items remains necessary.

In `docs/testing.md`: an example that creates a `MongoQueueItemContext` and calls a handler directly.

### Tests

- Unit tests of the subscription cover the last-attempt flag around the limit, for `WithNoRetry()` and for unlimited retries, as well as the choice of method for both kinds of handler and for a contravariant one.
- Unit tests of the derived interface show that the supplied method throws `NotSupportedException` with the handler type in its message, and that a handler's own or inherited implementation takes precedence.
- Tests for handlers with only the existing method assert that the handler itself received the payload and the token. The existing Moq tests in `MongoQueueSubscriptionTests` don't show this, because they only check what happens afterwards.
- Integration tests cover a retry after a handled failure, a reclaim after an expired lease, and a requeued item, whose attempt number restarts at 1 under the same ID.
- Integration tests of the idempotency pattern cover an attempt that commits its change and then fails, and two overlapping attempts that have both found no record before either writes one. The overlap test can call the handler directly with the same item ID, so it doesn't depend on lease timing.
- New tests use hand-crafted handlers.

### Non-goals

Completing, deferring or dead-lettering an item from the handler, and extending the lease from the handler.

PR/MR description must include:

- State that existing handlers, calls and mocks need no change, and that no stored data changes.
- State that the context comes through a derived interface instead of the overload the issue preferred, and why.
- State that a wrapper which implements only the existing interface can't call a handler that supports only the context.
