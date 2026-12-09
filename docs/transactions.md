# Transactions

Chaos.Mongo provides helpers for executing MongoDB operations in a transaction and for detecting deployments where transactions are unavailable.

MongoDB transactions require a replica set or sharded deployment. They are not available on standalone servers.

## Execute in a transaction

`ExecuteInTransactionAsync` starts a session, commits successful work, and aborts when the callback throws:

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

## Try to start a transaction

Use `TryStartTransactionAsync` when an operation can deliberately fall back to non-transactional behavior:

```csharp
using Chaos.Mongo;

public async Task ProcessAsync(CancellationToken cancellationToken = default)
{
    using var session = await mongo.TryStartTransactionAsync(cancellationToken: cancellationToken);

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
        await session.AbortTransactionAsync(cancellationToken);
        throw;
    }
}
```

Only use a non-transactional fallback when partial completion is acceptable. Features such as the [Transactional Outbox](transactional-outbox.md) require transaction support to provide their guarantees.

[GridFS](gridfs.md) operations take the session as an optional parameter and run inside the transaction like any other write, except `DropAsync`, which rejects an active transaction, and `EnsureIndexesAsync`, which takes no session; `ReplaceFromBytesAsync` and `ReplaceFromStreamAsync` require one. Inside a transaction, stream uploads need a seekable source so that a retried callback reads the same content, and large files belong outside it. See [GridFS: Sessions and Transactions](gridfs.md#sessions-and-transactions).
