# Message Queues

Chaos.Mongo provides typed, MongoDB-backed queues for asynchronous processing. Queue items are leased while a handler runs, allowing another subscriber to recover abandoned work.

Processing is at-least-once while attempts remain: the handler can run more than once for the same item, for example after a failure or an expired lease. With a finite retry budget, the budget can also run out before the handler runs at all, because a granted lock acquisition consumes an attempt before the payload is deserialized and the handler is resolved. An acquisition abandoned by a crash, a payload that cannot be deserialized or a handler that cannot be resolved therefore uses up an attempt; see [Recovery and retention](#recovery-and-retention).

## Define a payload and handler

Queue payloads are reference types that the MongoDB driver can serialize:

```csharp
public sealed class EmailMessage
{
    public string To { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
}
```

A parameterless constructor is not required, so a positional record such as
`public sealed record EmailMessage(string To, string Subject, string Body);` works as well.

Implement the typed handler:

```csharp
using Chaos.Mongo.Queues;

public sealed class EmailMessageHandler(IEmailService emailService)
    : IMongoQueuePayloadHandler<EmailMessage>
{
    public Task HandlePayloadAsync(
        EmailMessage payload,
        CancellationToken cancellationToken = default)
        => emailService.SendAsync(
            payload.To,
            payload.Subject,
            payload.Body,
            cancellationToken);
}
```

A handler that needs to know which queue item it processes, or which attempt this is, implements
`IMongoQueueContextPayloadHandler<TPayload>` instead; see [Read the item ID and attempt number](#read-the-item-id-and-attempt-number).

## Register a queue

```csharp
using Chaos.Mongo;

services.AddMongo("mongodb://localhost:27017", "myDatabase")
    .WithQueue<EmailMessage>(queue => queue
        .WithPayloadHandler<EmailMessageHandler>()
        .WithCollectionName("email_queue")
        .WithAutoStartSubscription()
        .WithBatchSize(10)
        .WithLockLeaseTime(TimeSpan.FromMinutes(2))
        .WithMaxRetries(5)
        .WithRetentionPeriod(TimeSpan.FromHours(6)));
```

When the handler needs more than constructor injection can supply, register a factory instead. Each queue item is handled in its own DI scope: the handler is resolved from that scope and the scope is disposed once handling completes, whether it succeeds, fails, or is canceled. The handler type registration and the factory both receive the item's scoped `IServiceProvider`, so either way a handler may depend on scoped services such as a `DbContext`. A queue accepts either a handler type or a factory, not both:

```csharp
using Chaos.Mongo;

services.AddMongo("mongodb://localhost:27017", "myDatabase")
    .WithQueue<EmailMessage>(queue => queue
        .WithPayloadHandler(sp => new EmailMessageHandler(
            sp.GetRequiredService<IEmailService>()))
        .WithAutoStartSubscription());
```

If no collection name is specified, `IMongoQueueCollectionNameGenerator` derives one from the payload type. A queue is registered as `IMongoQueue<TPayload>` and as the non-generic `IMongoQueue`.

`WithQueue` throws `ArgumentNullException` when `configure` is `null`, and `InvalidOperationException` when a queue for the same payload type is already registered, or when the configured queue has neither a handler type nor a handler factory, or both. Exceptions that builder methods throw inside `configure` propagate from `WithQueue`.

`IMongoQueue<TPayload>.QueueDefinition` exposes the resolved configuration as a `MongoQueueDefinition`:
`AutoStartSubscription`, `BatchSize`, `CollectionName`, `LockLeaseTime`, `MaxRetries`, `PayloadType`,
`RetentionPeriod`, `RetryBackoffInitialDelay` and `RetryBackoffMaxDelay`. The two backoff delays are `null` unless a
backoff is configured. Use it to introspect a queue's effective settings at runtime, for example in
diagnostics or health checks.

### Builder options

| Method | Default | Validation and effect |
|---|---|---|
| `WithPayloadHandler<THandler>()` | None; a handler type or a factory is required | `THandler` must be a class implementing `IMongoQueuePayloadHandler<TPayload>`, enforced at compile time. Registers `THandler` as the transient handler. |
| `WithPayloadHandler(Type)` | None | Throws `ArgumentNullException` for `null`, and `InvalidOperationException` immediately unless the type is a non-abstract class implementing `IMongoQueuePayloadHandler<TPayload>`. Registers the type as the transient handler. |
| `WithPayloadHandler(Func<IServiceProvider, IMongoQueuePayloadHandler<TPayload>>)` | None | Throws `ArgumentNullException` for `null`. Creates the handler from the item's scoped `IServiceProvider`. |
| `WithAutoStartSubscription()` | Off | Starts the subscription with the hosted application. |
| `WithoutAutoStartSubscription()` | Off | Restores the default: the application starts the subscription itself; see [Manual subscription control](#manual-subscription-control). |
| `WithBatchSize(int)` | 1 | Must be greater than 0, otherwise `ArgumentOutOfRangeException`. Sets the maximum number of items fetched in each query. |
| `WithCollectionName(string)` | Generated from the payload type | Throws `ArgumentNullException` for `null` and `ArgumentException` for an empty or blank name. |
| `WithLockLeaseTime(TimeSpan)` | 5 minutes | Must be greater than zero, otherwise `ArgumentOutOfRangeException`. Determines when work abandoned by another subscriber becomes eligible for recovery and, without a retry backoff, when a failed item is retried. |
| `WithMaxRetries(int)` | Unlimited | Must be greater than 0, otherwise `ArgumentOutOfRangeException`. Sets the number of retries after the first delivery attempt. |
| `WithNoRetry()` | Off | Disables retries: the item gets exactly one delivery attempt. |
| `WithRetryBackoff(TimeSpan, TimeSpan)` | Off | Both delays must be greater than zero, otherwise `ArgumentOutOfRangeException`. Retries a failed item after an exponentially growing delay instead of after its lease; see [Retry backoff](#retry-backoff). |
| `WithRetentionPeriod(TimeSpan)` | 1 hour | Must be greater than zero, otherwise `ArgumentOutOfRangeException`. Retains successful items for MongoDB TTL cleanup. |
| `WithImmediateDelete()` | Off | Deletes successful items immediately instead of retaining them. |

A later call overrides an earlier one: `WithAutoStartSubscription()` and `WithoutAutoStartSubscription()` set the same switch, `WithMaxRetries(...)` and `WithNoRetry()` the same retry budget, and `WithRetentionPeriod(...)` and `WithImmediateDelete()` the same cleanup mode.

A configured `WithMaxRetries` value of `N` allows `N + 1` total delivery attempts before an item becomes terminal. A granted lock acquisition, not only a thrown handler exception, counts as a delivery attempt. `WithNoRetry()` allows exactly one attempt: the item becomes terminal only if that attempt fails or is abandoned, not merely by being acquired. A queue counts attempts like the transactional outbox's `WithMaxRetries`, but unlike the outbox it does not accept `0`: `WithMaxRetries(0)` throws `ArgumentOutOfRangeException`, and `WithNoRetry()` is the way to disable retries. In the outbox, `WithMaxRetries(0)` is valid and grants one attempt; see [Retries and Backoff](transactional-outbox.md#retries-and-backoff).

Terminal failed items are excluded from TTL cleanup so they remain available for dead-letter handling; see [Dead-lettered items](#dead-lettered-items).

## Retry backoff

Without a backoff, a failed item stays locked until its lease expires, and only then is it retried. The lease therefore has to
be longer than the slowest handler, but short enough for failed items to be retried soon. `WithRetryBackoff` separates the two:

```csharp
using Chaos.Mongo;

services.AddMongo("mongodb://localhost:27017", "myDatabase")
    .WithQueue<EmailMessage>(queue => queue
        .WithPayloadHandler<EmailMessageHandler>()
        .WithAutoStartSubscription()
        .WithLockLeaseTime(TimeSpan.FromMinutes(30))
        .WithMaxRetries(8)
        .WithRetryBackoff(
            initialDelay: TimeSpan.FromSeconds(5),
            maxDelay: TimeSpan.FromMinutes(5)));
```

When an attempt fails and another one is allowed, the item is unlocked and its `NextAttemptUtc` is set. It is not retried
before that time, and other items are processed in the meantime. The delay is `initialDelay × 2^(AttemptCount − 1)`, capped at
`maxDelay`: 5, 10, 20 seconds and so on in the example. An `initialDelay` above `maxDelay` results in a constant delay of
`maxDelay`. The outbox uses the same formula. A handler that throws, a handler that cannot be resolved and a payload that
cannot be deserialized all use the backoff. The retry budget is counted as without a backoff.

**The lease** should be chosen for the slowest handler only. A crash, or a handler that outlives its lease, is still recovered
only after the lease. A failed item also waits for its lease in two cases: when the update that schedules the retry isn't
applied, for example because the database cannot be reached, and when the time of the next attempt is beyond the range of
`DateTime`. An extremely long delay can therefore lead to an early retry.

**Timing:**

- `NextAttemptUtc` is stored in full milliseconds, rounded up.
- A due retry is found by polling. An idle subscription polls at least once per second, and a busy one gets to the item after
  its current batch. Delays below a second are therefore not exact.
- A due retry competes with other items in the order of the [prioritizer](#custom-payload-priority). The default prioritizer
  orders by `Id`, so a due retry is selected before available items with a higher `Id`.

**Rolling upgrades:** Enable the backoff only once every instance runs a version that supports it. An instance running 1.0
ignores `NextAttemptUtc` and retries a waiting item immediately, which can use up a finite retry budget within a short time.

**The index:** A subscription with a backoff also creates `IX_Queue_NextAttempt` when it starts; see
[Queue items, services and indexes](#queue-items-services-and-indexes). On an existing collection, the first start with a
backoff waits for the index build, which scans the whole collection. If you provision indexes separately, add the index before
you enable the backoff.

**Cost of a poll:** With a backoff, a poll first checks whether any item is available. If there is none, it reads only a few
index keys, however many items are waiting. If there is one, selecting the next batch can read all waiting items or all
available ones.

**Removing the backoff** doesn't release items that are already waiting. They are retried at their stored time, and later
failures wait for the lease again. Until the waiting items are retried, every poll can read all of them. The index stays,
because other instances may still use the backoff. Once no instance does, you can drop it by hand.

With `WithNoRetry()`, a backoff schedules no retries. An item that was already waiting becomes terminal at its stored time.

## Publish messages

Resolve the typed queue and publish a payload:

```csharp
using Chaos.Mongo.Queues;

public sealed class UserService(IMongoQueue<EmailMessage> emailQueue)
{
    public Task SendWelcomeEmailAsync(
        User user,
        CancellationToken cancellationToken = default)
    {
        return emailQueue.PublishAsync(
            new EmailMessage
            {
                To = user.Email,
                Subject = "Welcome!",
                Body = $"Welcome to our service, {user.Name}!"
            },
            cancellationToken);
    }
}
```

Publishing and processing are separate operations. Make handlers idempotent because an item can be processed again after a failure or expired lease; see [Make a handler idempotent](#make-a-handler-idempotent).

## Read the item ID and attempt number

Implement `IMongoQueueContextPayloadHandler<TPayload>` when the handler needs more than the payload. It has a single method
to implement, which also receives a `MongoQueueItemContext`:

```csharp
using Chaos.Mongo.Queues;

public sealed class EmailMessageHandler(
    IEmailService emailService,
    IAlertService alertService,
    ILogger<EmailMessageHandler> logger)
    : IMongoQueueContextPayloadHandler<EmailMessage>
{
    public async Task HandlePayloadAsync(
        EmailMessage payload,
        MongoQueueItemContext context,
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation(
            "Sending item {ItemId}, attempt {AttemptNumber}",
            context.ItemId,
            context.AttemptNumber);

        try
        {
            await emailService.SendAsync(payload.To, payload.Subject, payload.Body, cancellationToken);
        }
        catch (Exception) when (context.IsLastAttempt && !cancellationToken.IsCancellationRequested)
        {
            await alertService.NotifyAsync($"Email {context.ItemId} was not sent", cancellationToken);
            throw;
        }
    }
}
```

| Property | Value |
|---|---|
| `ItemId` | The ID of the queue item. It stays the same across all attempts. |
| `AttemptNumber` | The number of this attempt, starting at 1. |
| `IsLastAttempt` | Whether this is the last attempt that the retry budget of the processing subscription allows. Always `false` with unlimited retries. |
| `CreatedUtc` | When the item was created. |

Register the handler with the same `WithPayloadHandler` methods as any other; all [builder options](#builder-options) keep
their meaning. Handlers that need only the payload stay with `IMongoQueuePayloadHandler<TPayload>`.

`IMongoQueueContextPayloadHandler<TPayload>` derives from `IMongoQueuePayloadHandler<TPayload>` and supplies its method without
a context. Unless the handler implements that method itself, calling it throws `NotSupportedException`. This matters for a
wrapper, such as a logging decorator: if it implements only `IMongoQueuePayloadHandler<TPayload>` and wraps a handler that
needs the context, its items fail. Let the wrapper implement `IMongoQueueContextPayloadHandler<TPayload>` and pass the
context on.

Keep these points in mind:

- **The item ID identifies a queue item, not a business operation.** Publishing the same payload twice creates two items with
  different IDs. To detect that, put a business key into the payload.
- **The attempt number counts granted lock acquisitions, not handler calls.** A handler may never see attempt 1, for example
  when it could not be resolved on that attempt. [Requeueing](#dead-lettered-items) a dead-lettered item keeps its ID and
  restarts the number at 1, so attempt 1 doesn't prove that the item was never delivered before.
- **`IsLastAttempt` describes the budget of the subscription that processes the item.** If that attempt fails, no further one
  follows as long as all instances use the same budget and nobody requeues the item. If the lease expires or a shutdown
  interrupts the attempt before it is finished, an instance with a larger budget can still grant another one, for example
  during a rolling deployment that changes `WithMaxRetries`.
- **A handler may never see `IsLastAttempt` set.** The last attempt can be used up before the handler runs, or be cut off by a
  crash or a shutdown. A notification sent on the last attempt is therefore best effort. Keep monitoring
  [dead-lettered items](#dead-lettered-items).

## Make a handler idempotent

The item ID is a natural key to recognize a repeated delivery. When the handler changes data in the same MongoDB deployment,
insert a record for the item in the same transaction as these changes, and skip the work when the record already exists:

```csharp
using Chaos.Mongo;
using Chaos.Mongo.Queues;
using MongoDB.Bson;
using MongoDB.Driver;

public sealed class ProcessedQueueItem
{
    public ObjectId Id { get; init; }
    public DateTime ProcessedUtc { get; init; }
}

public sealed class PaymentReceivedHandler(IMongoHelper mongo)
    : IMongoQueueContextPayloadHandler<PaymentReceived>
{
    public Task HandlePayloadAsync(
        PaymentReceived payload,
        MongoQueueItemContext context,
        CancellationToken cancellationToken = default)
        => mongo.ExecuteInTransactionAsync(async (helper, session, token) =>
        {
            var processedItems = helper.GetCollection<ProcessedQueueItem>();
            if (await processedItems.Find(session, item => item.Id == context.ItemId).AnyAsync(token))
            {
                return; // An earlier attempt has already committed these changes.
            }

            await processedItems.InsertOneAsync(session, new ProcessedQueueItem
            {
                Id = context.ItemId,
                ProcessedUtc = DateTime.UtcNow
            }, cancellationToken: token);

            await helper.GetCollection<LedgerEntry>().InsertOneAsync(session, new LedgerEntry
            {
                Id = ObjectId.GenerateNewId(),
                Amount = payload.Amount
            }, cancellationToken: token);
        }, cancellationToken: cancellationToken);
}
```

- **The item ID must be unique among the records.** Use it as the record's `_id`, as above, or give it a unique index. After an
  expired lease, an earlier attempt can still be running while the next one starts, so both can find no record. Uniqueness
  lets only one of them commit. The other transaction is rolled back, and its retry finds the record. In a sharded cluster,
  leave the collection of the records unsharded: MongoDB doesn't enforce a unique `_id` across shards when another field is
  the shard key.
- **Every change must take part in the transaction.** Pass the `session` to each operation; see
  [Transactions](transactions.md#execute-in-a-transaction).
- **Transactions need a replica set or a sharded cluster**, although queues also run on a standalone server.
- **Keep the records for as long as an item can be delivered again.** That includes a later requeue of a dead-lettered item, so
  a TTL index that is too short brings the duplicates back.

A transaction doesn't cover effects outside the database, such as a call to a payment provider. If the receiver supports
idempotency keys, pass the item ID on as the key.

## Publishing within a lease

A handler runs while its queue item is locked for `WithLockLeaseTime(...)`, and work protected by an `IMongoLock` runs
within that lock's lease. `PublishAsync` takes no session: it inserts the new item immediately and on its own, so the
publish is not atomic with completing the current item, with releasing the lock, or with any other database write.

- **A publish can repeat.** When a handler publishes and then throws, its item is retried and the handler publishes
  again. When the handler runs past the lease, which is not renewed while it runs, another instance can acquire the
  same item and publish while the first one is still running; the late first instance then cannot complete the item.
  The same applies to work under an `IMongoLock` whose lease expires or whose renewal is refused.
- **A publish is never rolled back.** An item published before the handler fails, or before a surrounding
  transaction aborts, stays in the queue.

Design follow-up payloads for this: give each one an identifier derived from the work that produced it, such as the
source item's business key or its [ID](#read-the-item-id-and-attempt-number), and have its handler ignore an identifier
it has already processed. Publish as the last step of the handler, after the effects that the follow-up item relies on.
When the publish must be atomic with a database write, write a [transactional outbox](transactional-outbox.md) message
in the same transaction instead, and have its publisher publish to the queue.

## Manual subscription control

```csharp
using Chaos.Mongo.Queues;

public sealed class QueueManager(IMongoQueue<EmailMessage> queue)
{
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (!queue.IsRunning)
        {
            await queue.StartSubscriptionAsync(cancellationToken);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (queue.IsRunning)
        {
            await queue.StopSubscriptionAsync(cancellationToken);
        }
    }
}
```

## Custom payload priority

Implement and register `IMongoQueuePayloadPrioritizer` to change the order in which payloads are processed:

```csharp
using Chaos.Mongo.Queues;
using MongoDB.Driver;

public sealed class PriorityEmailMessage
{
    public string To { get; set; } = string.Empty;
    public int Priority { get; set; }
}

public sealed class EmailPriorityQueuePrioritizer : IMongoQueuePayloadPrioritizer
{
    public SortDefinition<MongoQueueItem<TPayload>> CreateSortDefinition<TPayload>()
        where TPayload : class
    {
        var sort = Builders<MongoQueueItem<TPayload>>.Sort;

        return typeof(TPayload) == typeof(PriorityEmailMessage)
            ? sort.Descending("Payload.Priority").Ascending(item => item.Id)
            : sort.Ascending(item => item.Id);
    }
}
```

Register it before or after `AddMongo`:

```csharp
using Chaos.Mongo.Queues;

services.AddSingleton<IMongoQueuePayloadPrioritizer, EmailPriorityQueuePrioritizer>();
```

The prioritizer is shared by registered queues, so provide a deterministic fallback for payload types that do not need custom ordering.

## Recovery and retention

- Every granted lock acquisition counts as a delivery attempt — including a lease-expiry reclaim after a crash, a
  DI resolution failure, or a payload that can never deserialize — not only a thrown handler exception. The
  `AttemptCount` on `MongoQueueItem` reflects this: an item that succeeds on its very first acquisition has
  `AttemptCount == 1`.
- The acquisition itself atomically decides, from the item's own pre-update attempt count, whether to grant a new
  attempt or terminalize the item directly: a new attempt is granted, and counted, whenever the existing attempt
  count is still `<= MaxRetries`. A process crash leaves a lock that becomes recoverable after the configured
  lease expires; that reclaim is granted and counted the same way, as long as the existing count still allows it.
  Once the existing attempt count already exceeds `MaxRetries`, the next acquisition — whether a fresh attempt or
  a lease-expiry reclaim — transitions the item directly to terminal instead, without granting it a lock or
  incrementing the count further. For example, with `WithMaxRetries(1)`: the first acquisition grants attempt 1
  (existing count `0 <= 1`); if the handler fails and the failure is resolved — a thrown exception, a DI
  resolution failure, or a poison-payload read failure — a second acquisition grants attempt 2 (existing count
  `1 <= 1`). If that second attempt's failure is also resolved, the item terminalizes immediately at that point
  (`AttemptCount == 2`); no further acquisition is needed or possible. Only an attempt that is abandoned instead
  of resolved — the process crashes or the handler hangs past the lease — leaves the item locked until the lease
  expires; the next reclaim then finds the existing count `2 > 1` and transitions the item straight to terminal.
- After a resolved failure with attempts left, the item is retried when its lease expires, or after the delay of a
  configured [retry backoff](#retry-backoff).
- Successful items are retained for one hour by default and removed by a TTL index on `ClosedUtc`.
- When a failure is handled, its exception message is stored in the item's `Error`, whether the item is retried or
  becomes terminal. The message describes the last failure, not the current state: it stays on an item that succeeds
  after a retry. The write that stores it before a retry is best effort. `Error` can therefore hold an earlier message,
  or be `null`, for example when every attempt was abandoned by a crash.
- Terminal items stay in the collection until you requeue or delete them; see
  [Dead-lettered items](#dead-lettered-items).
- For when `chaos.mongo.queue.lock.recovered` is recorded, see the [Diagnostics](#diagnostics) table.
- An idle subscription waits at most `min(LockLeaseTime, 1 second)` before it polls for available items again, on
  every deployment, so a lease above one second does not slow polling. On a replica set or sharded cluster,
  change-stream notifications only wake it earlier. Handler and database time come on top of that wait, and an
  error in the processing loop adds a separate 2-second wait before the next poll.
- Change-stream notifications require a replica set or sharded cluster. On a standalone server, the subscription
  logs one clear message identifying that cause and relies on polling alone for the lifetime of that subscription;
  it does not get real-time notification of newly published items. Any other change-stream failure retries with
  increasing backoff instead of failing the queue.

`IMongoQueue<TPayload>.IsRunning`, `StartSubscriptionAsync` and `StopSubscriptionAsync` control the queue's
subscription, which manages the change-stream monitor and processing loop. The subscription itself is internal to
the library; application code does not create or replace it. The token of `StopSubscriptionAsync` is a shutdown
timeout: when it expires while a handler that ignores cancellation is still running, and the stop has acquired the
queue's internal semaphore, the call returns without error (a token that is already canceled, or that expires while
the stop still waits behind another stop or start, makes that wait throw as before), the subscription keeps shutting
down in the background, and a later `StartSubscriptionAsync` waits for that shutdown
(bounded by its own token) before it creates a new subscription.

## Dead-lettered items

An item whose attempts are exhausted is terminal, or dead-lettered. It stays in the queue's collection, is never retried on
its own and never expires. `WithQueue` registers `IMongoQueueDeadLetters<TPayload>` to work with these items:

```csharp
using Chaos.Mongo.Queues;

public sealed class EmailDeadLetterService(IMongoQueueDeadLetters<EmailMessage> deadLetters)
{
    public async Task RequeueTimeoutsAsync(CancellationToken cancellationToken = default)
    {
        const int pageSize = 100;
        IReadOnlyList<MongoQueueItem> page = [];

        do
        {
            page = await deadLetters.ListAsync(page.LastOrDefault()?.Id, pageSize, cancellationToken);

            foreach (var item in page.Where(item => item.Error?.Contains("timeout") == true))
            {
                await deadLetters.RequeueAsync(item.Id, cancellationToken);
            }
        } while (page.Count == pageSize);
    }
}
```

| Member | Effect |
|---|---|
| `ListAsync(afterId, limit)` | Returns one page, ordered by `Id`, without reading the payloads. Pass the last `Id` of a page to get the next one. |
| `CountAsync()` | Counts the dead-lettered items. |
| `GetAsync(id)` | Reads one item with its typed payload, or `null` if it isn't dead-lettered. If the payload cannot be deserialized, the driver's exception propagates. |
| `RequeueAsync(id)`, `RequeueAllAsync()` | Make items available again with their full retry budget: `AttemptCount` starts at `0`, and `Error` and `NextAttemptUtc` are cleared. |
| `DeleteAsync(id)`, `DeleteAllAsync()` | Delete items. |

The non-generic `IMongoQueueDeadLetters` has every member except `GetAsync`. Resolve `IEnumerable<IMongoQueueDeadLetters>`
to work with all queues of an application, and tell them apart by their `QueueDefinition`.

Keep these points in mind:

- `RequeueAsync` and `DeleteAsync` return `false` and change nothing when the item doesn't exist or isn't dead-lettered at
  that moment, for example because someone else has just requeued it. An item that was requeued and has exhausted its
  attempts again is dead-lettered again under the same `Id`.
- `RequeueAllAsync` and `DeleteAllAsync` affect every item that is dead-lettered when the operation reaches it, including
  items you haven't listed. An item that becomes dead-lettered while you read pages can be missing from the listing if its
  `Id` precedes the current page. Each item changes atomically, the operation as a whole doesn't; it can be repeated after
  an interruption.
- A requeue repeats the delivery. The handler must tolerate that an earlier attempt already did part of the work.
- A requeued item keeps its `Id` and `CreatedUtc`. With the default prioritizer it is therefore selected before newer items,
  so requeueing a large backlog can delay new work. `chaos.mongo.queue.processing.queue_age` includes the time the item was
  dead-lettered, and requeueing old items can trigger alerts on it.
- The service works without a running subscription, but only a running subscription processes requeued items. An idle one
  finds them within about a second.
- The service creates no indexes. Listing and counting use `IX_Queue_Processing`, which exists once a subscription of the
  queue has started; without it, they scan the collection.
- Requeueing and deleting are logged at information level, but recorded in no metric. They need an acknowledged write
  concern and throw `InvalidOperationException` without one.
- A dead-lettered item keeps the exception message unchanged in `Error` until the item is requeued or deleted. Don't put
  secrets or personal data into exception messages.

## Queue items, services and indexes

Each queue item is stored as a `MongoQueueItem<TPayload>` document, which derives from the non-generic `MongoQueueItem`. The library writes these documents; application code can read them from the collection named by `IMongoQueue<TPayload>.QueueDefinition.CollectionName`:

- `MongoQueueItem` holds the processing state: `Id` (an `ObjectId`), `CreatedUtc`, `AttemptCount`, `IsLocked` and `LockedUtc`, `DeferredUtc` (set when a failed item stays locked and is retried after its lease), `NextAttemptUtc` (set when a [retry backoff](#retry-backoff) scheduled the next attempt; the next acquisition clears it), `Error` (the message of the last handled failure), `IsClosed` and `ClosedUtc`, and `IsTerminal`.
- `MongoQueueItem<TPayload>` adds `Payload` and `PayloadType`, the full name of the payload type.

To work with terminal items, use [`IMongoQueueDeadLetters<TPayload>`](#dead-lettered-items). It lists them as the non-generic `MongoQueueItem`, so it also covers items whose payload cannot be deserialized.

Two services shape the queues and can be replaced:

- `MongoQueueCollectionNameGenerator` is the default `IMongoQueueCollectionNameGenerator`. It produces `_Queue.<hash>.<Name>`, where `<hash>` is a hexadecimal hash of the payload type's full name and `<Name>` is the type's name. For a closed generic payload type, the hash covers a name that includes the type arguments but no assembly identity, so updating the assembly of a type argument does not change the collection name. Because the name follows the payload type, pin it with `WithCollectionName(...)`; see [Collection names](configuration.md#collection-names).
- `MongoQueuePayloadPrioritizer` is the default `IMongoQueuePayloadPrioritizer`. It orders items by `Id` ascending, which is roughly the order in which they were published. See [Custom payload priority](#custom-payload-priority).

Both are registered with `TryAddSingleton`, so an application can register its own implementation before `AddMongo`, or after it with `AddSingleton`.

The subscription manages these indexes on the queue collection:

| Index | Keys | Exists |
|---|---|---|
| `IX_Queue_Processing` | `{ IsClosed: 1, IsLocked: 1, LockedUtc: 1, IsTerminal: 1, _id: 1 }` | Always |
| `IX_Queue_NextAttempt` | `{ IsClosed: 1, IsLocked: 1, NextAttemptUtc: 1, _id: 1 }` | Created with a [retry backoff](#retry-backoff), never dropped |
| `IX_Queue_ClosedUtc_TTL` | `{ ClosedUtc: 1 }`, expiring after the retention period, with a partial filter for closed, non-terminal items | While a retention period is set; `WithImmediateDelete()` drops it |

The subscription creates or updates these indexes when it starts, not through a configurator. `RunConfiguratorsOnStartup` and `IMongoConfiguratorRunner` therefore do not create them, and an application that only publishes to a queue never starts a subscription that would.

## Diagnostics

Queues emit structured logs for lock recovery, retry and terminal transitions, cleanup mode, and successful processing.

Runtime metrics use the meter `Chaos.Mongo.Queues` (`MongoQueueMetrics.MeterName`). Instrument and tag names are available as constants through `MongoQueueMetrics.Instruments` and `MongoQueueMetrics.Tags`. Every instrument carries the tags `queue.collection` and `queue.payload_type`; some add one more:

| Tag | Constant | Value |
|---|---|---|
| `queue.collection` | `MongoQueueMetrics.Tags.QueueCollection` | The queue's collection name. |
| `queue.payload_type` | `MongoQueueMetrics.Tags.PayloadType` | The full name of the payload type. |
| `queue.cleanup_mode` | `MongoQueueMetrics.Tags.CleanupMode` | `ttl-retention` while a retention period is set, `immediate-delete` with `WithImmediateDelete()`. |
| `queue.result` | `MongoQueueMetrics.Tags.Result` | `retry` or `terminal`. |

The instruments are:

| Instrument | Type | Additional tags | Measures |
|---|---|---|---|
| `chaos.mongo.queue.lock.recovered` | Counter | None | Acquisitions that recovered an expired or malformed lock, granted another attempt and found no deferred-retry marker. Usually the previous attempt was abandoned (a crash, or a handler that outlived its lease); a failed follow-up write of an attempt also leads to an increment if a later acquisition grants another attempt: the deferred-retry marker of a handled failure, the update that schedules a retry with a [backoff](#retry-backoff) if it isn't applied, the completion of a successful handler (which can then run again), or the lock release after a shutdown-caused cancellation. With no attempt left, that acquisition marks the item terminal instead. A retry that the backoff scheduled is not counted. |
| `chaos.mongo.queue.lock.recovery_age` | Histogram (s) | None | Age of the recovered lock, measured from `LockedUtc`, or from `CreatedUtc` when `LockedUtc` is missing. Recorded with every `chaos.mongo.queue.lock.recovered` increment. |
| `chaos.mongo.queue.processing.duration` | Histogram (s) | `queue.cleanup_mode` | Time from the start of the successful attempt's lock acquisition until its item was closed or deleted. Recorded only for successful items. |
| `chaos.mongo.queue.processing.failed` | Counter | `queue.result` | Failed processing. `retry`: a granted attempt failed in the handler, while resolving the handler or while reading the payload, and attempts remain. `terminal`: the item was marked terminal, either after its last allowed attempt failed or when a lock acquisition found its attempts exhausted; the latter records no lock recovery. An item that was requeued and becomes terminal again is counted again. |
| `chaos.mongo.queue.processing.queue_age` | Histogram (s) | `queue.cleanup_mode` | Time from the item's creation to the lock acquisition of its successful attempt. Recorded only for successful items, so it does not cover waiting, failed or terminal items. For a requeued item, it includes the time the item was dead-lettered. |
| `chaos.mongo.queue.processing.succeeded` | Counter | `queue.cleanup_mode` | Items whose handler succeeded and that were then closed for retention or deleted. Not recorded when that completion write fails or the lock has changed hands. |
| `chaos.mongo.queue.published` | Counter | None | Items inserted by `PublishAsync`. |

## Recommendations

- [Make handlers idempotent](#make-a-handler-idempotent) to tolerate at-least-once processing.
- Select a lease that covers normal handler execution while permitting timely recovery.
- Configure a [retry backoff](#retry-backoff) when failed items should be retried sooner than after the lease, or less and
  less often while a dependency is down.
- Use retry limits to prevent poison messages from cycling indefinitely.
- Monitor queue age, failures, terminal items, and lock recovery.
- Decide who reviews [dead-lettered items](#dead-lettered-items), and requeue or delete them.
- Use separate queues when workloads require distinct capacity or priority policies.

## Related documentation

- [Configuration](configuration.md)
- [Transactional Outbox](transactional-outbox.md)
- [Testing](testing.md)
- [Production Checklist](production-checklist.md)
