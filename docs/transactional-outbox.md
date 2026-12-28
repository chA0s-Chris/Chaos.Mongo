# Transactional Outbox

Transactional outbox support for MongoDB, built on top of `Chaos.Mongo`.

## Table of Contents

- [Installation](#installation)
- [Overview](#overview)
- [Quick Start](#quick-start)
- [Core Concepts](#core-concepts)
  - [IOutbox](#ioutbox)
  - [IOutboxPublisher](#ioutboxpublisher)
  - [OutboxMessage](#outboxmessage)
  - [IOutboxProcessor](#ioutboxprocessor)
- [Configuration](#configuration)
  - [Registering the Outbox](#registering-the-outbox)
  - [Managed Indexes](#managed-indexes)
  - [Publisher Factories](#publisher-factories)
  - [Multiple Typed Outboxes](#multiple-typed-outboxes)
  - [Builder Options](#builder-options)
  - [Processing Filter](#processing-filter)
  - [Processor Startup](#processor-startup)
- [Writing Messages](#writing-messages)
  - [Transaction Requirement](#transaction-requirement)
  - [Adding Several Messages](#adding-several-messages)
  - [Message Type Registration](#message-type-registration)
  - [Correlation IDs](#correlation-ids)
- [Processing Behavior](#processing-behavior)
  - [Delivery Semantics](#delivery-semantics)
  - [Retries and Backoff](#retries-and-backoff)
  - [Locking and Stale Lock Recovery](#locking-and-stale-lock-recovery)
  - [Publishing Within the Lock Lease](#publishing-within-the-lock-lease)
  - [Ordering](#ordering)
  - [Failed Messages](#failed-messages)
  - [Retention and Cleanup](#retention-and-cleanup)
- [Metrics](#metrics)
  - [Suggested Alerts](#suggested-alerts)
- [Event Store Integration](#event-store-integration)
- [Best Practices](#best-practices)
- [Related Documentation](#related-documentation)

## Installation

```bash
dotnet add package Chaos.Mongo.Outbox
```

## Overview

`Chaos.Mongo.Outbox` implements the transactional outbox pattern for MongoDB:

- **Atomic persistence**: outbox messages are inserted in the same MongoDB transaction as the business write
- **At-least-once delivery while attempts remain**: a background processor publishes pending messages to an external
  system, possibly more than once; a finite retry budget can run out before the publisher runs (see
  [Delivery Semantics](#delivery-semantics) and [Retries and Backoff](#retries-and-backoff))
- **Typed payloads**: payloads are stored as `BsonDocument` but written and read as typed .NET classes
- **Durable retries**: the attempt count and next-attempt scheduling are stored in MongoDB
- **Crash recovery**: stale message locks can be reclaimed by another processor instance
- **Optional cleanup**: processed and failed messages can be removed automatically via TTL indexes

MongoDB transaction support is required. The outbox is intended for replica set or sharded deployments where multi-document transactions are available.

Persisting a message and delivering a message are separate concerns:
`IOutbox` writes the message atomically within your MongoDB transaction, while `IOutboxProcessor` publishes pending
messages. Messages are delivered only while the processor runs; see [Processor Startup](#processor-startup).

## Quick Start

### 1. Define Message Payloads

```csharp
public class OrderPlacedMessage
{
    public string CustomerName { get; set; } = string.Empty;
    public string OrderId { get; set; } = string.Empty;
    public decimal TotalAmount { get; set; }
}
```

### 2. Implement a Publisher

```csharp
using Chaos.Mongo.Outbox;

public class NotificationsPublisher : IOutboxPublisher
{
    public Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken = default)
    {
        var payload = message.DeserializePayload<OrderPlacedMessage>();

        return PublishToBrokerAsync(
            topic: message.Type,
            body: payload,
            correlationId: message.CorrelationId,
            cancellationToken);
    }

    private static Task PublishToBrokerAsync(
        string topic,
        OrderPlacedMessage body,
        string? correlationId,
        CancellationToken cancellationToken) => Task.CompletedTask;
}
```

### 3. Register the Outbox

```csharp
using Chaos.Mongo;
using Chaos.Mongo.Outbox;

services.AddMongo("mongodb://localhost:27017", "myDatabase")
    .WithOutbox(o => o
        .WithPublisher<NotificationsPublisher>()
        .WithMessage<OrderPlacedMessage>("OrderPlaced")
        .WithMaxRetries(5)
        .WithPollingInterval(TimeSpan.FromSeconds(5))
        .WithAutoStartProcessor());
```

### 4. Write Data and Outbox Messages in One Transaction

```csharp
using Chaos.Mongo;
using Chaos.Mongo.Outbox;

public class OrderService
{
    private readonly IMongoHelper _mongo;
    private readonly IOutbox _outbox;

    public OrderService(IMongoHelper mongo, IOutbox outbox)
    {
        _mongo = mongo;
        _outbox = outbox;
    }

    public async Task CreateOrderAsync(Order order)
    {
        await _mongo.ExecuteInTransactionAsync(async (helper, session, cancellationToken) =>
        {
            var orders = helper.GetCollection<Order>();
            await orders.InsertOneAsync(session, order, cancellationToken: cancellationToken);

            await _outbox.AddMessageAsync(
                session,
                new OrderPlacedMessage
                {
                    OrderId = order.Id.ToString(),
                    CustomerName = order.CustomerName,
                    TotalAmount = order.TotalAmount
                },
                correlationId: order.Id.ToString(),
                cancellationToken: cancellationToken);
        });
    }
}
```

If the transaction commits, both the order and the outbox message are persisted. If the transaction aborts, neither is persisted.

## Core Concepts

### IOutbox

`IOutbox` is the write-side API:

```csharp
public interface IOutbox
{
    Task AddMessageAsync<TPayload>(
        IClientSessionHandle session,
        TPayload payload,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
        where TPayload : class;

    // Has a default implementation that calls AddMessageAsync for each payload.
    Task AddMessagesAsync<TPayload>(
        IClientSessionHandle session,
        IEnumerable<TPayload> payloads,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
        where TPayload : class;
}
```

- `AddMessageAsync` inserts a message into the outbox collection through the given session
- `AddMessagesAsync` inserts several messages of one payload type in one operation; see
  [Adding Several Messages](#adding-several-messages)
- The session must have an active transaction; see [Transaction Requirement](#transaction-requirement) for the
  exceptions both methods throw
- `TPayload` must be registered via `WithMessage<TPayload>()`
- `TPayload` is a class or record that the MongoDB driver serializes as a document; a parameterless constructor is
  not required, so positional records work
- `correlationId` is optional and stored with the message, or with every message of the call, for tracing

### IOutboxPublisher

`IOutboxPublisher` is the delivery abstraction you implement for your broker, queue, API, or webhook target:

```csharp
public interface IOutboxPublisher
{
    Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken = default);
}
```

- Throw an exception to signal a failed publish attempt. The processor records the failure and either schedules
  another attempt or marks the message `Failed`; see [Retries and Backoff](#retries-and-backoff). An
  `OperationCanceledException` thrown once the processor's token is canceled, by a stop or by canceling the token
  passed to `StartAsync`, is not recorded as a failure; see [Processor Startup](#processor-startup)
- The publisher receives the full `OutboxMessage`, including `Type`, `CorrelationId`, and raw `Payload`
- How long a publisher instance lives is described under [Publisher Factories](#publisher-factories)

### OutboxMessage

`OutboxMessage` is the MongoDB document stored in the outbox collection.

| Property | Description |
|----------|-------------|
| `Id` | MongoDB `ObjectId` used as a tie-breaker after `NextAttemptUtc` and `LockedUtc` when selecting eligible messages |
| `Type` | Message discriminator registered via `WithMessage<TPayload>()` |
| `Payload` | Raw `BsonDocument` payload |
| `CorrelationId` | Optional correlation identifier |
| `CreatedUtc` | Time the message was inserted |
| `State` | `Pending`, `Processed`, or `Failed` |
| `ProcessedUtc` | When the message was successfully published |
| `FailedUtc` | When the message permanently failed |
| `AttemptCount` | Number of times this message has been granted a processing attempt by a claim, not the number of failures; a message that succeeds on its first claim has `AttemptCount == 1`. See [Retries and Backoff](#retries-and-backoff) |
| `NextAttemptUtc` | When the message becomes eligible for retry |
| `Error` | Exception message of the last failed attempt, stored unchanged. It can be `null` on a `Failed` message, for example when every attempt was abandoned by a crash |
| `IsLocked` | Indicates whether a processor currently owns the message |
| `LockedUtc` | When the current lock was acquired |
| `LockId` | Ownership token used to prevent stale processors from overwriting newer results |

The outbox creates the messages it stores. To build one in a unit test of your publisher, use
`OutboxMessage.Create(...)`; see [Testing](testing.md#testing-an-outbox-publisher). For tests of code that manages
[failed messages](#failed-messages), use `OutboxMessage.CreateFailed(...)`.

For typed access to the payload:

```csharp
var payload = message.DeserializePayload<OrderPlacedMessage>();
```

### IOutboxProcessor

`IOutboxProcessor` controls the background processor lifecycle:

```csharp
public interface IOutboxProcessor
{
    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
}
```

`StartAsync` begins polling for eligible messages and `StopAsync` stops polling. How processors are started,
initialized and stopped, automatically or manually, is described under [Processor Startup](#processor-startup).

## Configuration

The snippets in this section call `WithOutbox` on `mongoBuilder`, the `MongoBuilder` that `AddMongo` returns. A
snippet that registers the default outbox replaces the `WithOutbox` call in
[Register the Outbox](#3-register-the-outbox) rather than adding to it: registering the same outbox twice throws
`InvalidOperationException`. Each snippet shows only the options its section is about; when it replaces that call,
keep the call's other options, such as `WithMaxRetries(5)`. Typed outboxes are registered alongside the default one.

### Registering the Outbox

`WithOutbox(...)` registers the default outbox:

- `IOutbox`, `IOutboxProcessor` and `IOutboxFailedMessages` (see [Failed Messages](#failed-messages)) as singletons
- your `IOutboxPublisher` implementation or factory as `IOutboxPublisher`, with the lifetime described under
  [Publisher Factories](#publisher-factories)
- an `IMongoConfigurator` that ensures the outbox's [managed indexes](#managed-indexes). Because it is an ordinary
  configurator, `MongoOptions.RunConfiguratorsOnStartup` and `IMongoConfiguratorRunner` create the outbox indexes
  along with every other configurator's work
- `IOutboxConfiguratorRunner`, shared by all outboxes, which runs only the outbox configurators
- a hosted service when `WithAutoStartProcessor()` is enabled; see [Processor Startup](#processor-startup)

`WithOutbox<TOutbox>(...)` registers an additional, independent outbox; see
[Multiple Typed Outboxes](#multiple-typed-outboxes).

Both methods validate the configuration immediately. They throw `ArgumentNullException` when the builder or the
configure delegate is null, and `InvalidOperationException` when no publisher or no message type is configured, when
two payload types share a discriminator, when the outbox is already registered, or when another outbox already uses
the same collection name. The builder methods themselves reject invalid values; see [Builder Options](#builder-options).

### Managed Indexes

The outbox's configurator ensures these indexes on its collection:

| Index | Keys | Partial filter | Exists when |
|---|---|---|---|
| `IX_Outbox_Polling` | `{ NextAttemptUtc: 1, LockedUtc: 1, _id: 1 }` | `State` is `Pending` | Always |
| `IX_Outbox_Failed` | `{ State: 1, _id: 1 }` | `State` is `Failed` | Always; it serves [`IOutboxFailedMessages`](#failed-messages) |
| `IX_Outbox_ProcessedUtc_TTL` | `{ ProcessedUtc: 1 }`, expiring after the retention period | `State` is `Processed` and `ProcessedUtc` exists as a date | A retention period is set with `WithRetentionPeriod(...)` |
| `IX_Outbox_FailedUtc_TTL` | `{ FailedUtc: 1 }`, expiring after the retention period | `State` is `Failed` and `FailedUtc` exists as a date | A retention period is set and `WithExpireFailedMessages()` is called |

The configurator drops a TTL index that the configuration no longer asks for, so removing the retention period or
`WithExpireFailedMessages()` also removes the matching index. When the configurator runs is described under
[Processor Startup](#processor-startup).

**Upgrading an existing outbox:** version 1.0 did not create `IX_Outbox_Failed`. An existing collection gets it the next
time the configurator runs. That first run waits for the index build, which scans the whole collection, and an
auto-started processor begins only afterwards.

If you provision indexes separately from the application, add this index with exactly this definition. By default, the
driver stores `State` as a number, and `Failed` is `2`; a filter on the string `"Failed"` matches no messages:

```javascript
db.getCollection("<outbox collection>").createIndex(
  { State: 1, _id: 1 },
  { name: "IX_Outbox_Failed", partialFilterExpression: { State: 2 } });
```

As with every managed index, the configurator replaces an index that has this name but a different definition, and an
index that has this definition but a different name; see
[Resolving a Conflicting Index](index-management.md#resolving-a-conflicting-index).

### Publisher Factories

A publisher is registered either by type, with `WithPublisher<TPublisher>()` or
`WithPublisher<TPublisher>(ServiceLifetime)`, or by factory. Use the factory overload of `WithPublisher` when the
publisher needs services or values from the container that a type registration cannot supply:

```csharp
mongoBuilder.WithOutbox(o => o
    .WithMessage<OrderPlacedMessage>("OrderPlaced")
    .WithPublisher(
        sp => new BrokerPublisher(
            sp.GetRequiredService<IBrokerClient>(),
            sp.GetRequiredService<IOptions<BrokerOptions>>().Value.Topic),
        ServiceLifetime.Scoped)
    .WithAutoStartProcessor());
```

The processor resolves its outbox's publisher once per nonempty batch, in a fresh DI scope. The lifetime defaults to
transient for both forms and decides how long an instance lives:

- **Transient** and **scoped** publishers are created for the batch from the per-batch scope, so they and their
  scoped dependencies live for that batch.
- A **singleton** publisher lives for the lifetime of the service provider and must not depend on scoped services.

A factory runs lazily when the processor resolves the publisher, not when `WithOutbox` is called, so the configure
delegate and its registration checks still run eagerly. Transient and scoped factories receive the per-batch scope's
provider; a singleton factory runs once with the root provider. A factory that returns `null` causes publisher
resolution to fail with an `InvalidOperationException` that names the outbox.

A type and a factory replace each other: the last `WithPublisher` call wins. Every outbox, default or typed, has its
own publisher registration, so reusing one implementation type for two outboxes creates separate registrations and
separate singleton instances.

### Multiple Typed Outboxes

Use marker types to register independent destinations. A marker supplies identity only; it is never instantiated
and needs no public constructor.

```csharp
mongoBuilder
    .WithOutbox<NotificationsOutbox>(o => o
        .WithCollectionName("NotificationOutbox")
        .WithMessage<OrderPlacedMessage>("OrderNotification")
        .WithPublisher<NotificationsPublisher>(ServiceLifetime.Scoped)
        .WithAutoStartProcessor())
    .WithOutbox<AuditOutbox>(o => o
        .WithCollectionName("AuditOutbox")
        .WithMessage<OrderPlacedMessage>("OrderAudit")
        .WithPublisher<AuditPublisher>(ServiceLifetime.Singleton));

public sealed class NotificationsOutbox { }
public sealed class AuditOutbox { }
```

`WithOutbox<TOutbox>` registers the same kinds of services as [`WithOutbox`](#registering-the-outbox), with these
differences:

- The writer, the processor and the service for failed messages are `IOutbox<TOutbox>`, `IOutboxProcessor<TOutbox>` and
  `IOutboxFailedMessages<TOutbox>`, all singletons; the closed generic type selects the destination. Typed registrations
  do not register `IOutbox`, `IOutboxProcessor` or `IOutboxFailedMessages`.
- The publisher is a keyed service whose key belongs to this registration, so only this destination's processor
  uses it. The unkeyed `IOutboxPublisher` is the default outbox's publisher.
- The outbox's configurator joins the shared `IOutboxConfiguratorRunner`. For automatic startup, see
  [Processor Startup](#processor-startup).

Resolve `IOutbox<NotificationsOutbox>` and `IOutbox<AuditOutbox>` through constructor injection or the service
provider. Each destination owns its collection, message registry, publisher, processor, batch size, polling
interval, lock lease time, processing filter, retry policy, and retention indexes. Sharing a payload type is
supported; its discriminator can differ between destinations without changing the stored payload format.
`AddMessageAsync` and `AddMessagesAsync` check the payload type against the destination's own registry.

The default outbox registered with `WithOutbox(...)` can coexist with typed registrations. Registering the same
marker twice, or the default outbox twice, fails, even across different `MongoBuilder` instances sharing one
service collection. Collection names must be distinct across all outboxes in the shared database, including the
default outbox; comparison is ordinal and case-sensitive. Every builder defaults to `"Outbox"`, so select explicit
collection names when configuring multiple destinations. Errors identify the conflicting outboxes and collection.

All outboxes use the `IMongoHelper` database; there are no per-outbox connections or databases. To enqueue to
several destinations atomically, pass the session of one transaction, such as the one in the
[Quick Start example](#4-write-data-and-outbox-messages-in-one-transaction), to each writer. Both writes share that
transaction, so they commit or roll back together with your business writes:

```csharp
await notifications.AddMessageAsync(session, orderPlaced, cancellationToken: cancellationToken);
await audit.AddMessageAsync(session, orderPlaced, cancellationToken: cancellationToken);
```

Here `notifications` is the `IOutbox<NotificationsOutbox>` and `audit` the `IOutbox<AuditOutbox>`. After the commit,
each processor publishes independently, as described under [Delivery Semantics](#delivery-semantics), with no
cross-outbox ordering guarantee. A slow or failing publisher does not occupy another destination's processor.
Starting each destination's processor is covered under [Processor Startup](#processor-startup).

### Builder Options

| Option | Default | Description |
|--------|---------|-------------|
| `WithPublisher<TPublisher>()` | Required¹ | Registers the publisher implementation; default lifetime is transient and an overload accepts `ServiceLifetime` (see [Publisher Factories](#publisher-factories)) |
| `WithPublisher(Func<IServiceProvider, IOutboxPublisher>, ServiceLifetime)` | Required¹ | Registers a publisher factory; lifetime defaults to transient (see [Publisher Factories](#publisher-factories)) |
| `WithMessage<TPayload>(string? discriminator = null)` | Required | Registers a payload type; discriminator defaults to the class name and must not be empty or whitespace |
| `WithCollectionName(string)` | `"Outbox"` | Sets the outbox collection name; must not be null, empty or whitespace |
| `WithMaxRetries(int)` | Unlimited | Retries allowed after the first attempt; `0` is valid, negative values throw. See [Retries and Backoff](#retries-and-backoff) |
| `WithRetryBackoff(TimeSpan initialDelay, TimeSpan maxDelay)` | `5s`, `5m` | Configures exponential retry backoff; both values must be positive (see [Retries and Backoff](#retries-and-backoff)) |
| `WithBatchSize(int)` | `100` | Maximum eligible messages fetched per polling batch; must be positive |
| `WithPollingInterval(TimeSpan)` | `5s` | Delay between polls when the batch is not full; must be positive |
| `WithProcessingFilter(FilterDefinition<OutboxMessage>)` | None | Adds a MongoDB constraint to message selection and atomic claiming |
| `WithLockLeaseTime(TimeSpan)` | `5m` | When a locked message becomes reclaimable; must be positive |
| `WithRetentionPeriod(TimeSpan)` | Disabled | Creates a TTL index for processed messages, and for failed messages too if `WithExpireFailedMessages()` is also configured; must be positive |
| `WithExpireFailedMessages()` | Disabled | Includes `Failed` messages in the TTL cleanup configured by `WithRetentionPeriod(...)`; without it, `Failed` messages are retained indefinitely |
| `WithAutoStartProcessor()` | Disabled | Starts the processor automatically via a hosted service (see [Processor Startup](#processor-startup)) |

¹ One of the two `WithPublisher` forms is required. Calling either one replaces any earlier publisher configuration.

Values that must be positive, and a negative `WithMaxRetries` value, throw `ArgumentOutOfRangeException`. A null or
blank collection name and a blank discriminator throw `ArgumentException` (`ArgumentNullException` for null), and so
does a null processing filter or publisher factory.

### Processing Filter

Workers sharing an outbox can restrict which messages they process:

```csharp
mongoBuilder.WithOutbox(o => o
    .WithPublisher<NotificationsPublisher>()
    .WithMessage<OrderPlacedMessage>("OrderPlaced")
    .WithMessage<OrderCancelledMessage>("OrderCancelled")
    .WithProcessingFilter(Builders<OutboxMessage>.Filter.In(
        message => message.Type, new[] { "OrderPlaced" }))
    .WithAutoStartProcessor());
```

The optional filter configured through `WithProcessingFilter` is ANDed with the existing
pending-state, retry-schedule, and lock predicates. MongoDB applies it before the batch is
sorted and limited, then rechecks it when atomically claiming each selected message.
Excluded messages consume no batch slots or retries and retain their state, retry schedule,
and lock fields. They can be delivered later by a processor whose filter includes them.

Configure the filter at startup through `WithProcessingFilter`. Runtime policy refresh is
not supported, and the filter and its captured values must not be mutated after
configuration. Repeated builder calls replace the previous filter; passing null to the
builder throws. Omitting the call preserves normal eligibility.

`WithMessage<TPayload>()` registers write-side discriminators and BSON serialization;
it does not restrict processor selection. `IOutboxPublisher` still handles delivery and
routing for claimed messages. It cannot defer an excluded message: how a claimed message's attempts count is
described under [Retries and Backoff](#retries-and-backoff).
The processing filter is not reapplied to completion, failure, or cancellation cleanup:
an owned claim can be finalized even if claiming changes a field used by the filter.

Built-in indexes stay unchanged. The discriminator filter above is not covered by
`IX_Outbox_Polling` (see [Managed Indexes](#managed-indexes)).
Applications with a large excluded pending backlog may add their own index for their
filter and query workload. Server-side exclusion prevents batch starvation but does not
guarantee an inexpensive scan.

### Processor Startup

A processor delivers messages only while it runs. Until it runs, committed messages stay `Pending` in the
collection; the outbox guarantees atomic persistence on write, and a running processor is what provides delivery.

**Automatic startup.** With `WithAutoStartProcessor()`, one hosted service, shared by every auto-started outbox,
initializes each of these outboxes during host startup by running its configurator, which ensures the
[managed indexes](#managed-indexes), and starts their processors afterwards. Initialization that fails or is
canceled starts no processor and can be retried. A successful initialization is cached for the configurator's
lifetime and shared with general MongoDB configurator startup (`MongoOptions.RunConfiguratorsOnStartup`), including
concurrent host startup, so restarting a processor does not recreate indexes. Automatic startup initializes only the
outboxes it starts.

**Manual startup.** Without automatic startup, initialize the indexes before starting a processor. Call
`IOutboxConfiguratorRunner.RunConfiguratorsAsync()`, which initializes **all** registered outboxes, including ones
with automatic startup, or enable `MongoOptions.RunConfiguratorsOnStartup`, which runs every configurator, the
outbox ones included. Then control the processor through `IOutboxProcessor`, or `IOutboxProcessor<TOutbox>` for a
typed outbox:

```csharp
public class OutboxAdminService
{
    private readonly IOutboxConfiguratorRunner _configuratorRunner;
    private readonly IOutboxProcessor<AuditOutbox> _processor;

    public OutboxAdminService(IOutboxConfiguratorRunner configuratorRunner, IOutboxProcessor<AuditOutbox> processor)
    {
        _configuratorRunner = configuratorRunner;
        _processor = processor;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _configuratorRunner.RunConfiguratorsAsync(cancellationToken);

        // The token passed to StartAsync bounds the whole run; stop the processor through StopAsync instead.
        await _processor.StartAsync(CancellationToken.None);
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
        => _processor.StopAsync(cancellationToken);
}
```

Starting a processor that is already running logs a warning and has no effect. Starting or stopping one processor
does not affect another. The token passed to `StartAsync` also bounds the run: canceling it ends the processing
loop, but the processor counts as running until `StopAsync` is called, so pass a token that lasts as long as the
processor should run. The hosted service stops the processor of every outbox registered with
`WithAutoStartProcessor()`, including one you started yourself; stopping the processor of an outbox registered
without it is your responsibility.

`StopAsync` cancels polling and waits for the processing loop to stop. Concurrent calls share one stop; a caller
whose token is canceled first returns without error while the stop continues, and `StartAsync` treats the processor
as running until the loop has finished. Processing and lifecycle logs carry `OutboxIdentity` (the marker type name,
or `Default`) and `CollectionName`.

**Shutdown behavior** is identical for the default outbox and every typed outbox, whether it is triggered by host
shutdown or by a manual `StopAsync` call:

- The hosted service signals every automatic processor concurrently; a slow or stuck one does not delay another
  destination's cancellation, and the host's own shutdown token bounds how long it waits for all of them together.
- A publish that the stop cancels, because the publisher throws `OperationCanceledException` once the processor's
  token is canceled, is not recorded as a failure. The processor attempts to release the message's lock instead of
  recording an error. If the release fails and the message is still `Pending` under the old lock,
  lease expiry lifts that lock's restriction. Either way, the usual claim conditions and the retry budget decide
  what happens next: the message is published again only if another attempt is granted (see
  [Retries and Backoff](#retries-and-backoff)).
- A publish that already succeeded is not discarded. Marking it `Processed` is not bound by cancellation while the
  processor's token is active; once that token is canceled, by a stop or by canceling the token passed to
  `StartAsync`, the write gets a short grace period (3 seconds) to finish. If the grace period expires, the processor
  attempts to release the lock, with the same consequences as for a canceled publish. Any other error of that write
  is handled like a failed publish and can mark the message `Failed` although it was published (see
  [Retries and Backoff](#retries-and-backoff)).
- Failure bookkeeping (`Error`, the retry backoff) is written without a cancellation token at all, so a publish that
  fails during shutdown still attempts to record its retry or final failure. Like every state change after a claim,
  that write applies only while the claim still owns the message, and it can fail; `publish.failed` is counted
  before it. For how the attempt counts, see [Retries and Backoff](#retries-and-backoff).

## Writing Messages

### Transaction Requirement

The outbox is intentionally transaction-only. `AddMessageAsync` and `AddMessagesAsync` insert through the session you
pass, so the messages commit or abort with your transaction; the outbox never starts a transaction itself and never
falls back to a non-transactional insert.

The [Quick Start example](#4-write-data-and-outbox-messages-in-one-transaction) uses `ExecuteInTransactionAsync`.
You can also start a session on `IMongoHelper.Client` yourself, call `StartTransaction()` on it, pass it to the
outbox and to your other writes, and commit with `CommitTransactionAsync`. If you use
`TryStartTransactionAsync()`, you must handle the `null` it returns when no transaction could be started; the
outbox cannot write without one. See [Transactions](transactions.md).

Both methods throw before they insert anything:

- `ArgumentNullException` when `session`, `payload` or `payloads` is null.
- `ArgumentException` when `payloads` contains a null payload.
- `InvalidOperationException` when the session has no active transaction.
- `InvalidOperationException` when `TPayload` is not registered with this outbox. The lookup uses `TPayload`
  exactly, so register the type used as `TPayload`: if only its base type is registered, a call that infers the
  derived type throws.

Errors of the insert itself, such as a `MongoException`, propagate unchanged. The driver reports a write error as a
`MongoWriteException` for `AddMessageAsync` and as a `MongoBulkWriteException` for `AddMessagesAsync`, which matters
if you catch the specific type.

### Adding Several Messages

When an operation writes many messages of one payload type, add them with one `AddMessagesAsync` call instead of
calling `AddMessageAsync` in a loop. Both are atomic, but the loop needs a round trip per message, which keeps your
transaction open longer:

```csharp
await _outbox.AddMessagesAsync(
    session,
    orders.Select(order => new OrderPlacedMessage
    {
        OrderId = order.Id.ToString(),
        CustomerName = order.CustomerName,
        TotalAmount = order.TotalAmount
    }),
    correlationId: importId,
    cancellationToken: cancellationToken);
```

- The messages are stored exactly as `AddMessageAsync` stores them. They share one `CreatedUtc` value, and their `_id`
  values follow the order of the payloads; see [Ordering](#ordering) for what that means for delivery.
- `correlationId` is stored with every message of the call. If the messages need different ones, call the method once
  per correlation ID or use `AddMessageAsync`.
- An empty collection is accepted and inserts nothing. The transaction and the registration of the payload type are
  still checked.
- The payloads are enumerated at most once. All of them are serialized and encoded before the insert, so a payload that
  is null or cannot be serialized, or whose message exceeds MongoDB's document size limit of 16 MiB, throws before
  anything is inserted.
- The outbox passes all messages to the driver in one operation. The driver splits it only when it exceeds the server's
  limits for a write command, and your transaction keeps it atomic in that case too.

This describes the outboxes registered with `WithOutbox`. An `IOutbox` implementation of your own, such as a test
double, doesn't have to implement the method: by default it passes the payloads to `AddMessageAsync` one after the other.

### Message Type Registration

Each payload type must be registered ahead of time with `WithMessage<TPayload>()`, as in
[Register the Outbox](#3-register-the-outbox):

- The discriminator is written to `OutboxMessage.Type`
- If you omit the discriminator, the payload class name is used
- Two payload types of one outbox must not share a discriminator: `WithOutbox` throws an `InvalidOperationException`
  naming the discriminator and both types. The same discriminator may be used in different outboxes
- Payload types are automatically registered with MongoDB BSON serialization when the outbox is configured

### Correlation IDs

Use `correlationId` to connect business operations, logs, traces, and downstream messages. Pass it to
`AddMessageAsync`, as the [Quick Start example](#4-write-data-and-outbox-messages-in-one-transaction) does, or to
`AddMessagesAsync`, which stores it with every message of the call; the publisher receives the same value through
`message.CorrelationId`.

## Processing Behavior

### Delivery Semantics

The outbox provides **at-least-once delivery while attempts remain**.

That means:

- a committed outbox message eligible for a running processor is claimed again after every failed or interrupted
  attempt, as long as another attempt is granted, until it is `Processed` or `Failed`
- a message may be published more than once
- with a finite retry budget, the attempts can run out before the publisher runs, for example after crashes (see
  [Retries and Backoff](#retries-and-backoff))
- downstream consumers should be idempotent

A duplicate publish can happen if a processor publishes successfully but crashes or loses ownership before the
message state is updated to `Processed`, and a later claim is granted another attempt.

### Retries and Backoff

`MaxRetries`, the value passed to `WithMaxRetries(int)`, is the number of retries allowed after the first delivery
attempt: a value of `N` allows `N + 1` total delivery attempts before a message becomes permanently failed. Every
claim that grants an attempt counts, not only a failed `PublishAsync` call — the same meaning as a queue's
`MaxRetries`, except that a queue's `WithMaxRetries` rejects `0` (use `WithNoRetry()` there).

- **Unlimited (default)**: omit `WithMaxRetries(...)`. Every claim is granted an attempt, failures are retried
  indefinitely with the backoff below, and a message is never marked `Failed`.
- **Finite**: only negative values throw `ArgumentOutOfRangeException`. `WithMaxRetries(0)` is valid and grants one
  processing attempt, consumed when a processor claims the message, with no retries.

The claim itself atomically decides, from the message's own `AttemptCount` before the update, whether to grant
this claim a new attempt or to terminalize the message directly:

- **Granted**: `AttemptCount` increments and the lock fields are set. With a finite `MaxRetries`, this happens
  whenever the existing `AttemptCount` is still `<= MaxRetries`, including for a message reclaimed after a crash.
  This is what makes a crash between claim and `PublishAsync` count toward the budget instead of letting a poison
  message cycle forever.
- **Terminal, without granting a lock**: only possible with a finite `MaxRetries`. When the existing `AttemptCount`
  already exceeds it, the message transitions straight to `Failed` without calling `PublishAsync`. This happens
  for a message whose last granted attempt ended without a result, and for one whose `AttemptCount` already exceeds
  a `MaxRetries` that was lowered or introduced after its earlier attempts.

Every state change after a granted claim is a separate update that applies only while that claim still owns the
message (its `LockId` still matches):

- When `PublishAsync` throws, `Error` is set to the exception message. If `AttemptCount` still allows a retry,
  `NextAttemptUtc` is set using the backoff below and the message remains `Pending`; otherwise the message is marked
  `Failed` and `FailedUtc` is set. An `OperationCanceledException` thrown once the processor's token is canceled, by a
  stop or by canceling the token passed to `StartAsync`, is the exception: the processor writes no failure and
  attempts to release the lock instead (see [Processor Startup](#processor-startup)). The claim's attempt is consumed
  either way.
- When `PublishAsync` succeeds, the message is marked `Processed`. If that update throws, the error is handled like a
  failed publish.
- When that update exceeds its grace period after the processor's token was canceled, the processor attempts to
  release the lock (see [Processor Startup](#processor-startup)).

In that last case, and whenever the claim lost its lock or was abandoned without a result, another processor may
already have reclaimed the message. If the message is still `Pending` after its last granted attempt, the next
eligible claim marks it `Failed` without calling the publisher again, even though the earlier attempt may already
have published it. With `WithMaxRetries(0)`, that applies after the first attempt.

The delay before the next attempt is `initialDelay × 2^(AttemptCount − 1)`, capped at `maxDelay`, both set with
`WithRetryBackoff(initialDelay, maxDelay)` (defaults 5 seconds and 5 minutes). Both arguments must be positive; a
`maxDelay` below `initialDelay` caps the first delay as well.

### Locking and Stale Lock Recovery

Claiming a message sets:

- `AttemptCount` incremented (the grant branch above)
- `IsLocked = true`
- `LockedUtc = now`
- `LockId = <new token>`

Completion and failure updates match on `LockId`. This prevents an older processor from overwriting the state after another processor has reclaimed the same message.

If a processor crashes while holding a lock, another processor can reclaim the message once `LockedUtc` is older
than the configured lock lease time (`WithLockLeaseTime`). That reclaim is a claim like any other; see
[Retries and Backoff](#retries-and-backoff) for how it counts against the retry budget.

### Publishing Within the Lock Lease

Each message is claimed right before its `IOutboxPublisher.PublishAsync` call, and the claim's lease is not renewed
while the publisher runs. **`PublishAsync` must complete well within `WithLockLeaseTime(...)`.** A publish that runs
past the lease lets another processor reclaim the message and, if that claim is granted an attempt, publish it again
while the first publish is still in progress. The late first publish then cannot mark the message `Processed`,
because its `LockId` no longer matches. How the reclaim counts against the retry budget is described under
[Retries and Backoff](#retries-and-backoff).

The `CancellationToken` passed to `PublishAsync` signals processor shutdown, not lease expiry. Bound the publish
yourself, for example with the broker client's own timeout, and choose a lease well above that bound. Downstream
consumers must tolerate duplicates in any case; see [Delivery Semantics](#delivery-semantics).

### Ordering

The processor queries eligible pending messages ordered by `NextAttemptUtc`, then `LockedUtc`, then ascending `_id`.

In practice, this means messages whose scheduled retry time is due earlier are considered first, reclaimed stale locks are ordered by their lock time, and `_id` only provides approximate insertion ordering among messages with the same scheduling and lock state.

Strict global ordering is not guaranteed because:

- `ObjectId` is not a global sequence across concurrent writers
- retries can defer older failed messages while newer messages continue
- multiple processor instances can process messages concurrently

If downstream systems require strict ordering, enforce it outside the outbox.

### Failed Messages

A message that exhausts a finite retry budget is `Failed`. It is never retried on its own.
`WithOutbox` registers `IOutboxFailedMessages` to work with these messages, and `WithOutbox<TOutbox>` registers
`IOutboxFailedMessages<TOutbox>` for the messages of that outbox:

```csharp
using Chaos.Mongo.Outbox;

public sealed class OutboxRepairService(IOutboxFailedMessages failedMessages)
{
    public async Task RequeueTimeoutsAsync(CancellationToken cancellationToken = default)
    {
        const int pageSize = 100;
        IReadOnlyList<OutboxMessage> page = [];

        do
        {
            page = await failedMessages.ListAsync(page.LastOrDefault()?.Id, pageSize, cancellationToken);

            foreach (var message in page.Where(message => message.Error?.Contains("timeout") == true))
            {
                await failedMessages.RequeueAsync(message.Id, cancellationToken);
            }
        } while (page.Count == pageSize);
    }
}
```

| Member | Effect |
|---|---|
| `ListAsync(afterId, limit)` | Returns one page with the payloads, ordered by `Id`. Pass the last `Id` of a page to get the next one. |
| `CountAsync()` | Counts the failed messages. |
| `RequeueAsync(id)`, `RequeueAllAsync()` | Make messages `Pending` and immediately eligible again with their full retry budget: `AttemptCount` starts at `0`, and `Error` is cleared. |
| `DeleteAsync(id)`, `DeleteAllAsync()` | Delete messages. |

Keep these points in mind:

- `RequeueAsync` and `DeleteAsync` return `false` and change nothing when the message doesn't exist or isn't `Failed` at
  that moment, for example because someone else has just requeued it. A message that was requeued and has exhausted its
  attempts again is `Failed` again under the same `Id`, so deleting by that `Id` deletes it.
- `RequeueAllAsync` and `DeleteAllAsync` affect every message that is `Failed` when the operation reaches it, including
  messages you haven't listed. A message that fails while you read pages can be missing from the listing if its `Id`
  precedes the current page. Each message changes atomically, the operation as a whole doesn't; it can be repeated after an
  interruption.
- A requeue repeats the delivery. An earlier attempt can have reached the broker although the message is `Failed` (see
  [Retries and Backoff](#retries-and-backoff)), so consumers must tolerate duplicates.
- A requeued message keeps its `Id` and `CreatedUtc`. Processors select it before newer messages and before messages whose
  retry is due, so requeueing a large backlog can delay new work. That is not an ordering guarantee; see
  [Ordering](#ordering).
- The service works without a running processor, but only a running processor publishes requeued messages. It covers every
  `Failed` message, whether or not the [processing filter](#processing-filter) of this application selects it. A requeued
  message that no running processor's filter selects stays `Pending`.
- Listing and counting use `IX_Outbox_Failed` (see [Managed Indexes](#managed-indexes)); without it, they scan the
  collection.
- Requeueing and deleting are logged at information level, but recorded in no metric. They need an acknowledged write
  concern and throw `InvalidOperationException` without one.
- `Error` contains the exception message unchanged until the message is requeued or deleted. Don't put secrets or personal
  data into exception messages.

### Retention and Cleanup

Messages are kept indefinitely unless a retention period is set. `Failed` messages are **not** expired by default:
a short broker outage should not cost you the only record of a permanently failed message. Requeue or delete them with
[`IOutboxFailedMessages`](#failed-messages). The TTL indexes that `WithRetentionPeriod(...)` and
`WithExpireFailedMessages()` create are listed under [Managed Indexes](#managed-indexes).

## Metrics

The outbox processor emits runtime metrics through the `System.Diagnostics.Metrics` meter named by
`OutboxMetrics.MeterName` (`Chaos.Mongo.Outbox`). Instrument and tag names are available through
`OutboxMetrics.Instruments` and `OutboxMetrics.Tags`. Add the meter name to your OpenTelemetry (or other
`MeterListener`) configuration to collect them. The instruments are:

| Instrument | Type | Measures |
|---|---|---|
| `chaos.mongo.outbox.published` | Counter | Messages that were published and reached `Processed`. |
| `chaos.mongo.outbox.publish.failed` | Counter | Failed publish attempts. |
| `chaos.mongo.outbox.publish.terminal_failed` | Counter | Transitions of a message to `Failed`. |
| `chaos.mongo.outbox.publish.duration` | Histogram (s) | Duration of the `PublishAsync` call of messages that reached `Processed`. |
| `chaos.mongo.outbox.message.age` | Histogram (s) | Time from the creation of a message (`CreatedUtc`) to the moment it reached `Processed`, including retries, backoff and, for a requeued message, the time it was `Failed`. |

Every instrument carries one tag, `outbox.destination`, whose value is the outbox's collection name
(`WithCollectionName`, default `Outbox`). The collection name is unique per outbox, so a series always belongs to
exactly one outbox, including when several typed outboxes are registered.

How the instruments count:

- `published`, `publish.duration` and `message.age` are recorded together, once per message, when the state update to
  `Processed` succeeds. Their counts are therefore equal. A publish whose finalization failed, timed out or lost the
  lock is not counted; if another attempt is granted (see [Retries and Backoff](#retries-and-backoff)), the redelivery
  that completes the message records it later. `publish.duration` covers the `PublishAsync` call of that delivery
  only, not earlier attempts. A message creation time in the future (clock skew of the writer) is recorded as an age
  of zero.
- `publish.failed` counts every attempt that is resolved as a failure: a `PublishAsync` call that throws, and a
  publish whose finalization failed with an error. It does not count a processor shutdown that releases the lock, a
  finalization that timed out, or a finalization that lost the lock to another processor.
- `publish.terminal_failed` counts each transition of a message to `Failed`. A message that was
  [requeued](#failed-messages) and fails permanently again is counted again. The terminal attempt counts
  both `publish.failed` and `publish.terminal_failed`; a message terminalized by a claim without a further
  `PublishAsync` call counts only `publish.terminal_failed`. Terminal failures need a finite retry budget, so with
  the unlimited default this instrument stays at zero (see [Retries and Backoff](#retries-and-backoff)).

### Suggested Alerts

Translate these conditions into your monitoring backend, per `outbox.destination`:

- **Publish failures**: alert when the rate of `publish.failed` stays above zero for several minutes. This usually
  means that the publisher or the broker is unavailable, or that a message is rejected repeatedly. A failed attempt is
  not a lost message while another attempt is granted (see [Retries and Backoff](#retries-and-backoff)): it can
  precede a later success of the same message, and `publish.failed` also counts a finalization failure after a
  successful publish.
- **Terminal failures**: alert on any increase of `publish.terminal_failed`. Those messages are parked in `Failed`,
  are not expired by default (see [Retention and Cleanup](#retention-and-cleanup)) and need operator action: fix the
  cause, then requeue or delete them with [`IOutboxFailedMessages`](#failed-messages). Only this instrument counts
  messages that were given up on; `IOutboxFailedMessages.CountAsync` returns how many there are now.
- **Delivery lag and backlog**: alert when a high percentile (for example p95) of `message.age` exceeds the delay
  your consumers tolerate, or when the rate of `published` drops to zero while your application still writes
  messages. A growing backlog shows up as growing message age once those messages are delivered. Requeueing old
  [failed messages](#failed-messages) raises `message.age` too and can trigger this alert.

`message.age` and `published` only observe messages that were delivered. A processor that is stopped, or a backlog that
is stalled completely, emits nothing and appears as an absent or flat series rather than as a high age. Pair the lag
alert with an alert on the absence of `published` data while messages are being written, or with an
application-side count of pending messages. The outbox does not provide a backlog gauge.

## Event Store Integration

The event store exposes an `onBeforeCommit` callback that runs inside the same transaction as the event append. That makes it a good place to enqueue outbox messages:

```csharp
await _eventStore.AppendEventsAsync(
    [new OrderCreatedEvent { /* ... */ }],
    onBeforeCommit: async (session, aggregate, helper, cancellationToken) =>
    {
        await _outbox.AddMessageAsync(
            session,
            new OrderPlacedMessage
            {
                OrderId = aggregate.Id.ToString(),
                CustomerName = aggregate.CustomerName,
                TotalAmount = aggregate.TotalAmount
            },
            correlationId: aggregate.Id.ToString(),
            cancellationToken: cancellationToken);
    });
```

This keeps event persistence and outbox persistence atomic without inserting outbox documents manually.

## Best Practices

- Keep publishers focused on transport concerns; perform business validation before writing to the outbox.
- Register explicit message discriminators so renaming a .NET class does not change the wire contract accidentally.
- Use correlation IDs consistently to simplify tracing across services.
- Assume duplicate delivery and make consumers idempotent.
- Enable retention if the outbox is operational data only; disable it if you need long-term auditing.
- Keep `RunConfiguratorsOnStartup` or `WithAutoStartProcessor()` enabled in production so indexes are not forgotten;
  see [Processor Startup](#processor-startup).
- Alert on `publish.terminal_failed` and on delivery lag; see [Suggested Alerts](#suggested-alerts).
- Decide who reviews [failed messages](#failed-messages), and requeue or delete them.

## Related Documentation

- [Transactions](transactions.md)
- [Event Store](event-store.md)
- [Testing](testing.md)
- [Production Checklist](production-checklist.md)
