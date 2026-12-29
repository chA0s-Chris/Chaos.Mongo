# Event Store

Event sourcing capabilities for MongoDB, built on top of `Chaos.Mongo`.

## Table of Contents

- [Installation](#installation)
- [Overview](#overview)
- [Quick Start](#quick-start)
- [Core Concepts](#core-concepts)
  - [Aggregates](#aggregates)
  - [Events](#events)
  - [Stream Position and Revision](#stream-position-and-revision)
  - [Observational Events](#observational-events)
  - [Event Store Interface](#event-store-interface)
  - [Aggregate Repository](#aggregate-repository)
- [Configuration](#configuration)
  - [Registering an Event Store](#registering-an-event-store)
  - [Service Lifetimes](#service-lifetimes)
  - [Builder Options](#builder-options)
  - [Store Options](#store-options)
  - [Index Names](#index-names)
  - [Registration Errors](#registration-errors)
  - [Checkpoints](#checkpoints)
  - [Collections Created](#collections-created)
- [Working with Events](#working-with-events)
  - [Defining Events](#defining-events)
  - [Class Hierarchies](#class-hierarchies)
  - [Event Evolution](#event-evolution)
  - [Appending Events](#appending-events)
  - [Appending to Several Streams](#appending-to-several-streams)
  - [Reading Events](#reading-events)
- [Concurrency and Idempotency](#concurrency-and-idempotency)
  - [Store-Assigned Versions](#store-assigned-versions)
  - [Optimistic Concurrency](#optimistic-concurrency)
  - [Idempotency](#idempotency)
- [Reconstructing Past States](#reconstructing-past-states)
- [Rebuilding Read Models and Checkpoints](#rebuilding-read-models-and-checkpoints)
  - [Rebuilding All Aggregates](#rebuilding-all-aggregates)
- [Documents Written Before Revisions](#documents-written-before-revisions)
- [Transactional Outbox Pattern](#transactional-outbox-pattern)
- [Tamper Evidence](#tamper-evidence)
- [MongoDB Roles](#mongodb-roles)
- [Exception Handling](#exception-handling)
- [Best Practices](#best-practices)

## Installation

```bash
dotnet add package Chaos.Mongo.EventStore
```

## Overview

`Chaos.Mongo.EventStore` provides event sourcing capabilities backed by MongoDB:

- **Event Storage**: Append-only event streams per aggregate with automatic versioning
- **Observational Events**: Events that document something about an aggregate, such as a read access, without changing it
- **Read Models**: Automatically maintained read models updated within the same transaction as events
- **Concurrency Control**: Store-assigned positions with revision-based concurrency checks, or explicit positions
  protected by the unique compound index on `(AggregateId, Version)`
- **Idempotency**: Duplicate event detection via unique event IDs
- **Checkpoints**: Optional periodic snapshots to speed up aggregate reconstruction
- **Rebuilds**: Repair a read model and its checkpoints from the events, for example after a fix in `Execute`
- **Transactional Callbacks**: Execute additional operations (e.g., outbox messages) within the same transaction
- **Multi-Stream Appends**: Change several aggregates, of one or several event stores, in one transaction

> **GUID generation.** The examples use `Guid.CreateVersion7()`. The timestamp prefix can improve
> index locality compared with random IDs. Use stream versions to order events, including events
> created in the same millisecond.

> **Note on generated event IDs:**
> If an event is appended with `Id` left unset, the event store generates a version 7 GUID. This applies to both the
> default append path and the bulk-write path, so the two behave identically.
>
> The generated ID is assigned back to the event instance you passed in. Retrying an append with those same
> instances therefore reuses the ID and is deduplicated by the unique `_id` index, while constructing fresh event
> objects without preserving their IDs can append them again. Set `Id` explicitly whenever you need idempotency to survive
> rebuilding the events.

## Quick Start

### 1. Define Your Aggregate

```csharp
using Chaos.Mongo.EventStore;

public class OrderAggregate : Aggregate
{
    public string CustomerName { get; set; } = string.Empty;
    public decimal TotalAmount { get; set; }
    public string Status { get; set; } = "Pending";
}
```

### 2. Define Your Events

```csharp
using Chaos.Mongo.EventStore;
using Chaos.Mongo.EventStore.Errors;

public class OrderCreatedEvent : Event<OrderAggregate>
{
    public string CustomerName { get; set; } = string.Empty;
    public decimal TotalAmount { get; set; }

    public override void Execute(OrderAggregate aggregate)
    {
        aggregate.CustomerName = CustomerName;
        aggregate.TotalAmount = TotalAmount;
        aggregate.Status = "Created";
    }
}

public class OrderShippedEvent : Event<OrderAggregate>
{
    public override void Execute(OrderAggregate aggregate)
    {
        if (aggregate.Status != "Created")
            throw new MongoEventValidationException("Order must be in Created status to ship");

        aggregate.Status = "Shipped";
    }
}
```

### 3. Register the Event Store

```csharp
using Chaos.Mongo;
using Chaos.Mongo.EventStore;

services.AddMongo("mongodb://localhost:27017", "myDatabase")
    .WithEventStore<OrderAggregate>(es => es
        .WithEvent<OrderCreatedEvent>("OrderCreated")
        .WithEvent<OrderShippedEvent>("OrderShipped")
        .WithCollectionPrefix("Orders"));
```

This registration alone is enough for optimistic concurrency, even without `RunConfiguratorsOnStartup` (see
[Registering an Event Store](#registering-an-event-store)): the first append on a connection that is allowed to
create indexes creates the unique `(AggregateId, Version)` index automatically, before relying on it. A connection
without that permission needs the index provisioned out-of-band instead — see
[MongoDB Roles](#mongodb-roles) and [Exception Handling](#exception-handling).

### 4. Use the Event Store

```csharp
using Chaos.Mongo.EventStore;

public class OrderService
{
    private readonly IEventStore<OrderAggregate> _eventStore;
    private readonly IAggregateRepository<OrderAggregate> _repository;

    public OrderService(
        IEventStore<OrderAggregate> eventStore,
        IAggregateRepository<OrderAggregate> repository)
    {
        _eventStore = eventStore;
        _repository = repository;
    }

    public async Task<OrderAggregate> CreateOrderAsync(string customer, decimal amount)
    {
        var orderId = Guid.CreateVersion7();

        return await _eventStore.AppendEventsAsync(
        [
            new OrderCreatedEvent
            {
                Id = Guid.CreateVersion7(),
                AggregateId = orderId,
                CustomerName = customer,
                TotalAmount = amount
            }
        ]);
    }

    public async Task<OrderAggregate?> GetOrderAsync(Guid orderId)
    {
        return await _repository.GetAsync(orderId);
    }
}
```

## Core Concepts

### Aggregates

An aggregate is a domain object that groups related data and enforces invariants. In event sourcing, aggregates are rebuilt by replaying their events.

**`IAggregate` Interface:**
```csharp
public interface IAggregate
{
    Guid Id { get; set; }
    long Version { get; set; }   // stream position of the last state-changing event
    long Revision { get; set; }  // number of state-changing events applied
    DateTime CreatedUtc { get; set; }
}
```

**`Aggregate` Base Class:**
```csharp
using Chaos.Mongo.EventStore;

public class MyAggregate : Aggregate
{
    // Your aggregate state
    public string Name { get; set; } = string.Empty;
}
```

`Version` is the stream position of the last state-changing event and `Revision` counts the state-changing events
applied; see [Stream Position and Revision](#stream-position-and-revision). Both are maintained by the event store.

On first append, `MongoEventStore` sets the new read model's `CreatedUtc` to `DateTime.UtcNow`.
When `MongoAggregateRepository` replays without a checkpoint it starts with `events[0].CreatedUtc`
instead. These times can differ.

Do not assign `CreatedUtc` in `Execute`. The value is stored like other state, but a later replay from the first event
starts with the stored value and cannot tell it from the original creation time. This has effects on:

- a [rebuild](#rebuilding-read-models-and-checkpoints), where values that earlier events derive from `CreatedUtc` can
  change.
- [derived data verification](tamper-evidence.md#repairing-derived-data), which can report such values as differing.
- a [personal data erasure](tamper-evidence.md#erasing-personal-data), which cannot reliably remove a date that `Execute`
  took from personal data.

### Events

Events record facts. Treat them as immutable after append. The [erasure operation](tamper-evidence.md#erasing-personal-data) can clear marked personal data in place.

**`Event<TAggregate>` Base Class:**

| Property | Description |
|----------|-------------|
| `Id` | Unique event identifier (used for idempotency) |
| `AggregateId` | The aggregate this event belongs to |
| `Version` | Position of the event in its aggregate's stream; set by the caller, or `0` to let the event store assign it |
| `Revision` | Aggregate revision after this event (set automatically; caller-supplied values are overwritten) |
| `AggregateType` | Discriminator for the aggregate type (set automatically) |
| `CreatedUtc` | Timestamp (set automatically if not provided) |

**`Execute` Method:**

Each event must implement `Execute(TAggregate aggregate)` to apply its changes:

```csharp
using Chaos.Mongo.EventStore;
using Chaos.Mongo.EventStore.Errors;

public class ItemAddedEvent : Event<CartAggregate>
{
    public string ProductId { get; set; } = string.Empty;
    public int Quantity { get; set; }

    public override void Execute(CartAggregate aggregate)
    {
        // Validate preconditions
        if (aggregate.IsClosed)
            throw new MongoEventValidationException("Cannot add items to closed cart");

        // Apply changes
        aggregate.Items.Add(new CartItem(ProductId, Quantity));
    }
}
```

### Stream Position and Revision

Every event has two numbers:

- **`Version`** is the event's position in the stream. Positions start at 1 and have no gaps. The unique
  `(AggregateId, Version)` index, `GetEventStreamAsync`, `GetExpectedNextVersionAsync` and the concurrency checks operate on
  positions.
- **`Revision`** is the aggregate revision: the number of state-changing events up to and including this one. An
  [observational event](#observational-events) records the revision it observed.

The aggregate carries the same pair: `Version` is the position of its last state-changing event, and `Revision` is the
number of state-changing events applied to it. Without observational events, both are equal. With them, positions
advance faster than revisions:

| Position (`Version`) | Event | Event `Revision` | Aggregate after append |
|----------------------|-------|------------------|------------------------|
| 1 | `OrderCreated` | 1 | `Version` 1, `Revision` 1 |
| 2 | `OrderViewed` (observational) | 1 | unchanged |
| 3 | `OrderShipped` | 2 | `Version` 3, `Revision` 2 |
| 4 | `OrderViewed` (observational) | 2 | unchanged |

`AppendEventsAsync` validates positions against the stream head — the highest position in the events collection,
including observational events — rather than against the read model. Leave `Version` at `0` to let the event store
assign positions, or use `GetExpectedNextVersionAsync` to obtain the next position yourself.

### Observational Events

Derive from `ObservationalEvent<TAggregate>` for events that only document something about an aggregate, such as a read
access or an export. They become part of the ordered (and, with integrity protection, hash-chained) stream, but they do
not change the aggregate:

```csharp
using Chaos.Mongo.EventStore;
using Chaos.Mongo.EventStore.Errors;

public class OrderViewedEvent : ObservationalEvent<OrderAggregate>
{
    public string ViewedBy { get; set; } = string.Empty;

    // Optional: reject the event based on the observed state. Must not modify the aggregate.
    protected override void Validate(OrderAggregate aggregate)
    {
        if (aggregate.Status == "Deleted")
            throw new MongoEventValidationException("Deleted orders cannot be viewed");
    }
}
```

Register them like any other event with `WithEvent<OrderViewedEvent>("OrderViewed")`. `Execute` is sealed and calls
`Validate`, which accepts every aggregate by default; when it throws, nothing is persisted.

Appending observational events:

- inserts only the event documents (sealed when integrity protection is enabled) — a batch of only observational events
  writes neither the read model nor a checkpoint and returns the stored read model unchanged,
- leaves the aggregate's `Version` and `Revision` unchanged and records the observed revision on each event,
- can be mixed with state-changing events in one batch; revisions are assigned per event in order.

**First-event rule:** an observational event must observe an existing aggregate. If no state-changing event precedes it
in the stream or earlier in the same batch, the append fails with `MongoEventValidationException` and persists nothing.

Reconstruction excludes observational events on the server, so they are neither transferred nor replayed; see
[Reconstructing Past States](#reconstructing-past-states).

### Event Store Interface

`IEventStore<TAggregate>` is the primary interface for working with events:

```csharp
using Chaos.Mongo;
using Chaos.Mongo.EventStore;
using MongoDB.Driver;

public interface IEventStore<TAggregate> where TAggregate : class, IAggregate, new()
{
    Task<long> GetExpectedNextVersionAsync(Guid aggregateId, CancellationToken cancellationToken = default);

    Task<TAggregate> AppendEventsAsync(
        IEnumerable<Event<TAggregate>> events,
        long? expectedRevision = null,
        Func<IClientSessionHandle, TAggregate, IMongoHelper, CancellationToken, Task>? onBeforeCommit = null,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<Event<TAggregate>> GetEventStreamAsync(
        Guid aggregateId,
        long fromVersion = 0,
        long? toVersion = null,
        CancellationToken cancellationToken = default);
}
```

- **`GetExpectedNextVersionAsync`**: Returns the next expected position for an aggregate (highest existing position + 1, or 1 if new)
- **`AppendEventsAsync`** returns the in-memory aggregate with the events applied. It represents the committed state for that append when the transaction commits and the callback leaves the aggregate unchanged.
  Leave `Version` at `0` to let the store assign positions; see [Concurrency and Idempotency](#concurrency-and-idempotency)
- **`GetEventStreamAsync`**: Returns events for an aggregate, optionally bounded by version range

Treat the aggregate passed to `onBeforeCommit` as read-only. The store performs its writes before
calling the callback and returns the same instance afterward. Mutating it can make the returned
state differ from the stored read model. If the driver retries the transaction after a transient
error, the next attempt can persist that mutation.

Make `onBeforeCommit` safe to repeat in either version mode. Use the supplied session for transactional writes, since
aborting a transaction cannot undo external side effects. Throw from the callback to signal failure.
If the callback manually aborts the transaction and returns normally, the append can still return
the aggregate even though the writes rolled back. Store-assigned versions stay on the supplied
events, so reusing those instances selects explicit versions.

Do not call `AppendEventsAsync` inside `onBeforeCommit` to change a second aggregate. The nested append opens its own
transaction, so it stays committed when the outer one rolls back. Use
[`IMultiEventStreamAppender`](#appending-to-several-streams) instead.

### Aggregate Repository

`IAggregateRepository<TAggregate>` provides access to aggregate state:

```csharp
using Chaos.Mongo.EventStore;
using MongoDB.Driver;

public interface IAggregateRepository<TAggregate> where TAggregate : class, IAggregate, new()
{
    Task<TAggregate?> GetAsync(Guid aggregateId, CancellationToken cancellationToken = default);

    Task<TAggregate?> GetAtVersionAsync(Guid aggregateId, long version, CancellationToken cancellationToken = default);

    Task<TAggregate?> GetAtRevisionAsync(Guid aggregateId, long revision, CancellationToken cancellationToken = default);

    IMongoCollection<TAggregate> Collection { get; }
}
```

- **`GetAsync`** returns the current read model. An append updates it only when the batch contains a state-changing event.
- **`GetAtVersionAsync`**: Reconstructs aggregate state at a specific stream position (uses checkpoints if available and skips observational events)
- **`GetAtRevisionAsync`**: Reconstructs aggregate state at a specific revision; see [Reconstructing Past States](#reconstructing-past-states)
- **`Collection`**: Direct access to the MongoDB collection for advanced queries. Queries through it bypass the
  [legacy revision normalization](#documents-written-before-revisions). Change your own fields only with field updates,
  and expect the additional element `_rebuildId` after a [rebuild](#rebuilding-read-models-and-checkpoints).

## Configuration

### Registering an Event Store

```csharp
using Chaos.Mongo;
using Chaos.Mongo.EventStore;

services.AddMongo("mongodb://localhost:27017", "myDatabase")
    .WithEventStore<OrderAggregate>(es => es
        .WithEvent<OrderCreatedEvent>("OrderCreated")
        .WithEvent<OrderShippedEvent>("OrderShipped")
        .WithEvent<OrderCompletedEvent>()  // Uses class name as discriminator
        .WithCollectionPrefix("Orders")
        .WithCheckpoints(interval: 100)
        .WithBulkWriteOptimization()); // Optional: requires MongoDB 8.0+
```

### Service Lifetimes

| Lifetime | Registrations |
|---|---|
| Scoped | `IEventStore<TAggregate>`, `IAggregateRepository<TAggregate>`, one `IMultiEventStreamAppender` for all stores and, with protection, `IPersonalDataEraser<TAggregate>` |
| Singleton | `MongoEventStoreOptions<TAggregate>`, `IDerivedDataRebuilder<TAggregate>` and, with protection, `IEventStoreIntegrity<TAggregate>`. Anchoring or verification adds `IAnchorVerifier` and `IAnchorLeafReader`. |
| Transient | `IMongoConfigurator` per store and for anchoring |
| Hosted | Sealing sweep per protected aggregate unless disabled, plus one anchoring service per module with `WithIntegrityAnchoring` |

Inject scoped services into request handlers. A singleton or hosted service must create a scope for each unit of work.
With scope validation, the root provider refuses to resolve scoped services. Otherwise, resolving them
from the root keeps them alive for the lifetime of the application.

This job uses the Quick Start's registered `OrderShippedEvent` for an order in the `Created` state.

```csharp
using Chaos.Mongo.EventStore;
using Microsoft.Extensions.DependencyInjection;

public sealed class OrderShippingJob(IServiceScopeFactory scopeFactory)
{
    public async Task ShipAsync(Guid orderId, CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore<OrderAggregate>>();

        await eventStore.AppendEventsAsync(
            [new OrderShippedEvent { AggregateId = orderId }],
            cancellationToken: cancellationToken);
    }
}
```

### Builder Options

| Method                                          | Description                                            | Default             |
|-------------------------------------------------|--------------------------------------------------------|---------------------|
| `WithEvent<TEvent>(string? discriminator)`      | Registers an event type with optional discriminator    | Class name          |
| `WithEvent<TEvent>(string? discriminator, Action<EventRegistrationBuilder<TAggregate, TEvent>> configure)` | Registers an event type and marks its personal data for [tamper evidence](tamper-evidence.md#enabling-protection) | Class name |
| `WithCollectionPrefix(string prefix)`           | Sets collection name prefix                            | Aggregate type name |
| `WithCheckpoints(int interval)`                 | Enables checkpoints at specified interval              | Disabled            |
| `WithBulkWriteOptimization()`                   | Opts into the MongoDB 8+ client bulk-write append path | Disabled            |
| `WithMaxAppendRetries(int retries)`             | Additional attempts of a store-assigned append that conflicts with concurrent writers; an append to several streams uses the lowest value of the participating stores | 3 |
| `WithEventsCollectionSuffix(string suffix)`     | Sets events collection suffix                          | `_Events`           |
| `WithCheckpointCollectionSuffix(string suffix)` | Sets checkpoint collection suffix                      | `_Checkpoints`      |
| `WithIntegrityProtection(Action<IntegrityProtectionBuilder<TAggregate>>? configure)` | Enables [tamper evidence](tamper-evidence.md#enabling-protection) for the aggregate type | Disabled |
| `WithoutConcurrencyIndexVerification()`                                            | Skips the automatic check and creation of the unique concurrency index on append; use only once the index is confirmed to exist | Verification enabled |

When bulk-write optimization is enabled, EventStore validates the connected server version before using the optimized
append path. If the server is older than MongoDB 8.0, append operations fail with a clear error instead of silently
falling back to the legacy behavior. This optimization applies to Event Store appends. See the
[bulk-write benchmarks](../benchmarks/Chaos.Mongo.EventStore.Benchmarks/README.md) for scenarios and commands.

By default, the first append verifies and, when permitted, creates the unique `(AggregateId, Version)` index before relying on
it for optimistic concurrency, independent of `RunConfiguratorsOnStartup`. The check runs once per `IMongoClient`
and events collection and is then cached for the process lifetime. On a connection whose role cannot create indexes
(see [MongoDB Roles](#mongodb-roles)), appends fail with `MongoConcurrencyIndexMissingException` unless the role is
granted `createIndex`, or the index is provisioned out-of-band and the connection calls
`WithoutConcurrencyIndexVerification()` — the index's mere existence does not resolve the failure on its own, since
the restricted role still cannot run the check's `createIndexes` command. Running configurators manually, for
example via `IMongoConfiguratorRunner` or `RunConfiguratorsOnStartup`, provisions the index ahead of time; once it
exists, the automatic check's `createIndexes` call is idempotent for a connection permitted to run it.

### Store Options

Inject `MongoEventStoreOptions<TAggregate>` to inspect the effective, read-only settings.

| Property | Default or derivation |
|---|---|
| `CollectionPrefix`, `ReadModelCollectionName` | Aggregate type name by default. The read model uses the prefix itself. |
| `EventsCollectionSuffix`, `EventsCollectionName` | `_Events`, appended to the prefix |
| `CheckpointCollectionSuffix`, `CheckpointCollectionName` | `_Checkpoints`, appended to the prefix |
| `CheckpointInterval`, `CheckpointsEnabled` | 0, enabled only for a positive interval |
| `EventTypes` | Registered event types mapped to discriminators. At least one registration is required. |
| `MaxAppendRetries` | 3 additional attempts |
| `VerifyConcurrencyIndexOnAppend` | `true` |
| `BulkWriteOptimizationEnabled`, `IntegrityProtectionEnabled` | Both `false` |
| `SealingSweepEnabled` | `true`, effective only with protection |
| `SealingChunkSize`, `SealingSweepInterval`, `SealingSweepRetryDelay` | 1,000 events, 24 hours, 1 minute |

### Index Names

| `IndexNames` constant | MongoDB index |
|---|---|
| `AggregateIdWithVersionUnique` | `AggregateId_with_Version_Unique` |
| `CheckpointAggregateIdWithRevision` | `Checkpoint_AggregateId_with_Revision` |
| `CheckpointAggregateIdWithVersion` | `Checkpoint_AggregateId_with_Version` |

### Registration Errors

`WithEventStore` validates the configuration before the store is used.

| Exception | What to check |
|---|---|
| `InvalidOperationException` | Duplicate store, missing event registration, conflicting collections, duplicate or reserved discriminators, or incompatible class maps registered earlier. Even without protection, a concrete or intermediate event type must not map a member to `_integrity`, including an inherited mapping. The library reserves that element on `Event<TAggregate>`. |
| `ArgumentException` | Blank prefix, suffix or explicit discriminator, or direct registration of `ObservationalEvent<TAggregate>` instead of a concrete or intermediate subclass. |
| `ArgumentOutOfRangeException` | Nonpositive checkpoint interval or negative retry count. |
| `ArgumentNullException` | A required argument such as the configuration delegate is null. |

See [protection, anchoring and verification errors](tamper-evidence.md#exception-handling).

### Checkpoints

Checkpoints are periodic snapshots of aggregate state that speed up reconstruction for aggregates with many events.

```csharp
using Chaos.Mongo;
using Chaos.Mongo.EventStore;

services.AddMongo("mongodb://localhost:27017", "myDatabase")
    .WithEventStore<OrderAggregate>(es => es
        .WithEvent<OrderCreatedEvent>("OrderCreated")
        .WithCheckpoints(interval: 100)); // Checkpoint every 100 revisions (state-changing events)
```

When enabled:
- A checkpoint is created whenever an append's revision crosses a multiple of N:
  `floor(newRevision / N) > floor(oldRevision / N)`. A batch that skips over the exact multiple — for example from
  revision 2 to 4 with an interval of 3 — still creates one. A batch without state-changing events never does.
- Each checkpoint snapshots the state after the batch. It is keyed by the aggregate ID and the stream position of the
  last state-changing event (`_id.Version`) and stores the aggregate revision in `Revision`. Checkpoints therefore no
  longer sit on exact multiples of N.
- `GetAtVersionAsync` and `GetAtRevisionAsync` load the nearest checkpoint at or below the target and replay the
  remaining state-changing events
- The configurators create indexes on `(_id.AggregateId, _id.Version)` and `(_id.AggregateId, Revision)` that serve
  both nearest-checkpoint lookups
- Checkpoints are stored in a separate collection (e.g., `Orders_Checkpoints`)

### Collections Created

For an aggregate configured with prefix `"Orders"`:

| Collection | Purpose |
|------------|---------|
| `Orders` | Read model (current aggregate state) |
| `Orders_Events` | Event stream |
| `Orders_Checkpoints` | Periodic snapshots (if enabled) |
| `Orders_IntegrityState` | Progress of the retroactive sealing sweep (with [tamper evidence](tamper-evidence.md#enabling-protection)) |

With [tamper evidence](tamper-evidence.md#anchoring) anchoring, the module-level collections `{Prefix}Anchors`, `{Prefix}AnchorLeaves`,
`{Prefix}AnchorEvidence`, `{Prefix}AnchorEvidenceChunks` and `{Prefix}ChangeStreamState` (the change stream's resume
position) are added once for all aggregate types, with the default prefix `Integrity`. Change it with `WithCollectionPrefix`
on `WithIntegrityAnchoring` or `WithIntegrityVerification`.

## Working with Events

### Defining Events

Events should be self-contained and include all data needed to apply changes:

```csharp
using Chaos.Mongo.EventStore;

public class PriceChangedEvent : Event<ProductAggregate>
{
    public decimal OldPrice { get; set; }
    public decimal NewPrice { get; set; }
    public string Reason { get; set; } = string.Empty;

    public override void Execute(ProductAggregate aggregate)
    {
        aggregate.Price = NewPrice;
        aggregate.LastPriceChange = CreatedUtc;
    }
}
```

**Validation in Events:**

Throw `MongoEventValidationException` when preconditions aren't met:

```csharp
using Chaos.Mongo.EventStore.Errors;

public override void Execute(OrderAggregate aggregate)
{
    if (aggregate.Status == "Cancelled")
        throw new MongoEventValidationException("Cannot modify cancelled order");

    // Apply changes...
}
```

### Class Hierarchies

Events and aggregates may derive from intermediate base classes. The event store registers their class maps along the
real class hierarchy, so members declared on an intermediate class are stored and read back like the type's own
members:

```csharp
using Chaos.Mongo.EventStore;

public abstract class AuditedEvent : Event<OrderAggregate>
{
    public string ChangedBy { get; set; } = string.Empty;   // stored with every derived event
}

public class OrderRenamedEvent : AuditedEvent
{
    public string NewCustomerName { get; set; } = string.Empty;

    public override void Execute(OrderAggregate aggregate) => aggregate.CustomerName = NewCustomerName;
}
```

The same applies to aggregates deriving from an intermediate class between them and `Aggregate`: inherited members
are part of the read model and of checkpoints.

**Discriminators:** `Event<TAggregate>` is the root of the event hierarchy, so events store an array of discriminators,
one per class map in the hierarchy. An intermediate class adds its own entry, for example
`["Event<OrderAggregate>", "AuditedEvent", "OrderRenamed"]`:

- An intermediate event type registered with `WithEvent` uses the discriminator configured there, regardless of the
  order of the `WithEvent` calls.
- An unregistered intermediate type uses the driver's default: the discriminator of a `[BsonDiscriminator]` attribute,
  otherwise the class name (for generic types including its type arguments, such as `AuditedEvent<String>`). Register
  intermediate types explicitly when their names may change.
- `ObservationalEvent<TAggregate>` itself does not appear in the array, so the discriminators of observational events
  deriving directly from it are `["Event<OrderAggregate>", "OrderViewed"]`. Intermediate classes between
  `ObservationalEvent<TAggregate>` and an observational event appear like any other intermediate class.
- Class maps registered before the event store, including those of intermediate types, are used unchanged.

During deserialization, the driver resolves the last discriminator among all types of the hierarchy. The registration
therefore rejects two types in an aggregate's event hierarchy that share a discriminator with an
`InvalidOperationException`; the driver would otherwise fail every read of that discriminator as ambiguous. This happens, for example, when `OrderPlacedV2 : OrderPlaced` is
registered as `"OrderPlaced"` while `OrderPlaced` is no longer registered and thus defaults to the same name. Resolve it
by registering the intermediate type with a distinct discriminator, such as `WithEvent<OrderPlaced>("OrderPlacedV1")`.

### Event Evolution

Changing an event class never rewrites stored events: every stored event keeps the shape it was written with, and a
[protected](tamper-evidence.md#verifying) event keeps verifying, because verification works on the stored bytes. Apart from
retroactive sealing, which adds an `_integrity` element to events written before protection was enabled, erasing
personal data is the only operation that changes a stored event. Reading events — `GetEventStreamAsync`, and the replay
behind `GetAtVersionAsync`, `GetAtRevisionAsync` and erasure — deserializes each stored event with the current class.
For the class maps the event store builds, events stored before a change read back as follows:

| Change to the event class | Events stored before the change |
|---|---|
| A member is added | If the member is marked `[BsonRequired]`, reading throws `FormatException`. For an optional member, `[BsonDefaultValue(...)]` supplies the value when the element is missing. A member that the driver can set after construction otherwise keeps its constructed value, including any initializer. A member bound to a constructor parameter needs a BSON default or a constructor mapping that can read the old shape. |
| A member is removed | The stored element is ignored. |
| A member's type changes | Reading throws `FormatException` when the new type's serializer cannot read the stored value, for example a string stored for an `int`. |
| A member is renamed | The stored value is no longer read, as if the member were removed and another added. Keep the stored element name with `[BsonElement("OldName")]`. |
| The class is renamed or removed | Unaffected while the class registered under the stored discriminator still exists. Without an explicit discriminator, the stored one is the old class name, and reading throws `BsonSerializationException` (`Unknown discriminator value`). |

`GetAsync` reads the maintained read model, not the events, so it is unaffected until a replay is needed. Read models
and checkpoints follow the same rules for changes to the aggregate class. Class maps that you register before the
event store are used unchanged, so whether they ignore removed members is up to your registration; the driver's
default throws on an unknown element.

If the driver uses a mapped constructor, such as one marked `[BsonConstructor]`, keep its parameter list and add
the new member as a settable property with an initializer. If the new member needs to be a constructor parameter,
put `[BsonDefaultValue(...)]` on the corresponding member. An optional C# parameter alone can still leave the
driver without a matching constructor, in which case reading old events throws `BsonSerializationException`.

The event store has no built-in upcasting, and rewriting stored events yourself breaks the hash chain of protected
streams. Evolve events so that every stored version stays readable:

- Register every event with an explicit discriminator and never reuse one for a different shape.
- Make only additive changes: add members whose initializer, or `null`, stands for "not recorded", and handle that
  value in `Execute`. Do not change a stored member's type or meaning, and do not mark an added member `[BsonRequired]`.
- For an incompatible change, add a new event type with its own discriminator, and keep the old type registered so
  that existing events still replay.

The example below evolves the Quick Start's `OrderShippedEvent` and assumes that `OrderAggregate` has since gained
`Carrier` and `TrackingNumber` properties:

```csharp
using Chaos.Mongo;
using Chaos.Mongo.EventStore;
using Chaos.Mongo.EventStore.Errors;

public class OrderShippedEvent : Event<OrderAggregate>
{
    // Added later: events stored before have neither element, so Carrier reads back as its initializer and
    // TrackingNumber as null.
    public string Carrier { get; set; } = "not recorded";
    public string? TrackingNumber { get; set; }

    public override void Execute(OrderAggregate aggregate)
    {
        if (aggregate.Status != "Created")
            throw new MongoEventValidationException("Order must be in Created status to ship");

        aggregate.Status = "Shipped";
        aggregate.Carrier = Carrier;
        aggregate.TrackingNumber = TrackingNumber ?? "not recorded";
    }
}

// Replaces OrderShippedEvent for new appends; its parcels cannot be expressed in the old shape.
public class OrderShippedInParcelsEvent : Event<OrderAggregate>
{
    public List<string> TrackingNumbers { get; set; } = [];

    public override void Execute(OrderAggregate aggregate)
    {
        if (aggregate.Status != "Created")
            throw new MongoEventValidationException("Order must be in Created status to ship");

        aggregate.Status = "Shipped";
        aggregate.TrackingNumber = string.Join(", ", TrackingNumbers);
    }
}

public static class OrderEventStoreRegistration
{
    public static MongoBuilder WithOrderEvents(this MongoBuilder builder)
        => builder.WithEventStore<OrderAggregate>(es => es
            .WithEvent<OrderCreatedEvent>("OrderCreated")
            .WithEvent<OrderShippedEvent>("OrderShipped")
            .WithEvent<OrderShippedInParcelsEvent>("OrderShippedInParcels")
            .WithCollectionPrefix("Orders"));
}
```

### Appending Events

The simplest way is to leave `Version` unset and let the event store assign the positions:

```csharp
public async Task<OrderAggregate> ShipOrderAsync(Guid orderId, long revisionShownToUser)
{
    return await _eventStore.AppendEventsAsync(
        [new OrderShippedEvent { Id = Guid.CreateVersion7(), AggregateId = orderId }],
        expectedRevision: revisionShownToUser);
}
```

Alternatively, set explicit positions:

```csharp
public async Task<OrderAggregate> ShipOrderAsync(Guid orderId)
{
    var version = await _eventStore.GetExpectedNextVersionAsync(orderId);

    return await _eventStore.AppendEventsAsync(
    [
        new OrderShippedEvent
        {
            Id = Guid.CreateVersion7(),
            AggregateId = orderId,
            Version = version
        }
    ]);
}
```

**Appending Multiple Events:**

```csharp
var version = await _cartEventStore.GetExpectedNextVersionAsync(cartId);

var aggregate = await _cartEventStore.AppendEventsAsync(
[
    new ItemAddedEvent { Id = Guid.CreateVersion7(), AggregateId = cartId, Version = version, ProductId = "P1" },
    new ItemAddedEvent { Id = Guid.CreateVersion7(), AggregateId = cartId, Version = version + 1, ProductId = "P2" },
    new ItemAddedEvent { Id = Guid.CreateVersion7(), AggregateId = cartId, Version = version + 2, ProductId = "P3" }
]);
// aggregate is a commit-time snapshot with all three events applied
```

### Appending to Several Streams

`IMultiEventStreamAppender` appends to several event streams in one transaction. Either all events, read models and
checkpoints are committed, or none. The streams can belong to one event store or to different ones, and
`WithEventStore` registers the service. This example assumes a second event store for `InventoryItemAggregate`, and that
`OrderReservedEvent` and `StockReservedEvent` are registered with `WithEvent` in the store of their aggregate:

```csharp
using Chaos.Mongo.EventStore;

public class OrderReservationService(IMultiEventStreamAppender appender)
{
    public async Task<OrderAggregate> ReserveAsync(Guid orderId, long orderRevision, Guid itemId, int quantity)
    {
        var batch = new MultiEventStreamAppendBatch()
            .Add([new OrderReservedEvent { Id = Guid.CreateVersion7(), AggregateId = orderId }],
                 expectedRevision: orderRevision)
            .Add([new StockReservedEvent { Id = Guid.CreateVersion7(), AggregateId = itemId, Quantity = quantity }]);

        var result = await appender.AppendAsync(batch);
        return result.Get<OrderAggregate>(orderId);
    }
}
```

Use it only when the aggregates must never disagree. Every additional stream makes conflicts more likely and the
transaction longer. When the second change may follow a moment later, append to one stream and trigger the other change
with an [outbox message](#transactional-outbox-pattern).

A stream is identified by its aggregate type and ID. Add each stream once, with all of its events. Event IDs must be
unique within each store, also across its streams. Each stream uses either
[store-assigned or explicit versions](#concurrency-and-idempotency), and the streams of a batch may differ in that.

**When to supply `expectedRevision`.** It is optional for each stream:

- Supply it when the decision depends on the state the caller saw, for example when a user confirmed a displayed order.
  If the revision has changed, the whole batch fails with `MongoConcurrencyException`.
- Omit it when the events apply to any current state and `Execute` enforces the rules, for example "reserve three
  items if enough are in stock". If all versions in the batch are store-assigned, a concurrent change is then not an
  error while retries remain: the events are executed again against the new state. No update is lost, because the
  position of every event remains protected.

**Conflicts and retries.** When all versions in the batch are store-assigned, a conflict in one stream reloads all
streams, checks their expected revisions, executes all events again and retries. The number of retries is the lowest
`WithMaxAppendRetries` value of the participating stores; when they are exhausted, the append throws
`MongoConcurrencyException`. When any stream uses explicit versions, a conflict fails the batch immediately. A stream
that changes while its earlier events are sealed for integrity protection also fails the batch without a retry. If the
append throws, store-assigned versions are reset to `0` in all streams that use them.

**Guarding an aggregate that does not change.** If the operation is valid only while another aggregate stays as it is,
add an [observational event](#observational-events) for that aggregate with `expectedRevision`:

```csharp
batch.Add([new CustomerCreditCheckedEvent { Id = Guid.CreateVersion7(), AggregateId = customerId }],
          expectedRevision: customer.Revision);
```

If a state change of the customer commits first, the batch fails with `MongoConcurrencyException`. Otherwise the
customer's stream gains the event, and its read model and checkpoints stay unchanged. The aggregate must already exist.
Do not guard heavily shared aggregates such as a global configuration this way: all batches that guard the same
aggregate compete for its next position, which can exhaust the retries, and its stream grows with each of them.

**The callback.** `AppendAsync` accepts an `onBeforeCommit` callback, which runs after the writes of all streams and
receives the result with all aggregates. The rules of the [single append](#event-store-interface) apply: use the
supplied session, leave the commit to the appender, make the callback safe to repeat, treat the aggregates as read-only
and throw to signal failure. If the callback aborts the transaction itself and returns normally, the append returns the
result although nothing was persisted.

**Unknown outcomes.** If the driver cannot confirm the commit, for example after a lost connection, its error reaches the
caller. The batch was then committed completely or not at all. Retry with the same event IDs. Before treating the retry
or a `MongoDuplicateEventException` as success, confirm by those IDs that the original operation was committed; see
[Idempotency](#idempotency).

**Decorators.** The appender uses the options of each registered event store, but does not call
`IEventStore<TAggregate>`. A decorator of that interface, for example for auditing, does not apply to multi-stream
appends. Decorate `IMultiEventStreamAppender` as well if you need it there.

**Tamper evidence.** Each protected stream keeps its own hash chain. The chains do not prove that events of different
streams belong together. To record that relation, give the events a shared operation ID as a regular property, which
the chain of each stream then covers.

### Reading Events

```csharp
// Get all events
await foreach (var evt in _eventStore.GetEventStreamAsync(aggregateId))
{
    Console.WriteLine($"Version {evt.Version}: {evt.GetType().Name}");
}

// Get events from version 5 onwards
await foreach (var evt in _eventStore.GetEventStreamAsync(aggregateId, fromVersion: 5))
{
    // Process event...
}

// Get events between versions 5 and 10
await foreach (var evt in _eventStore.GetEventStreamAsync(aggregateId, fromVersion: 5, toVersion: 10))
{
    // Process event...
}
```

## Concurrency and Idempotency

An append runs in one of two modes, chosen by the events' `Version`: either all versions are `0` (store-assigned) or
all are set explicitly. Events of one stream that mix both throw `ArgumentException`.

In both modes, `expectedRevision` states the aggregate revision the caller prepared the events against.
With store-assigned versions, the store first checks whether any submitted ID is already stored. A retry of a committed
event throws `MongoDuplicateEventException` even if its expected revision is now stale.
If the revision check runs and the supplied revision differs from the current revision, the store throws
`MongoConcurrencyException` before executing or persisting the events.

### Store-Assigned Versions

When every event's `Version` is `0`, the event store assigns sequential positions after the stream head and writes them
back to the events. A conflict occurs if another writer takes a position before the transaction commits, if a state
change is committed between reading the stream head and the read model, or if the read model is
[rebuilt](#rebuilding-read-models-and-checkpoints) or removed after it was loaded. The append then:

1. reloads the stream head and the read model and waits for a consistent pair,
2. re-checks `expectedRevision` against the fresh state,
3. executes the events again against the fresh aggregate, and
4. retries the transaction.

All kinds of conflict share one bound on the additional attempts after the first, configured with
`WithMaxAppendRetries(int)` (default 3). Setting it to `0` disables these optimistic-concurrency retries.
The driver's transaction retries are independent of this setting. When the bound is exhausted, the append throws
`MongoConcurrencyException` naming the bound, and the events' versions are reset to `0` so the same instances can be
appended again.

Consequences:

- `Execute` must be deterministic — it already has to be for in-memory validation, and it may now run once per attempt.
  Throw a new exception instance each time, because the event store [adds the affected stream](#affected-stream) to it.
- `onBeforeCommit` can run more than once. Only writes in the aborted transaction roll back.
- Concurrent observational writes leave the revision unchanged, so they cannot make `expectedRevision` stale.
  They can still take the next stream position repeatedly and exhaust the retry budget, causing
  `MongoConcurrencyException` even when the revision matches.
- A duplicate event `Id` is an idempotency conflict, never retried, and surfaces as `MongoDuplicateEventException`.

### Optimistic Concurrency

With explicit versions, the event store leaves retries after a position conflict to the caller.
The driver can still retry a transaction after a transient error, as described under
[Event Store Interface](#event-store-interface). Consider two writers using distinct event IDs.

1. Process A reads aggregate at version 5, prepares event with version 6
2. Process B reads aggregate at version 5, prepares event with version 6
3. Process A commits successfully
4. Process B fails with `MongoConcurrencyException`

Whether Process B fails before or inside its transaction depends on timing, not on the kind of conflict:

- **Before the transaction** — Process B's append sees the stream head already at version 6 and rejects version 6 as already committed.
- **Inside the transaction** — Process B passed that check before Process A committed, and the unique compound index on `(AggregateId, Version)` rejects the insert.

Positions are compared with the stream head, which includes observational events, so an observational event that
takes position 6 conflicts with a state-changing event prepared for position 6 just the same. The head is read before
the read model, so a read model whose revision differs from the head's means another writer committed a state change in
between; the append fails with `MongoConcurrencyException` without persisting anything instead of executing against
state it did not validate.

A first version *above* the stream head + 1 leaves a gap. The store throws `ArgumentException`.
Correct the numbering before retrying.

If the first explicit version is already taken, the store checks the batch's IDs before validating
`expectedRevision`. It throws `MongoDuplicateEventException` if any ID is stored and
`MongoConcurrencyException` otherwise. At the next available position, the store detects a duplicate
ID during insertion. A stale `expectedRevision` can therefore cause `MongoConcurrencyException`
before the insert runs.

Before executing the events, the append also checks that the read model's revision matches the revision of the stream
head (see above). For explicit versions, a mismatch fails the append; store-assigned appends reload and retry instead.
The same applies if the read model is [rebuilt](#rebuilding-read-models-and-checkpoints) or removed between loading and
replacing it.

**Handling Concurrency Conflicts with Explicit Versions:**

The explicit `Version` only protects the position; it does not detect a writer that changed the aggregate's state
*after* this attempt loaded it but *before* the next position was read. Passing the loaded aggregate's `Revision` as
`expectedRevision` closes that gap, so a concurrent state change still fails the append and triggers a retry with
fresh state, instead of silently overwriting it. A rebuild of the read model does not change the revision and is not
detected this way; see [Rebuilding Read Models and Checkpoints](#rebuilding-read-models-and-checkpoints).

```csharp
using Chaos.Mongo.EventStore;

public class OrderUpdatedEvent : Event<OrderAggregate>
{
    public string CustomerName { get; set; } = string.Empty;
    public decimal TotalAmount { get; set; }
    public string Status { get; set; } = string.Empty;

    public override void Execute(OrderAggregate aggregate)
    {
        aggregate.CustomerName = CustomerName;
        aggregate.TotalAmount = TotalAmount;
        aggregate.Status = Status;
    }
}
```

Before using the retry example, add `.WithEvent<OrderUpdatedEvent>("OrderUpdated")` to the
Quick Start's event registrations inside the existing `WithEventStore<OrderAggregate>` call.

```csharp
using Chaos.Mongo.EventStore.Errors;

public async Task UpdateWithRetryAsync(Guid aggregateId, Action<OrderAggregate> update)
{
    const int maxRetries = 3;

    for (int attempt = 0; attempt < maxRetries; attempt++)
    {
        try
        {
            var order = await _repository.GetAsync(aggregateId)
                        ?? throw new InvalidOperationException("Order not found");
            var expectedRevision = order.Revision;
            var version = await _eventStore.GetExpectedNextVersionAsync(aggregateId);

            // Apply the caller's change to the loaded state, then build the event from it.
            update(order);

            await _eventStore.AppendEventsAsync(
            [
                new OrderUpdatedEvent
                {
                    Id = Guid.CreateVersion7(),
                    AggregateId = aggregateId,
                    Version = version,
                    CustomerName = order.CustomerName,
                    TotalAmount = order.TotalAmount,
                    Status = order.Status
                }
            ],
            expectedRevision: expectedRevision);
            return;
        }
        catch (MongoConcurrencyException) when (attempt < maxRetries - 1)
        {
            // Retry with fresh state
            await Task.Delay(TimeSpan.FromMilliseconds(50 * (attempt + 1)));
        }
    }

    throw new InvalidOperationException("Failed after max retries");
}
```

### Idempotency

Give each event in a batch a distinct ID. Reuse those IDs when retrying the same operation.
One stored ID can reject the entire batch, leaving new events unwritten. Two new events sharing
an ID can also collide during insertion and roll back the transaction. Treat a duplicate as success
only after confirming the same operation already committed.
Here `eventId` comes from the original operation and `IsConfirmedRetryAsync` checks its durable outcome.

```csharp
using Chaos.Mongo.EventStore.Errors;

try
{
    await _eventStore.AppendEventsAsync(
    [
        new OrderCreatedEvent
        {
            Id = eventId,
            AggregateId = orderId,
            CustomerName = customer,
            TotalAmount = amount
        }
    ]);
}
catch (MongoDuplicateEventException)
{
    if (!await IsConfirmedRetryAsync(eventId))
    {
        throw;
    }
}
```

## Reconstructing Past States

`IAggregateRepository<TAggregate>` reconstructs historical states by replaying events:

```csharp
// The state after the 3rd state-changing event, regardless of how many observational events surround it
var atRevision = await _repository.GetAtRevisionAsync(orderId, revision: 3);

// The state as of stream position 10: everything at or below it
var atPosition = await _repository.GetAtVersionAsync(orderId, version: 10);
```

Both methods load the nearest checkpoint at or below the target — by `_id.Version` for positions, by `Revision` for
revisions — and replay only the state-changing events after it. Observational events are excluded on the server by the
concrete discriminator of each registered observational type, so they are neither transferred nor executed. The
discriminator of an unregistered type is not excluded, so an unknown event type, even one deriving from a registered
observational type, still fails during deserialization.

**Replay cost:** checkpoints are triggered by revisions, not positions. Many observational events between two
checkpoints therefore do not cause a new checkpoint, and reconstruction reads past them (the server skips them, but
still scans their index entries). If read-access logging produces long runs of observational events, choose the
checkpoint interval accordingly.

Events are indexed by position only, so `GetAtRevisionAsync` bounds its replay itself: when the target revision lies
below the stream's current revision, it first looks up the position of the first event above the target and replays
only up to that position. This costs a point read of the stream head plus an index scan from the checkpoint to that
event, instead of reading the rest of the stream.

**Checkpoints created before revisions existed** lack the `Revision` element. The position-based lookup of
`GetAtVersionAsync` still uses them, but `GetAtRevisionAsync` cannot match them and replays from an earlier checkpoint or
from the beginning instead. The result is correct either way; to restore the shortcut, backfill the element once:

```javascript
db.Orders_Checkpoints.updateMany(
  { Revision: { $exists: false } },
  [ { $set: { Revision: "$_id.Version" } } ])
```

Checkpoints are a derived cache, so dropping the checkpoint collection is an alternative; new checkpoints are written as
appends cross the interval.

## Rebuilding Read Models and Checkpoints

Every append starts from the stored read model. After a correction in `Execute`, stored read models and checkpoints
therefore keep the old result, and without its read model a stream accepts no further events.
`IDerivedDataRebuilder<TAggregate>` repairs both. It is registered for every event store and replays the stream from
its first event:

```csharp
using Chaos.Mongo.EventStore;

public sealed class OrderRepair(IDerivedDataRebuilder<OrderAggregate> rebuilder)
{
    public Task<OrderAggregate?> RepairAsync(Guid orderId, CancellationToken cancellationToken = default)
        => rebuilder.RebuildAsync(orderId, cancellationToken);
}
```

`RebuildAsync` replaces the read model and the state of all existing checkpoints in one transaction and returns the
rebuilt aggregate. It returns `null` if the aggregate has no events, no read model and no checkpoints. The stored
states do not have to be readable. Events are never changed, missing checkpoints are not created, and existing ones
are rebuilt even if checkpoints are disabled now.

**Before you start.** Rebuild only after every application instance runs the new `Execute` code. Older instances keep
writing the old state, and instances with a release before this feature also overwrite a rebuild without noticing. If a
rebuild ran too early, run it again. For protected stores, [verify the stream
first](tamper-evidence.md#repairing-derived-data).

**What is reset.** The read model contains only what the replay produces, so fields that the application writes outside
`Execute` are reset. `CreatedUtc` is the exception: the replay starts with the value of the read model. If that cannot
be read, it uses the value of the earliest checkpoint with a readable one, and then the `CreatedUtc` of the first event.
`Execute` [should not assign](#aggregates) `CreatedUtc`.

**Concurrent appends.** Appends can continue during a rebuild. If a rebuild commits after an append has loaded the read
model, the append is rolled back. It then retries like after any other [conflict](#store-assigned-versions), or throws
`MongoConcurrencyException` when the batch contains explicit versions or its retries are used up. Appends that contain
only observational events are not affected.

A rebuild does not change the revision, so `expectedRevision` does not detect it. An event whose content was copied from
state loaded before the rebuild can write the old values back, and an observational event can pass a check against the
old state. Load aggregates again after a rebuild, and pause appends that depend on the repaired fields while it runs.

**Limits.** The replay must finish within the server's transaction lifetime, 60 seconds by default
(`transactionLifetimeLimitSeconds`). The driver repeats a rebuild that exceeds this limit or conflicts with an append,
for up to about two minutes. Rebuild long streams while they receive few appends. The events are not held in memory,
only the versions and creation times of the existing checkpoints.

**Failures.** A rebuild that fails before its commit changes nothing:

| Exception | Cause |
|---|---|
| `MongoEventStoreException` | Events are missing. See below. |
| `InvalidOperationException` | The aggregate's class map does not ignore unknown elements, collects them in an extra-elements member or maps a member to `_rebuildId`, or the aggregate has a custom serializer that is not based on a class map. |
| Exceptions from `Execute` | They propagate unchanged, except that a `MongoEventStoreException` names the [affected stream](#affected-stream). |

The rebuild detects missing events by gaps in the revisions, by a last event that records a different revision than the
replay reaches, by a checkpoint without a state-changing event at its version, and by a read model that is ahead of the
events. It also fails if a state-changing event has a version below 1, or if a read model or checkpoint exists without
any state-changing event. If the read model or checkpoint itself is wrong, delete it and rebuild again. Missing
observational events are not detected, because they do not affect the result.

If the driver cannot confirm the commit, for example after a lost connection, the rebuild may have been applied.
Repeating it is safe, unless `Execute` calculates `CreatedUtc` from its previous value.

**The `_rebuildId` element.** A rebuilt read model carries the reserved element `_rebuildId` until the next append that
changes the aggregate. Appends use it to notice the rebuild.

- Other readers of the collection must ignore unknown elements.
- A strict schema on the collection must allow `_rebuildId` before you use a rebuild.
- Change your own fields in a read model with field updates. Replacing the document removes the element, so an
  append that is running can overwrite the rebuilt state.
- Derived data verification of earlier releases reports a rebuilt read model as differing while it carries the element.

### Rebuilding All Aggregates

After a change to `Execute`, `RebuildAllAsync` rebuilds every aggregate that has events, also those without a read model.
It works while you enumerate it and reports each aggregate as soon as it is finished:

```csharp
using Chaos.Mongo.EventStore;
using Microsoft.Extensions.Logging;

public sealed class OrderStoreRepair(IDerivedDataRebuilder<OrderAggregate> rebuilder, ILogger<OrderStoreRepair> logger)
{
    public async Task RepairAsync(Guid? afterOrderId = null, CancellationToken cancellationToken = default)
    {
        await foreach (var result in rebuilder.RebuildAllAsync(afterOrderId, cancellationToken))
        {
            if (result.Succeeded)
                logger.LogInformation("Rebuilt order {OrderId}", result.AggregateId);
            else
                logger.LogError(result.Error, "Could not rebuild order {OrderId}", result.AggregateId);
        }
    }
}
```

The aggregates are rebuilt one after the other, each in its own transaction and under the conditions described above.

**Failures.** An aggregate that cannot be rebuilt is reported with its `Error` and keeps its stored data. The run then
continues with the next one. This includes missing events, a rebuild that takes too long and every exception from
`Execute`. Fix the cause and repeat these aggregates with `RebuildAsync`.

Errors that affect the whole store end the run with an exception: a lost connection, no available server, a missing
permission, and a class map that rules out a rebuild. A commit whose outcome is unknown or whose write concern is not met
also ends the run. The rebuild of that aggregate may have been applied, although it is not reported. If an error
ends the run during the rebuild of an aggregate, the ID of that aggregate is logged.

**Resuming.** Store the last reported `AggregateId`, and pass it as `afterAggregateId` to continue a run that was
cancelled or ended early. `null` starts from the beginning. The aggregates are visited in the order of their stored IDs.
A resumed run:

- does not repeat failures that were already reported.
- does not visit aggregates created in the meantime whose ID comes before the given one. New aggregates only need a
  rebuild if an older instance wrote them.
- can repeat a rebuild that was finished but not yet reported.

**What is not visited.** Read models and checkpoints without any events are neither changed nor reported. Events whose
`AggregateId` is not stored as the event store writes it are skipped, because the event store does not find them either.
A warning is logged if the value has the same BSON type as the IDs of the store.

## Documents Written Before Revisions

Events, read models and checkpoints stored before `Revision` existed lack the element and would deserialize with
`Revision == 0`. A non-empty stream always has a revision of at least 1, so `Revision == 0 && Version > 0` identifies
exactly these documents. Such streams contain only state-changing events, so every library read path — appends,
`GetEventStreamAsync`, `GetAsync` and `GetAtVersionAsync` — loads them with `Revision == Version` (for checkpoints, the
source is `_id.Version`).

The normalization is in memory only; no migration is needed and stored event documents are never rewritten. Adding an
element would change the bytes of sealed events and break their hash chain. Read models and checkpoints gain the element
as soon as a later append or a rebuild replaces or writes them. Direct queries through `IAggregateRepository.Collection`
or the raw collections bypass the normalization and see `Revision` 0 for documents that were not rewritten since.

## Transactional Outbox Pattern

Use the `onBeforeCommit` callback to enqueue outbox messages within the same transaction:

```csharp
await _eventStore.AppendEventsAsync(
    [
        new OrderCreatedEvent
        {
            Id = Guid.CreateVersion7(),
            AggregateId = orderId,
            CustomerName = customer,
            TotalAmount = amount
        }
    ],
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

This ensures the outbox message is only persisted if the events are successfully committed.
Register the outbox separately via `WithOutbox(...)` and inject `IOutbox` into the service that appends events.

## Tamper Evidence

See the [Tamper Evidence guide](tamper-evidence.md) for sealing, timestamped anchors, verification,
personal-data erasure and the [limits of detection](tamper-evidence.md#threat-model-guarantees-and-limitations).

## MongoDB Roles

Grant the application these actions on the configured collections in steady state. The same grants cover
the MongoDB 8 client-level `bulkWrite` across these namespaces with `WithBulkWriteOptimization()`.

| Collection | Default | Actions |
|---|---|---|
| `EventsCollectionName` | `{prefix}_Events` | `find`, `insert` |
| `ReadModelCollectionName` | `{prefix}` | `find`, `insert`, `update` for upserts |
| `MongoEventStoreOptions<TAggregate>.CheckpointCollectionName` when enabled | `{prefix}_Checkpoints` | `find`, `insert` |

A [rebuild](#rebuilding-read-models-and-checkpoints) needs `find` on the events, `find`, `insert` and `update` on the read
model, and `find` and `update` on the checkpoint collection, even when checkpoints are disabled.

By default, the first append also requires `createIndex` on the events collection. Without that
permission, the index check fails with `MongoConcurrencyIndexMissingException`. Configurators need
`createIndex` and, to reconcile conflicts, `listIndexes` and `dropIndex` on the collections they manage.

Before using `WithoutConcurrencyIndexVerification()`, run the configurators with sufficient privileges or
provision the index manually on the configured events collection. Resolve the BSON element names for
`AggregateId` and `Version` through the active event serializer. A consumer class map can change either
default name. Index those fields in that order, both ascending.
The unique index must cover every event and be named `AggregateId_with_Version_Unique`
(`IndexNames.AggregateIdWithVersionUnique`). Confirm the build succeeded. A [listed index](index-management.md)
can still be building.

**Migrating protected streams.** Even with `WithoutSealingSweep()`, a protected append can seal unsealed
predecessors inline. Temporarily grant `update` on events or delay restricted appends until a separate role
has completed sealing. Before revoking access, check the final pass.

Drain or upgrade all unprotected writers before the final sweep. Resolve logged failures and wait for
`GetSealingStatusAsync` to report `PassStartedUtc` after the last unprotected write and
`IsCompleteWithoutFailures == true`. A resumed pass can miss writes behind its cursor.

See [tamper-evidence roles](tamper-evidence.md#mongodb-roles) for the sweep, anchoring, verification and erasure.

## Exception Handling

| Exception                       | Cause                                                                                                  | Recommended Action                    |
|---------------------------------|--------------------------------------------------------------------------------------------------------|---------------------------------------|
| `MongoConcurrencyException`     | `expectedRevision` does not match; with explicit versions, a concurrent commit; with store-assigned versions, conflicts beyond the retry bound. A [rebuild](#rebuilding-read-models-and-checkpoints) during the append counts as a conflict | Reload aggregate and retry            |
| `MongoConcurrencyIndexMissingException` | The unique concurrency index could not be verified or created: the connection lacks `createIndex` on the events collection, or an index with that name already exists with different keys or options | Grant `createIndex`, provision the index out-of-band and set `WithoutConcurrencyIndexVerification()`, or reconcile the conflicting index |
| `MongoDuplicateEventException` | An ID is already stored or repeats within the batch. One duplicate rejects the whole batch, leaving all new events unwritten. With store-assigned versions, the stored-ID check runs before `expectedRevision` validation and before the transaction. A collision during insertion rolls back the transaction. | Confirm the same operation committed before suppressing the exception. |
| `MongoEventValidationException` | Event preconditions not met, or an observational event has no preceding state-changing event          | Fix the event data or aggregate state |
| `MongoEventStoreException` | Events exist but the read model is missing, a [rebuild](#rebuilding-read-models-and-checkpoints) found that events are missing, or a [protection operation failed](tamper-evidence.md#exception-handling) | Rebuild the missing read model, restore the missing events, or investigate the integrity failure. |
| `NotSupportedException` | Bulk-write append on MongoDB before 8.0 | Disable the optimization or upgrade. |
| `InvalidOperationException` | Invalid registration, a multi-stream batch with an aggregate type that has no registered event store, an unreadable `buildInfo` server version during bulk-write detection, or an aggregate mapping that [rules out a rebuild](#rebuilding-read-models-and-checkpoints) | Check [registration](#registration-errors) and server compatibility. |
| `ArgumentOutOfRangeException` | Invalid builder limit | Check the interval and retry count. |
| `ArgumentException`             | Invalid input (empty events, mixed aggregates, mixed unset and explicit versions, versions below 1, version gaps, non-sequential batches, a `PersonalDataErased<TAggregate>` event not created by the eraser, an event type not registered via `WithEvent<TEvent>()`, an empty multi-stream batch, or a stream added to it twice) | Fix caller code                       |

```csharp
using Chaos.Mongo.EventStore.Errors;

try
{
    var aggregate = await _eventStore.AppendEventsAsync(events);
    // aggregate is a commit-time snapshot — read freely, but mutations won't persist
}
catch (MongoConcurrencyException ex)
{
    _logger.LogWarning(ex, "Concurrency conflict, retrying...");
    // Reload and retry
}
catch (MongoDuplicateEventException)
{
    // One duplicate does not establish that the batch committed.
    throw;
}
catch (MongoEventValidationException ex)
{
    _logger.LogError(ex, "Event validation failed");
    throw;  // Business logic error
}
```

### Affected Stream

When an append or a [rebuild](#rebuilding-read-models-and-checkpoints) fails, `MongoEventStoreException` and its
subclasses name the stream that caused the error in two properties. They are set for single and multi-stream appends:

| Situation | `AggregateType` | `AggregateId` |
|---|---|---|
| Error caused by a stream, including a `MongoEventValidationException` thrown by `Execute` and the final `MongoConcurrencyException` after the retries are exhausted | Set | Set |
| `MongoConcurrencyIndexMissingException`, which concerns the whole store | Set | `null` |
| Exception thrown by `onBeforeCommit`, including errors that occur while a personal data erasure changes the stored events | `null` unless the callback sets it | `null` unless the callback sets it |
| Error during a rebuild, including a `MongoEventStoreException` thrown by `Execute` | Set | Set |
| Error outside an append or rebuild, for example while reading or verifying events | `null` | `null` |

An exception thrown by `onBeforeCommit` propagates unchanged. Other exceptions from `Execute` do too. The
`ArgumentException`s for invalid events name the aggregate type and ID in their message. For an empty event list there
is no ID to name.

The event store sets the properties on the exception that `Execute` throws, so `Execute` must create a new instance each
time instead of throwing a shared one.

```csharp
catch (MongoConcurrencyException ex) when (ex.AggregateType == typeof(OrderAggregate))
{
    // The order changed since the user saw it.
}
```

## Best Practices

### Event Design

- **Make events immutable**: Once persisted, events should never change
- **Include all required data**: Events should be self-contained
- **Use explicit discriminators**: Avoid breaking changes when renaming classes
  ```csharp
  .WithEvent<OrderCreatedEvent>("OrderCreated")  // Explicit name
  ```
- **Version carefully**: Evolve events additively and add a new event type for incompatible changes; see
  [Event Evolution](#event-evolution)

### Aggregate Design

- **Keep aggregates focused**: One aggregate per bounded context concept
- **First event creates**: The first event should initialize all required state
- **Validate in events**: Use `MongoEventValidationException` for business rule violations

### Performance

- **Enable checkpoints for large aggregates**: Reduces replay time
  ```csharp
  .WithCheckpoints(interval: 100)
  ```
- **Use `GetAsync` for current state**: Reads from the maintained read model, not event replay
- **Use `Collection` for queries**: Direct MongoDB queries on the read model collection

### Concurrency

- **Prefer store-assigned versions with `expectedRevision`**. The store retries position conflicts up to
  the limit set by `WithMaxAppendRetries`. Even observational writes can exhaust those retries without changing the revision.
- **Handle `MongoConcurrencyException`**: Reload the aggregate when its revision changed, and implement retry logic for
  explicit versions
- **Use idempotent event IDs**: Generate event IDs deterministically when possible for safe retries
- **Keep transactions short**: The event store validates outside the transaction to minimize lock time
