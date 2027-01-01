# Testing

Guidance for testing application code that depends on Chaos.Mongo.

## Unit Tests: Mocking the Public Interfaces

Chaos.Mongo's core services are plain interfaces — `IMongoHelper`, `IMongoMigrationRunner`,
`IMongoConfiguratorRunner`, `IMongoQueue<TPayload>`, `IMongoQueueDeadLetters<TPayload>`, `IEventStore<TAggregate>`
(`Chaos.Mongo.EventStore`), `IOutbox` and `IOutboxFailedMessages` (`Chaos.Mongo.Outbox`), `IGridFSBucket<TMetadata>`
(`Chaos.Mongo.GridFS`), and similar — so unit tests that only exercise in-memory logic can depend on a hand-crafted test
double instead of a real database. Implement only the members your code under test uses; throw `NotImplementedException`
from the rest so an unexpected call fails loudly instead of returning a misleading default:

```csharp
using Chaos.Mongo;
using MongoDB.Driver;

sealed class FakeMongoHelper : IMongoHelper
{
    public IMongoClient Client => throw new NotImplementedException();
    public IMongoDatabase Database => throw new NotImplementedException();

    public IMongoCollection<TDocument> GetCollection<TDocument>(MongoCollectionSettings? settings = null)
        => throw new NotImplementedException();

    public Task<IMongoLock?> TryAcquireLockAsync(string lockName, TimeSpan? leaseTime = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
}
```

A double can also record calls or inject failures instead of just standing in for an unused dependency — for
example a `RecordingMongoHelper` that captures the collection names it was asked for, or a `ThrowingMongoHelper` that
fails a specific operation to exercise your error handling. Prefer this kind of hand-crafted double over a mocking
framework: it is easier to read at the call site and does not need a library dependency.

## Integration Tests: a Real Database

An integration test that needs the real behavior — serialization, indexes, transactions, concurrency — builds its
own `ServiceCollection`, calls `AddMongo` with a real test database's URL, and resolves the actual implementations
from the built provider instead of faking them. Resolving through the container, rather than constructing the
implementation types directly, ensures collection names and any other builder-configured values match what
production would use for the same configuration:

```csharp
using Chaos.Mongo;
using Chaos.Mongo.Queues;

var services = new ServiceCollection();
var databaseName = $"MyAppTests_{Guid.NewGuid():N}";

services.AddMongo(testDatabaseUrl, databaseName)
        .WithQueue<EmailMessage>(queue => queue
            .WithPayloadHandler<EmailMessageHandler>()
            .WithCollectionName("email_queue"));

var serviceProvider = services.BuildServiceProvider();
var mongo = serviceProvider.GetRequiredService<IMongoHelper>();
var queue = serviceProvider.GetRequiredService<IMongoQueue<EmailMessage>>();
```

`testDatabaseUrl` is a `MongoUrl` for a database your test suite owns, for example one managed by
[Testcontainers](https://dotnet.testcontainers.org/) for the duration of the test run. Give each test (or test
class) its own database name, as above, so tests that run concurrently do not interfere with each other's
collections, indexes or locks.

### A Replica Set with Testcontainers

Transactions, change streams and everything built on them, such as the outbox, the event store and GridFS inside a
transaction, need a replica set or a sharded cluster. For integration tests, the `Testcontainers.MongoDb` package
starts a single-node replica set:

```csharp
using MongoDB.Driver;
using Testcontainers.MongoDb;

await using var container = new MongoDbBuilder("mongo:8.0")
    .WithReplicaSet()
    // MongoDB 8.x images crash on Linux kernels newer than 6.19 unless rseq is pinned.
    // See https://jira.mongodb.org/browse/SERVER-121912
    .WithEnvironment("GLIBC_TUNABLES", "glibc.pthread.rseq=1")
    // Keeps the mongosh that Testcontainers runs out of /data/db, the image's default HOME. It runs while the
    // entrypoint still changes the owner of all files there. When mongosh deletes one of its lock files
    // at that moment, the entrypoint fails and the container stops before mongod starts.
    .WithEnvironment("HOME", "/tmp")
    .Build();

await container.StartAsync();

var testDatabaseUrl = new MongoUrl(container.GetConnectionString());
```

The connection string the container returns supports transactions. Start the container once per test run, for example
as a lazily started static instance that all fixtures share, or in an assembly-wide one-time setup, and dispose it
when the run ends. The `await using` above suits a scope that contains all the database work, because it disposes the
container when that scope ends.

## Overriding the Clock

Code that depends on `TimeProvider` — including the library's own distributed-locking lease expiry — can be tested
deterministically by registering a test `TimeProvider`, such as
[`Microsoft.Extensions.TimeProvider.Testing`](https://www.nuget.org/packages/Microsoft.Extensions.TimeProvider.Testing)'s
`FakeTimeProvider`, **before** the `AddMongo` call. `AddMongo` registers the system clock with `TryAddSingleton`
(`services.TryAddSingleton(TimeProvider.System)`), so an earlier registration of `TimeProvider` is left untouched and
the whole container, including the library's own services, observes your fake clock:

```csharp
using Chaos.Mongo;
using Microsoft.Extensions.Time.Testing;

var timeProvider = new FakeTimeProvider();

var services = new ServiceCollection();
services.AddSingleton<TimeProvider>(timeProvider);
services.AddMongo(testDatabaseUrl, databaseName);

var mongo = services.BuildServiceProvider().GetRequiredService<IMongoHelper>();

var @lock = await mongo.TryAcquireLockAsync("my-lock", leaseTime: TimeSpan.FromMinutes(1));
timeProvider.Advance(TimeSpan.FromMinutes(2));
// The lease has now expired according to the code under test, without an actual two-minute wait.
```

## Testing a Single Migration

Test an [`IMongoMigration`](migrations.md#creating-a-migration) implementation directly by instantiating it and
calling `ApplyAsync` yourself, without going through `IMongoMigrationRunner` (which tracks migration history and
orders migrations — concerns a single-migration test does not need):

```csharp
var migration = new AddUserIndexes();
await migration.ApplyAsync(mongoHelper, session: null, cancellationToken: default);

var users = mongoHelper.GetCollection<User>();
var indexes = await users.Indexes.ListAsync();
// Assert the index the migration creates is present.
```

Pass a real `IMongoHelper` from an [integration test](#integration-tests-a-real-database) when the migration's
effect, such as an index, can only be observed on a real database; pass a hand-crafted
[fake](#unit-tests-mocking-the-public-interfaces) when the migration's logic can be verified without one.

## Testing a Queue Handler

A [queue handler](queues.md#define-a-payload-and-handler) is a plain class, so a unit test creates it with its test doubles
and calls it directly, without a queue or a database. For a handler that
[reads the item ID and attempt number](queues.md#read-the-item-id-and-attempt-number), create the `MongoQueueItemContext`
with an object initializer. All four properties are required:

```csharp
using Chaos.Mongo.Queues;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;

var handler = new EmailMessageHandler(failingEmailService, alertService, NullLogger<EmailMessageHandler>.Instance);
var context = new MongoQueueItemContext
{
    ItemId = ObjectId.GenerateNewId(),
    AttemptNumber = 3,
    IsLastAttempt = true,
    CreatedUtc = DateTime.UtcNow
};

var act = () => handler.HandlePayloadAsync(new EmailMessage { To = "ada@example.org" }, context);

// Assert that act throws, so the item becomes dead-lettered, and that alertService was notified.
```

To test a repeated delivery, call the handler twice with the same `ItemId` and a higher `AttemptNumber`. A handler that
[recognizes repeated deliveries in a transaction](queues.md#make-a-handler-idempotent) needs a real replica set for that, as
described in [A Replica Set with Testcontainers](#a-replica-set-with-testcontainers).

## Testing Dead-Letter Code

Code that manages [dead-lettered queue items](queues.md#dead-lettered-items) depends on `IMongoQueueDeadLetters<TPayload>`,
which a hand-crafted double can implement. The library sets the state of a queue item, so create the items the double
returns with `MongoQueueItem.CreateTerminal`:

```csharp
using Chaos.Mongo.Queues;

var item = MongoQueueItem.CreateTerminal(
    new EmailMessage { To = "ada@example.org" },
    attemptCount: 3,
    error: "The SMTP server did not respond");
```

Only the payload is required. The identifier, the creation time, the attempt count, the failure message and the closing
time are optional; they default to a generated identifier, the current UTC time, `1`, no message, and the current UTC time.
The item is terminal and holds no lock, like one that `ListAsync` or `GetAsync` returns.

Code that manages the [failed messages](transactional-outbox.md#failed-messages) of an outbox depends on
`IOutboxFailedMessages` or `IOutboxFailedMessages<TOutbox>`. Create the messages its double returns with
`OutboxMessage.CreateFailed`:

```csharp
using Chaos.Mongo.Outbox;
using MongoDB.Bson;

var payload = new OrderPlacedMessage { OrderId = "A-1001" };
var message = OutboxMessage.CreateFailed(
    "OrderPlaced",
    payload.ToBsonDocument(),
    attemptCount: 5,
    error: "The broker did not respond");
```

Only the message type discriminator and the payload are required. The other arguments are those of `OutboxMessage.Create`,
with the same defaults, plus the failure message and the failure time, which default to no message and the current UTC time.
The message is `Failed` and holds no lock.

## Testing an Outbox Publisher

An [`IOutboxPublisher`](transactional-outbox.md#ioutboxpublisher) receives an `OutboxMessage`, which only the outbox
can construct. A unit test builds one with `OutboxMessage.Create` and passes it to the publisher directly, without a
database or a processor:

```csharp
using Chaos.Mongo.Outbox;
using MongoDB.Bson;

var payload = new OrderPlacedMessage { OrderId = "A-1001" };
var message = OutboxMessage.Create("OrderPlaced", payload.ToBsonDocument(), correlationId: "corr-1");

await publisher.PublishAsync(message);

// Assert what the publisher sent to your broker double.
```

`Create` takes the message type discriminator and the payload as a `BsonDocument`. The correlation identifier, the
document identifier, the creation time and the attempt count are optional; they default to no correlation
identifier, a generated identifier, the current UTC time, and `1`, the attempt count a publisher sees on a message's
first delivery. Pass a higher `attemptCount` to test how the publisher treats a redelivery. The message is claimed,
like one the processor delivers: `IsLocked` is `true`, `LockedUtc` is the current UTC time and `LockId` is a generated
value. The other state members keep their defaults.

## Testing GridFS Code

`GridFSFile<TMetadata, TFileId>` has public `init` setters, so a test double of `IGridFSBucket<TMetadata>` or
`IGridFSBucket<TMetadata, TFileId>` can return stored files without a database:

```csharp
using Chaos.Mongo.GridFS;
using MongoDB.Bson;

var file = new GridFSFile<InvoiceAttachment, ObjectId>
{
    Id = ObjectId.GenerateNewId(),
    Filename = "invoice.pdf",
    Length = 1024,
    ChunkSizeBytes = 261120,
    UploadDateUtc = DateTime.UtcNow,
    Metadata = new InvoiceAttachment { InvoiceNumber = "A-1001" }
};
```

`GridFSUploadStream<TMetadata, TFileId>` and `GridFSDownloadStream<TMetadata, TFileId>` are abstract classes with
protected constructors, so a double can return its own stream subclass from the methods that open streams, for example
one that writes to a `MemoryStream` and returns a `GridFSFile<TMetadata, TFileId>` from `CompleteAsync`. Test
transaction and index behavior, and the package's own streams, against a real replica set instead, as described in
[Integration Tests](#integration-tests-a-real-database).

## Testing Event Store Code

Application code that depends on `IEventStore<TAggregate>` or `IAggregateRepository<TAggregate>` can be tested
against hand-crafted doubles. Both interfaces constrain `TAggregate` to `class, IAggregate, new()`. A recording event
store captures the appended events and returns an aggregate the test chooses:

```csharp
using Chaos.Mongo;
using Chaos.Mongo.EventStore;
using MongoDB.Driver;

sealed class RecordingOrderEventStore : IEventStore<OrderAggregate>
{
    public List<Event<OrderAggregate>> AppendedEvents { get; } = [];

    public OrderAggregate Result { get; set; } = new();

    public Task<OrderAggregate> AppendEventsAsync(
        IEnumerable<Event<OrderAggregate>> events,
        long? expectedRevision = null,
        Func<IClientSessionHandle, OrderAggregate, IMongoHelper, CancellationToken, Task>? onBeforeCommit = null,
        CancellationToken cancellationToken = default)
    {
        AppendedEvents.AddRange(events);
        return Task.FromResult(Result);
    }

    public IAsyncEnumerable<Event<OrderAggregate>> GetEventStreamAsync(
        Guid aggregateId,
        long fromVersion = 0,
        long? toVersion = null,
        CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task<long> GetExpectedNextVersionAsync(Guid aggregateId, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
}
```

A double of `IMultiEventStreamAppender` works the same way. It can read the submitted streams from the batch, and it
creates its result with the public constructor of `MultiEventStreamAppendResult`:

```csharp
using Chaos.Mongo;
using Chaos.Mongo.EventStore;
using MongoDB.Driver;

sealed class RecordingAppender : IMultiEventStreamAppender
{
    public List<MultiEventStreamAppendBatch> Batches { get; } = [];

    public Exception? Failure { get; set; }

    public MultiEventStreamAppendResult Result { get; set; } = new([]);

    public Task<MultiEventStreamAppendResult> AppendAsync(
        MultiEventStreamAppendBatch batch,
        Func<IClientSessionHandle, MultiEventStreamAppendResult, IMongoHelper, CancellationToken, Task>? onBeforeCommit = null,
        CancellationToken cancellationToken = default)
    {
        Batches.Add(batch);
        return Failure is null
            ? Task.FromResult(Result)
            : Task.FromException<MultiEventStreamAppendResult>(Failure);
    }
}
```

The constructor identifies each aggregate by its runtime type. Pass instances of exactly the type that your code
requests, such as `new OrderAggregate { Id = orderId }`. `Get<OrderAggregate>(orderId)` does not find an instance of a
subclass, such as a hand-written fake or a generated mock, and throws `KeyNotFoundException`.

Each entry exposes `AggregateType`, `AggregateId` and `ExpectedRevision`. Filter by the typed entry to read the events.
To test error handling, let the double throw an event store exception that names a stream:

```csharp
using Chaos.Mongo.EventStore.Errors;

var orderEntry = appender.Batches.Single().Entries
                         .OfType<MultiEventStreamAppendEntry<OrderAggregate>>()
                         .Single();
// Assert orderEntry.Events and orderEntry.ExpectedRevision.

appender.Failure = new MongoConcurrencyException("conflict")
{
    AggregateType = typeof(OrderAggregate),
    AggregateId = orderId
};
```

A repository double must also provide `Collection`; like other unused members, it can throw:

```csharp
using Chaos.Mongo.EventStore;
using MongoDB.Driver;

sealed class InMemoryOrderRepository : IAggregateRepository<OrderAggregate>
{
    public Dictionary<Guid, OrderAggregate> Aggregates { get; } = [];

    public IMongoCollection<OrderAggregate> Collection => throw new NotImplementedException();

    public Task<OrderAggregate?> GetAsync(Guid aggregateId, CancellationToken cancellationToken = default)
        => Task.FromResult(Aggregates.GetValueOrDefault(aggregateId));

    public Task<OrderAggregate?> GetAtRevisionAsync(Guid aggregateId, long revision, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task<OrderAggregate?> GetAtVersionAsync(Guid aggregateId, long version, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
}
```

`WithIntegrityAnchoring` requires a timestamp authority and always registers a hosted service that runs anchoring.
Tests that reuse such a registration without reaching the authority can register a stub whose members throw:

```csharp
using Chaos.Mongo.EventStore.Integrity;
using System.Security.Cryptography;

sealed class UnusedTimestampAuthority : ITimestampAuthority
{
    public string Name => "unused";

    public Task<TimestampToken> TimestampAsync(
        ReadOnlyMemory<byte> digest,
        HashAlgorithmName algorithm,
        CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<RevocationLists> GetRevocationListsAsync(
        IReadOnlyList<byte[]> certificateChain,
        DateTime issuedNotBeforeUtc,
        CancellationToken cancellationToken)
        => throw new NotSupportedException();
}
```

```csharp
using Chaos.Mongo;
using Chaos.Mongo.EventStore;

services.AddMongo(testDatabaseUrl, databaseName)
        .WithEventStore<OrderAggregate>(eventStore => eventStore
            .WithEvent<OrderCreatedEvent>("OrderCreated")
            .WithIntegrityProtection())
        .WithIntegrityAnchoring(anchoring => anchoring
            .WithTimestampAuthority(_ => new UnusedTimestampAuthority()));
```

The authority is called when an anchor waits for a timestamp and when stored tokens are confirmed against
revocation lists. Use the stub only in tests that never run anchoring, because they do not start the host, or that
run it against an isolated database with no anchoring candidates (no appends to protected aggregates), pending anchors
or stored tokens: a pending anchor or a stored token reaches the authority without any new append. Tests that anchor
end to end need an authority that returns a validated RFC 3161 token; see
[Authorities and Timing](tamper-evidence.md#authorities-and-timing).

## Related Documentation

- [Getting Started](getting-started.md)
- [Database Migrations](migrations.md)
- [Distributed Locking](distributed-locking.md)
- [Message Queues](queues.md)
- [Event Store](event-store.md)
- [Tamper Evidence](tamper-evidence.md)
- [Transactional Outbox](transactional-outbox.md)
- [GridFS](gridfs.md)
