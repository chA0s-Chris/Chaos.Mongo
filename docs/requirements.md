# Requirements

This page states the platform, MongoDB server and driver versions the current Chaos.Mongo release needs. For the
guarantees these requirements change under, see the [compatibility policy](compatibility-policy.md); if you are
upgrading from 0.x, see [Migrating from 0.x](migrating-from-0.x.md).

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

The minimum `MongoDB.Driver` version is **3.14.1**, for two reasons:

- With driver 3.9.0 to 3.12.0, a transaction is not retried after a write conflict when the application creates its
  `MongoClientSettings` with the constructor. The conflict reaches the caller as a `TimeoutException`. Driver 3.13.0
  fixes this ([CSHARP-6257](https://jira.mongodb.org/browse/CSHARP-6257)).
- Our minimums must have no known vulnerability, and the driver fixed further CVEs in 3.14.0 and 3.14.1.

CI runs the complete test suite against both this minimum and the latest tested `MongoDB.Driver` release, which
automated dependency updates keep current within the 3.x line. The latest tested driver runs against the 8.0.x server
line, with Chaos.Mongo compiled against that driver instead of the minimum the published packages are compiled against.

### Updating from an older driver

Chaos.Mongo 1.0 accepted driver 3.9.0. If your application still uses a driver older than 3.14.1, review
the driver's [upgrade guide](https://www.mongodb.com/docs/drivers/csharp/current/reference/upgrade/v3/) before you
update. These changes are the most likely to affect an application:

| Driver | Change |
| --- | --- |
| [3.13.0](https://github.com/mongodb/mongo-csharp-driver/releases/tag/v3.13.0) | Stricter input checks, and some updates are rendered differently |
| [3.14.0](https://github.com/mongodb/mongo-csharp-driver/releases/tag/v3.14.0) | Stricter checks of the types that may be read or written as `object` |
| [3.14.1](https://github.com/mongodb/mongo-csharp-driver/releases/tag/v3.14.1) | Redacted connection strings and stricter connection string checks |

Some of them can need work before the update:

- **`PullAll` with a single value** renders `$pullAll` instead of `$pull` since 3.13.0. For embedded documents it then
  removes only exact matches, no longer every element that contains the given fields. Nothing reports the difference.
  Use `PullFilter` if you rely on the old matching.
- **Allowed types:** if you allow types by assembly, reading or writing `object` members can fail until generic
  arguments and array element types are allowed as well. The driver also detects anonymous types more strictly, so
  it can reject types that the default settings allowed before.
- **Connection strings:** `MongoUrl.ToString()` and `MongoUrlBuilder.ToString()` no longer contain the credentials. Keep
  them for logs and diagnostics. Only where you need the full connection string, use `MongoUrl.Url` and
  `MongoUrlBuilder.ToMongoUrl().Url` instead, which still contain the credentials. With 3.14.1, converting a
  `MongoUrl` to a string through its type converter loses them as well; use `MongoUrl.Url`, or driver 3.14.2, which
  fixes the converter. Creating a `MongoUrl` from a string, as configuration binding does, keeps them.
- **Settings as keys:** the `ToString()` results of `MongoClientSettings`, `MongoServerAddress` and `MongoCredential` no
  longer identify a server or user. Don't use them as keys; use the properties you need instead.

If you use the preview prefix, suffix or substring queries of Queryable Encryption, `MongoDB.Driver.Encryption` 3.14.0
matters too, because it removes them. Your application references that package itself, so a Chaos.Mongo update
doesn't change its version. In our test, version 3.13.0 still ran a prefix query with driver 3.14.1, but MongoDB doesn't
document that combination, so test yours. Don't use it in production: MongoDB
[advises against it](https://www.mongodb.com/docs/v8.3/core/queryable-encryption/) for the preview queries, and version
3.13.0 bundles libmongocrypt 1.20.4, which has known vulnerabilities such as
[CVE-2026-114655](https://www.cve.org/CVERecord?id=CVE-2026-114655).

Update the package to 3.14.2 or later, because 3.14.0 and 3.14.1 still bundle a vulnerable libmongocrypt. If your
application references `MongoDB.Driver` directly, raise it to at least the same version. On MongoDB 8.2 or 8.3, you then
need MongoDB 9.0 and new encrypted collections. MongoDB describes
[how to migrate, including existing data](https://www.mongodb.com/docs/manual/release-notes/9.0-compatibility/#queryable-encryption-prefix-suffix-and-substring-public-preview-to-ga-migration).

## Tested server versions

CI runs the test suite against the MongoDB 7.0.x, 8.0.x and 9.0.x lines. The benchmarks target the 8.0.x line and
do not run in CI.
