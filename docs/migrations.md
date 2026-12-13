# Database Migrations

Migrations provide ordered, version-controlled changes to a MongoDB database. Chaos.Mongo records applied migrations and coordinates runs across application instances with a distributed lock.

## Creating a migration

Implement `IMongoMigration` with a stable, sortable ID:

```csharp
using Chaos.Mongo;
using Chaos.Mongo.Migrations;
using MongoDB.Driver;

public sealed class AddUserIndexes : IMongoMigration
{
    public string Id => "20250126001_AddUserIndexes";
    public string? Description => "Add indexes to users collection";

    public async Task ApplyAsync(
        IMongoHelper mongoHelper,
        IClientSessionHandle? session = null,
        CancellationToken cancellationToken = default)
    {
        var collection = mongoHelper.GetCollection<User>();
        var index = new CreateIndexModel<User>(
            Builders<User>.IndexKeys.Ascending(user => user.Email),
            new CreateIndexOptions { Unique = true });

        await collection.Indexes.CreateOneOrUpdateAsync(
            index,
            cancellationToken: cancellationToken);
    }
}
```

If a migration performs data operations and `session` is non-null, pass the session to those operations so they participate in the migration transaction.

## Registration

Register migrations individually:

```csharp
using Chaos.Mongo;

services.AddMongo("mongodb://localhost:27017", "myDatabase")
    .WithMigration<AddUserIndexes>()
    .WithMigration<AddOrderIndexes>();
```

Or discover them from the calling assembly:

```csharp
using Chaos.Mongo;

services.AddMongo("mongodb://localhost:27017", "myDatabase")
    .WithMigrationAutoDiscovery();
```

Pass explicit assemblies when migrations live elsewhere:

```csharp
using Chaos.Mongo;

services.AddMongo("mongodb://localhost:27017", "myDatabase")
    .WithMigrationAutoDiscovery([typeof(AddUserIndexes).Assembly]);
```

## Execution

Enable automatic execution during hosted application startup:

```csharp
using Chaos.Mongo;
using MongoDB.Driver;

services.AddMongo(options =>
{
    options.Url = new MongoUrl("mongodb://localhost:27017/myDatabase");
    options.ApplyMigrationsOnStartup = true;
});
```

For explicit control, resolve the runner:

```csharp
using Chaos.Mongo.Migrations;

public sealed class MigrationService(IMongoMigrationRunner migrationRunner)
{
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        var result = await migrationRunner.RunMigrationsAsync(cancellationToken);
        if (result.Skipped)
        {
            // The migration lock could not be acquired within MigrationLockWaitTimeout.
            // Decide whether to retry, wait, or fail — this method does not do that for you.
        }
    }
}
```

## Behavior

### Ordering and history

- Migrations run in ordinal order by `Id`. Each migration finishes, including its history entry, before the next one
  starts.
- Applied migrations are recorded in the configured migration history collection, `_migrations` by default. A
  migration whose `Id` is already recorded is not applied again. Each entry is a `MongoMigrationHistoryItem`:

  | Property | Content |
  |---|---|
  | `Id` | The migration's `Id`, stored as the document's `_id` |
  | `AppliedUtc` | When the migration was applied, in UTC |
  | `Description` | The migration's `Description`; omitted when it is `null` |
  | `DurationMs` | How long `ApplyAsync` took, in milliseconds, excluding transaction setup and history recording |

- Resolving `IMongoMigrationRunner` throws `ArgumentException`, naming the duplicate ID(s), when two or more
  registered migrations share the same `Id`. The runner is registered as a transient service. The library resolves it
  at startup only when `ApplyMigrationsOnStartup` is enabled, and any application service that injects it triggers
  the exception when that service is constructed.
- During hosted startup, migrations run before configurators, so a configurator cannot create an index before a
  migration that cleans up the data it depends on. See [Configurators](configurators.md#startup-execution).

### Locking and lock wait

- A distributed lock coordinates runs across application instances. Normally one instance runs migrations at a time,
  but the lock is a lease without fencing: an instance that stalls past its lease can overlap with the next holder.
  That is why migrations must be idempotent and safe to retry (see [Recommendations](#recommendations)). Transactional
  migrations get an additional server-side ownership check, described under [Transactions](#transactions); see
  [Guarding writes](distributed-locking.md#guarding-writes) for the general patterns.
- By default, `RunMigrationsAsync` waits for the lock instead of skipping immediately, bounded by
  `MigrationLockWaitTimeout` (30 minutes by default). Set it to `TimeSpan.Zero` to make a single attempt and report a
  skipped run immediately when the lock is held, or to `null` to wait indefinitely; with `null`, a run is never
  skipped.
- `RunMigrationsAsync` returns a `MongoMigrationResult` describing whether the run was skipped
  (`MongoMigrationResult.Skipped`) and which migration IDs were applied (`MongoMigrationResult.AppliedMigrationIds`).
  A skipped run never throws; callers that invoke `RunMigrationsAsync` directly must check `Skipped` themselves and
  decide how to react.
- Hosted startup with `ApplyMigrationsOnStartup` enabled throws `InvalidOperationException` when the run is skipped
  because the lock wait exceeded a non-zero `MigrationLockWaitTimeout`, because letting startup continue would run
  configurators and the rest of the host against a schema another instance may still be migrating. With
  `TimeSpan.Zero`, a skipped run does not fail startup.
- While a migration runs, the lock's lease is renewed in the background once half of its remaining lifetime has
  elapsed, so a migration (or a batch of migrations) that takes longer than `MigrationLockLeaseTime` keeps the lock
  instead of losing it, except while a migration transaction is open (see [Transactions](#transactions)). A renewal
  already in flight when the run ends is allowed to finish before the lock is released, bounded by the lease it was
  extending; canceling the token passed to `RunMigrationsAsync` asks it to stop instead. The release does not depend
  on that renewal, and the lock stays held only if the release itself fails, in which case it expires with its lease.

### Lock loss and partial runs

- If the lease cannot be renewed, because another holder has taken over or renewal otherwise fails, the runner
  cancels the token passed to `ApplyAsync`. The runner also checks that it still holds the lock before `ApplyAsync`,
  before it inserts the history entry and before it sends the transaction commit. A check that finds the lock lost
  throws `OperationCanceledException` and stops the run before the entry is inserted or the commit is sent, and the
  runner attempts to abort the transaction if one is still active.
- A renewal that fails with an unexpected exception while migration work is running, rather than being refused,
  also signals lock loss, and `RunMigrationsAsync` rethrows that exception. An exception from the migration work,
  including the `OperationCanceledException` of a later ownership check, takes precedence, so the renewal error
  reaches the caller only when the migration work produced no exception. Do not assume that
  `OperationCanceledException` is the only outcome of a lost lock. A renewal that fails after the migration work has
  finished is only logged as a warning; the run still releases the lock as described above.
- Renewal and cancellation alone give no guarantee about work already sent: a stalled runner can pass its last check
  and then still insert the history entry in a run without a transaction, or still commit in a run without the
  server-side check described under [Transactions](#transactions), after another holder took over. Once a commit is
  in flight, MongoDB decides its outcome. A migration that observes its cancellation token stops promptly; one that
  does not cannot be forcibly interrupted, and any non-transactional effects it already performed cannot be rolled
  back.
- When a migration fails, the migrations before it stay applied and recorded. An active transaction of the failing
  migration is aborted best-effort; errors from the abort are ignored. `RunMigrationsAsync` rethrows the exception
  without returning a result, and the next run resumes from the recorded history. Effects outside a transaction are
  not rolled back.
- Without a transaction, `ApplyAsync` runs before a separate insert of the history entry. A failure between the two
  leaves the migration's changes applied without a history entry, and the next run applies the migration again. This
  happens when `UseTransactionsForMigrationsIfAvailable` is disabled, or when no transaction can be started, for
  example on a standalone server.

### Transactions

- Migrations use transactions when available unless `UseTransactionsForMigrationsIfAvailable` is disabled. In a
  transaction, the writes a migration performs through the supplied session commit together with its history entry.
- A migration that runs in a transaction gets a server-side ownership check. Before `ApplyAsync`, the runner writes to
  the lock document inside the transaction, filtered on this acquisition's token and an unexpired lease. If nothing
  matches, or the write conflicts with a change committed after the transaction's snapshot, the lock was lost: the
  transaction is aborted, the migration is not applied and not recorded, and the run stops like any other lock loss.
  Otherwise MongoDB orders every later takeover after the transaction, so a runner that stalls after its last
  client-side check can no longer commit a migration that another instance has started in the meantime. A takeover
  attempted while the transaction is open waits until it ends; when the transaction commits, the instance that
  took over then finds the history entry and applies nothing. Only transactional runs get this guarantee. Runs without
  a transaction (`UseTransactionsForMigrationsIfAvailable` disabled, or a server without transaction support) keep the
  client-side checks described above, as does a custom `IMongoLock`. Effects a migration performs outside the supplied
  session, such as writes that do not use it, cannot be guarded by the lock.
- The transaction holds the lock document from that write until it ends, so the lease is not renewed meanwhile: a
  renewal waits for the transaction and completes afterwards. The lease remaining when a transaction starts therefore
  has to cover that transaction, including the commit, with margin for the time earlier steps of the run have used
  (one lease spans the history read and every migration). Size `MigrationLockLeaseTime` against the longest
  transaction and the server's transaction time limit (`transactionLifetimeLimitSeconds`, 60 seconds by default). If
  the lease runs out first, the run stops as a lock loss: expiry detected before the commit is sent rolls the transaction
  back and records nothing, whereas expiry while the commit is already in flight leaves the outcome to the commit,
  which MongoDB either completes or does not. In no case can a takeover interleave with the commit.
- The [example above](#creating-a-migration) creates its index without the session. MongoDB allows creating an index
  inside a transaction only on a collection that does not exist yet or was created empty earlier in the same
  transaction, with read concern `local`, and not in a cross-shard write transaction; see
  [Create collections and indexes in a transaction](https://www.mongodb.com/docs/manual/core/transactions/#create-collections-and-indexes-in-a-transaction).
  Omitting the session lets the migration create or reconcile an index on an existing collection. DDL outside the
  session is not covered by the ownership check above.
- DDL outside the session must not target a collection the migration's transaction has already accessed, by reads as
  well as writes. The index build waits for that transaction, which cannot commit until `ApplyAsync` returns, so the
  build can block until the migration's token is canceled or the server's transaction lifetime limit aborts the
  transaction. Create such indexes before the transaction accesses that collection, or in a separate migration.
- Older library versions do not run the ownership check; see the [compatibility policy](compatibility-policy.md).

### Deployment topology

- On a sharded cluster the lock document can live on another shard than a migration's data or the history collection,
  and MongoDB does not create a collection inside a transaction that spans shards. Pre-create the collections a
  migration writes, including the history collection, or disable `UseTransactionsForMigrationsIfAvailable`. Migration
  transactions were only tested against a replica set.

## Recommendations

- Use sortable timestamp-based IDs such as `YYYYMMDDXX_Description`.
- Make migrations idempotent and safe to retry.
- Keep each migration focused on one logical change.
- Pass the supplied session to database operations when present.
- Test migrations against representative copies of production data.

See [Configuration](configuration.md) for migration collection, lock, lease, and transaction options.

## Related documentation

- [Configuration](configuration.md)
- [Database Configurators](configurators.md)
- [Distributed Locking](distributed-locking.md)
- [Transactions](transactions.md)
- [Testing](testing.md)
- [Compatibility Policy](compatibility-policy.md)
