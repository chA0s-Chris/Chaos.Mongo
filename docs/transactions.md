# Transactions

Chaos.Mongo provides extension methods on `IMongoHelper` that run MongoDB operations in a transaction, and that try to start a session or a transaction, returning `null` instead of throwing in the cases described below.

MongoDB transactions require a replica set or sharded deployment. They are not available on standalone servers.

- `ExecuteInTransactionAsync` runs a callback in a transaction. When the callback returns normally with the transaction still active, the driver attempts to commit it. A callback that aborts the transaction itself and then returns normally can complete successfully.
- `TryStartTransactionAsync` checks for transaction support on a best-effort basis only. It returns `null` when the driver already knows that the deployment lacks transaction support, but a session it returns can still be rejected by the server. See [Try to start a transaction](#try-to-start-a-transaction).

## Execute in a transaction

`ExecuteInTransactionAsync` starts a session, runs the callback in a transaction, commits when the callback returns with the transaction still active, and aborts when it throws:

```csharp
using Chaos.Mongo;
using MongoDB.Driver;

public sealed class OrderService(IMongoHelper mongo)
{
    public Task<Order> CreateOrderAsync(
        Order order,
        Payment payment,
        CancellationToken cancellationToken = default)
    {
        return mongo.ExecuteInTransactionAsync(async (helper, session, cancellationToken) =>
        {
            var orders = helper.GetCollection<Order>();
            await orders.InsertOneAsync(session, order, cancellationToken: cancellationToken);

            var payments = helper.GetCollection<Payment>();
            await payments.InsertOneAsync(session, payment, cancellationToken: cancellationToken);

            var products = helper.GetCollection<Product>();
            await products.UpdateOneAsync(
                session,
                product => product.Id == order.ProductId,
                Builders<Product>.Update.Inc(product => product.Stock, -order.Quantity),
                cancellationToken: cancellationToken);

            return order;
        }, cancellationToken: cancellationToken);
    }
}
```

Every operation that must be atomic needs to receive the callback's `session`.

### Retried callbacks

`ExecuteInTransactionAsync` runs the callback through the driver's `WithTransactionAsync`. After a transient error, the driver can run the callback again in a new transaction, and it retries a commit whose outcome is unknown, within time limits the driver owns. See the driver's [transactions documentation](https://www.mongodb.com/docs/drivers/csharp/current/crud/transactions/) for these rules.

The callback must therefore be safe to run again:

- Writes that receive the callback's `session` are rolled back with an aborted attempt.
- Effects outside the transaction, such as sending a message, calling another service or writing without the `session`, are not rolled back. Defer them until the transaction has committed, or make them idempotent. `ExecuteInTransactionAsync` also completes normally when the callback aborts the transaction itself and returns, so its completion confirms a commit only when the callback did not abort.
- Do not catch and swallow `MongoException` in the callback, or an exception from a call that aborts the transaction through the session, as a GridFS replace attempts to do when it fails in its destructive phase while its original transaction is still active (see [Replacing File Content](gridfs.md#replacing-file-content)). A swallowed error hides the original failure: when the call aborted the transaction through the session, `ExecuteInTransactionAsync` completes without a commit; when the server aborted it, the commit fails or the driver runs the callback again without that error being visible; otherwise the driver commits whatever the transaction holds, which can include partial work of the failed operation.

### Transaction options and callbacks without a result

Both overloads accept an optional `TransactionOptions` argument for the transaction, for example its read concern, write concern or read preference. When the callback returns no value, the compiler selects the non-generic overload, which returns a `Task` that completes after the transaction commits, or after the callback aborts it and returns normally:

```csharp
using Chaos.Mongo;
using MongoDB.Driver;

public sealed class ReservationService
{
    private readonly IMongoHelper _mongo;

    public ReservationService(IMongoHelper mongo)
    {
        _mongo = mongo;
    }

    public Task ReserveAsync(Reservation reservation, CancellationToken cancellationToken = default)
    {
        var transactionOptions = new TransactionOptions(
            readConcern: ReadConcern.Snapshot,
            writeConcern: WriteConcern.WMajority);

        return _mongo.ExecuteInTransactionAsync(async (helper, session, token) =>
        {
            var reservations = helper.GetCollection<Reservation>();
            await reservations.InsertOneAsync(session, reservation, cancellationToken: token);

            var products = helper.GetCollection<Product>();
            await products.UpdateOneAsync(
                session,
                product => product.Id == reservation.ProductId,
                Builders<Product>.Update.Inc(product => product.Stock, -reservation.Quantity),
                cancellationToken: token);
        }, transactionOptions: transactionOptions, cancellationToken: cancellationToken);
    }
}
```

## Start a session

`TryStartSessionAsync` starts a client session with optional `ClientSessionOptions`. It returns `null` only when the driver throws a `MongoException` while starting the session; argument, cancellation and timeout exceptions propagate. A returned handle confirms only that the client created a session: the server can still reject a later operation, for example when the deployment does not support sessions. The caller owns the returned session and disposes it.

## Try to start a transaction

Use `TryStartTransactionAsync` when an operation can deliberately fall back to non-transactional behavior. It accepts optional `ClientSessionOptions` and `TransactionOptions` and returns a session with an active transaction, or `null`:

- It returns `null` when starting the session fails with a `MongoException`, or when starting the transaction throws, in which case it disposes the session first. The driver throws there when it already knows that the deployment lacks transaction support. Other exceptions from starting the session propagate, as does an exception from disposing it.
- `null` therefore means that a transaction could not be started, not that the deployment is proven to lack transaction support.
- A non-null session is not proof of support either. The driver checks against what it currently knows about the deployment, so the server can still reject the first operation of the transaction. The sample below then aborts and rethrows instead of falling back.

Only use a non-transactional fallback when partial completion is acceptable. Features such as the [Transactional Outbox](transactional-outbox.md) require transaction support to provide their guarantees.

```csharp
using Chaos.Mongo;
using MongoDB.Driver;

public sealed class ReportProcessor
{
    private readonly IMongoHelper _mongo;

    public ReportProcessor(IMongoHelper mongo)
    {
        _mongo = mongo;
    }

    public async Task ProcessAsync(CancellationToken cancellationToken = default)
    {
        using var session = await _mongo.TryStartTransactionAsync(cancellationToken: cancellationToken);

        if (session is null)
        {
            await DoWorkAsync(session: null, cancellationToken);
            return;
        }

        try
        {
            await DoWorkAsync(session, cancellationToken);
            await session.CommitTransactionAsync(cancellationToken);
        }
        catch
        {
            // A failed commit leaves no active transaction to abort.
            if (session.IsInTransaction)
            {
                try
                {
                    await session.AbortTransactionAsync(CancellationToken.None);
                }
                catch
                {
                    // Keep the original exception. Disposing the session also attempts the abort.
                }
            }

            throw;
        }
    }

    private async Task DoWorkAsync(IClientSessionHandle? session, CancellationToken cancellationToken)
    {
        var reports = _mongo.GetCollection<Report>();
        var update = Builders<Report>.Update.Set(report => report.IsProcessed, true);

        if (session is null)
        {
            await reports.UpdateManyAsync(report => !report.IsProcessed, update, cancellationToken: cancellationToken);
        }
        else
        {
            await reports.UpdateManyAsync(session, report => !report.IsProcessed, update, cancellationToken: cancellationToken);
        }
    }
}
```

The cleanup aborts only while `session.IsInTransaction` is `true`, and it keeps the original exception if the abort fails, so the exception of a failed commit is not replaced by an `InvalidOperationException` from an abort that is no longer allowed.

[GridFS](gridfs.md) operations take the session as an optional parameter and run inside the transaction like any other write, except `DropAsync`, which rejects an active transaction, and `EnsureIndexesAsync`, which takes no session; `ReplaceFromBytesAsync` and `ReplaceFromStreamAsync` require one. Inside a transaction, stream uploads need a seekable source so that a retried callback reads the same content, and large files belong outside it. See [GridFS: Sessions and Transactions](gridfs.md#sessions-and-transactions).

## Related documentation

- [Database Migrations](migrations.md)
- [Event Store](event-store.md)
- [Transactional Outbox](transactional-outbox.md)
- [GridFS](gridfs.md)
