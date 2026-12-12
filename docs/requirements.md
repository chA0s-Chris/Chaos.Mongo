# Requirements

This page states the platform and MongoDB server versions Chaos.Mongo 1.0 needs. For the guarantees these
requirements change under, see the [compatibility policy](compatibility-policy.md); if you are upgrading from 0.x,
see [Migrating from 0.x](migrating-from-0.x.md).

## .NET

.NET 10 and .NET 11.

## MongoDB server

The [Event Store](event-store.md) and the [Transactional Outbox](transactional-outbox.md), and any code using
`ExecuteInTransactionAsync` or a transaction started directly, need a replica set or a sharded cluster (a
single-node replica set suffices), because [transactions](transactions.md) require one. [Queues](queues.md)' real-time
change-stream notifications also need a replica set or sharded cluster; a standalone server still
works through polling alone, without real-time notification of newly published items. An idle subscription waits at
most `min(LockLeaseTime, 1 second)` before polling again, so a lease above one second does not slow polling on a
standalone server. Other features, including migrations and the optional
`TryStartTransactionAsync`/`TryStartSessionAsync` fallback, run against a standalone server too. [GridFS](gridfs.md)
operations inside a transaction, including every replace, need a replica set or sharded cluster; GridFS operations
without a transaction also work on a standalone server.

The minimum supported server line is **MongoDB 7.0**. Some features need a newer server:

| Feature | Minimum server version |
| --- | --- |
| EventStore `WithBulkWriteOptimization()` | MongoDB 8.0 |
| [Tamper-evidence anchoring](tamper-evidence.md#anchoring)'s change-stream recovery scan | MongoDB 5.1 (already satisfied by the baseline above) |
| [`IEventStoreIntegrity<TAggregate>.VerifyDerivedDataAsync`](tamper-evidence.md#verifying)'s snapshot session | MongoDB 5.0 (already satisfied by the baseline above) |

## MongoDB.Driver

The minimum `MongoDB.Driver` version is **3.9.0**: older 3.x releases depend on a vulnerable Snappier or
SharpCompress version. `ClientBulkWriteException`, which the package also uses, has been available since 3.1.0 and
does not independently raise this floor.

CI runs the complete test suite against both this minimum and the latest tested `MongoDB.Driver` release, which
automated dependency updates keep current within the 3.x line. The latest tested driver runs against the 8.0.x server
line, with Chaos.Mongo compiled against that driver instead of the minimum the published packages are compiled against.

## Tested server versions

CI runs the test suite against the MongoDB 7.0.x, 8.0.x and 9.0.x lines. The benchmarks target the 8.0.x line and
do not run in CI.
