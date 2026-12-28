# List, requeue and delete dead-lettered queue items and failed outbox messages

> Issue: [#367](https://github.com/chA0s-Chris/Chaos.Mongo/issues/367)

## Rationale

Queue items that exhaust their retry budget become terminal, and outbox messages become `Failed`. Both stay in their collection for an operator, but the library offers no way to work with them. Requeueing by hand is error-prone: unless `AttemptCount` is reset, the next claim terminalizes the item again. Queue items also don't record why they failed. This plan adds an API to list, count, requeue and delete such items, and stores the last failure message on queue items.

The work stays one issue because queues and the outbox get the same operations with the same semantics. It is delivered as a stack so that each package can be reviewed on its own, with the outbox layer following the API shape settled in the queue layer.

## Acceptance Criteria

### Layer 1: Queues

- [x] Terminal items of a queue can be listed in pages, counted, requeued and deleted, by ID or all at once.
- [x] A requeued item gets its full retry budget and is processed by a running subscription.
- [x] Requeueing or deleting an item that is not terminal when the write executes, for example because it was requeued concurrently, changes nothing and returns `false`.
- [x] An item whose payload cannot be deserialized can be listed, requeued and deleted. Only reading its typed payload fails.
- [x] The update that records a handled failure also stores its message on the queue item, whether the failure led to a retry or to the terminal state. Items without a stored message stay readable.
- [x] An integration test confirms with `explain` that listing uses `IX_Queue_Processing` without an in-memory sort. It passes on all three images of `MongoDbTestImages`.
- [x] Consumers can create a terminal queue item for their own tests without a database.
- [x] `docs/queues.md`, `docs/production-checklist.md` and `docs/testing.md` cover the queue API.
- [x] Automated tests cover the behavior above. On this branch, package validation against 1.0.0 passes, the Release build has no warnings and `bash ./build.sh Test` passes, including the coverage gate.

### Layer 2: Outbox

- [ ] `Failed` messages of the default outbox and of each typed outbox can be listed in pages, counted, requeued and deleted, by ID or all at once, without affecting other outboxes.
- [ ] A requeued message gets its full retry budget and is published by a running processor whose processing filter selects it.
- [ ] Requeueing or deleting a message that is not `Failed` when the write executes, for example because it was requeued concurrently, changes nothing and returns `false`.
- [ ] The outbox configurator creates an index for `Failed` messages. An integration test confirms with `explain` that listing uses it without an in-memory sort. It passes on all three images of `MongoDbTestImages`.
- [ ] Consumers can create a failed outbox message for their own tests without a database.
- [ ] `docs/transactional-outbox.md`, `docs/production-checklist.md` and `docs/testing.md` cover the outbox API.
- [ ] Automated tests cover the behavior above. On the complete stack, package validation against 1.0.0 passes, the Release build has no warnings and `bash ./build.sh Test` passes, including the coverage gate.

## Technical Details

### Stack Design

1. `0367-list-requeue-and-delete-dead-lettered-queues` — store the failure message on queue items and add the dead-letter API for queues, with test factory and documentation.
2. `0367-list-requeue-and-delete-dead-lettered-outbox` — add the matching API for the default and typed outboxes, with index, test factory and documentation; depends on the queues layer for the API shape and the shared guides.

### API

All types and members in this section are new. The signatures are exact; documentation comments are omitted.

```csharp
namespace Chaos.Mongo.Queues;

public interface IMongoQueueDeadLetters
{
    MongoQueueDefinition QueueDefinition { get; }

    Task<Int64> CountAsync(CancellationToken cancellationToken = default);
    Task<Int64> DeleteAllAsync(CancellationToken cancellationToken = default);
    Task<Boolean> DeleteAsync(ObjectId id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MongoQueueItem>> ListAsync(ObjectId? afterId = null, Int32 limit = 100, CancellationToken cancellationToken = default);
    Task<Int64> RequeueAllAsync(CancellationToken cancellationToken = default);
    Task<Boolean> RequeueAsync(ObjectId id, CancellationToken cancellationToken = default);
}

public interface IMongoQueueDeadLetters<TPayload> : IMongoQueueDeadLetters
    where TPayload : class
{
    Task<MongoQueueItem<TPayload>?> GetAsync(ObjectId id, CancellationToken cancellationToken = default);
}

// Test factory on MongoQueueItem
public static MongoQueueItem<TPayload> CreateTerminal<TPayload>(TPayload payload,
                                                                ObjectId? id = null,
                                                                DateTime? createdUtc = null,
                                                                Int64 attemptCount = 1,
                                                                String? error = null,
                                                                DateTime? closedUtc = null)
    where TPayload : class;

// Test factory on OutboxMessage
public static OutboxMessage CreateFailed(String type,
                                         BsonDocument payload,
                                         String? correlationId = null,
                                         ObjectId? id = null,
                                         DateTime? createdUtc = null,
                                         Int64 attemptCount = 1,
                                         String? error = null,
                                         DateTime? failedUtc = null);
```

- `IOutboxFailedMessages` in `Chaos.Mongo.Outbox` has the same members except `QueueDefinition`, and `ListAsync` returns `OutboxMessage`. `IOutboxFailedMessages<TOutbox>` inherits from it without adding members. There is no `GetAsync`, because `OutboxMessage` already carries the raw payload.
- These are new interfaces because `IMongoQueue<in TPayload>` is contravariant and a new member on an existing public interface would need a default implementation.
- `WithQueue` registers the queue service as a singleton under both interfaces, so that `IEnumerable<IMongoQueueDeadLetters>` covers all queues. It must use the collection name the queue itself resolves, including a generated one. `WithOutbox` and `WithOutbox<TOutbox>` follow the registration pattern of `IOutboxProcessor` and `IOutboxProcessor<TOutbox>`.
- Neither service needs a running subscription or processor.
- `GetAsync` returns `null` when the item doesn't exist or isn't terminal. When the payload can't be deserialized, the driver's exception propagates.
- `ListAsync` throws `ArgumentOutOfRangeException` for a `limit` below 1.
- The test factories follow `OutboxMessage.Create`: they validate their arguments the same way, and `CreateFailed` starts with the same parameters. Omitted times default to the current UTC time. `error` is optional, because an item can fail without a stored message. The created items have the state the library stores for a terminal item or a `Failed` message, without a lock.

### Listing

- Pages are ordered by `_id` and continue after `afterId`, so requeueing or deleting items between two pages doesn't skip others.
- Listing queue items returns the non-generic `MongoQueueItem`. The query excludes `Payload` on the server, so a page neither transfers nor deserializes payloads. `Projection.As<MongoQueueItem>()`, which the subscription uses, only changes the result type on the client.
- The queue filter is `IsClosed: true`, `IsLocked: false`, `LockedUtc: null` and `IsTerminal: true`. Every release since the terminal state was introduced clears the lock fields when it terminalizes an item. With all four conditions, MongoDB 7.0, 8.0 and 9.0 read a page from `IX_Queue_Processing` in `_id` order. Without the lock conditions, the server reads all remaining terminal keys and sorts them.
- The `explain` tests run the library's own queries, without a hint, for the first page and for a page after `afterId`. Dead-lettered items are a minority of the seeded collection, as in production, so that the planner's choice is meaningful. There are clearly more of them than fit on a page, and the number of keys read must depend on the page size, not on that total. MongoDB 7.0 merges two ordered scans of the queue index, which is not an in-memory sort. `CHAOSMONGO_MONGODB_IMAGE` selects the server image locally.
- `IX_Queue_Processing` is created only when a subscription starts. The new service doesn't create indexes, which the documentation should say.
- The outbox gets the index `IX_Outbox_Failed` on `{ State: 1, _id: 1 }` with the partial filter `State == Failed`, always created by the configurator. The index filter, all `Failed` filters and the requeue update use the typed builders for `OutboxMessage`, as the configurator does today, because a consumer can configure how `State` is serialized. MongoDB rejects a partial index on `_id` alone. The name becomes part of the compatibility contract. Existing outboxes get the index when the configurator next runs, which happens before an automatically started processor begins. On an existing collection, that first run waits for the index build, which scans the whole collection. The documentation should say so, and that deployments that provision indexes separately must add it.

### Requeue and delete

- Every write repeats the terminal or `Failed` condition in its filter, so it applies only while the item is still dead-lettered. The state at the time of the write decides: an item that was requeued and then failed permanently again can be requeued or deleted again.
- Requeueing a queue item resets `AttemptCount`, `IsClosed` and `IsTerminal` and removes `ClosedUtc`, `DeferredUtc` and `Error`. Requeueing an outbox message sets `State` to `Pending`, resets `AttemptCount` and removes `FailedUtc`, `NextAttemptUtc` and `Error`. The lock fields of both are left cleared.
- `RequeueAllAsync` and `DeleteAllAsync` are one multi-document write each and return the number of changed items. Each item changes atomically, the operation as a whole doesn't. After an interruption it can be repeated.
- A subscription finds requeued items by polling, because its change stream only reports inserts. An idle subscription polls at least once per second, so no additional wake-up is needed.
- Requeue and delete need an acknowledged write concern, because they report what they changed. With an unacknowledged one, they throw `InvalidOperationException` before sending the write, as GridFS does. Tests cover this for queues and the outbox.
- #368 introduces a next-attempt time for queue items and a new retry update. Requeueing must clear that time, and the retry update must store `Error`. Whichever of the two issues is merged second makes these changes.

### Failure message

- `MongoQueueItem` gets the nullable property `Error`, named as in the outbox. Its element name is pinned in `MongoSerializationSetup`, and it is omitted while `null`. Instances running 1.0 ignore the additional element.
- `HandleFailedQueueItemAsync` stores the exception message in the update it already performs, for the retry and for the terminal transition. The retry update stays best effort: if it fails or the lock has changed hands, an earlier message or none remains, and the next granted acquisition counts as a lock recovery, as `docs/queues.md` already describes for a failed follow-up write. A terminal update that fails, for example because the message would exceed the document size limit, is handled as today: once the lease has expired, the next acquisition makes the item terminal, without the new message.
- An item that is terminalized while being acquired keeps the message of an earlier handled failure. If every attempt was abandoned, for example by a crash, there is none.
- `Error` stays on an item that succeeds after a retry, as in the outbox. It describes the last failure, not the current state.

### Metrics and logging

- `CreatedUtc` stays unchanged when an item is requeued. `chaos.mongo.queue.processing.queue_age` and `chaos.mongo.outbox.message.age` therefore include the dead-lettered time, and requeueing old items can trigger alerts on them. The documentation should say so.
- Requeueing and deleting are logged at information level and recorded in no metric. A counter can be added later, but its name could not be changed afterwards.
- An item that fails permanently again after a requeue is counted as terminal again. `docs/transactional-outbox.md` says that `publish.terminal_failed` counts each message once and must be corrected to once per transition to `Failed`.

### Behavior to document

- Requeued items and messages keep their ID and are therefore selected before newer ones: in queues with the default prioritizer, and in the outbox also before messages with a due retry. This is no guarantee of the execution order. Requeueing a large backlog can delay new work.
- The outbox API covers every `Failed` message of the outbox, regardless of its processing filter. A requeued message that doesn't match the filter stays `Pending`.
- `RequeueAllAsync` and `DeleteAllAsync` apply to every item that is dead-lettered when the write reaches it, including items that were not in an earlier listing. Because pages follow the ID, an older item that is dead-lettered while pages are read can be missing from the listing. Deleting by ID limits the operation to the chosen items, but an item that was requeued and failed permanently again since it was inspected is deleted as well.
- `Error` holds the exception message unchanged, and terminal items keep it until they are requeued or deleted. Handlers should not put secrets or personal data into exception messages.
- Requeueing repeats the delivery. Handlers and publishers must tolerate that an earlier attempt may already have succeeded in part.

### Non-goals

A separate dead-letter collection, a user interface or HTTP endpoints, and automatic requeueing.
