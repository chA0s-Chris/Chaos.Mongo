# Raise the minimum MongoDB.Driver version to 3.14.1

> Issue: [#383](https://github.com/chA0s-Chris/Chaos.Mongo/issues/383)

## Rationale

With driver 3.9.0 to 3.12.0, transactions are not retried after a write conflict when the application builds `MongoClientSettings` with its constructor ([CSHARP-6257](https://jira.mongodb.org/browse/CSHARP-6257), fixed in 3.13.0). The conflict reaches the caller as a `TimeoutException`, which affects `ExecuteInTransactionAsync`, event store appends and everything else that relies on the driver's retry.

3.13.0 would fix this, but our minimums must also have no known vulnerability, and the driver fixed further CVEs in 3.14.0 and 3.14.1. The lowest version that meets both conditions is 3.14.1.

## Acceptance Criteria

- [x] The `Chaos.Mongo` package that `PackCheck` creates declares `MongoDB.Driver` 3.14.1 as its minimum for both target frameworks. The other packages still get the driver only through their dependency on `Chaos.Mongo`.
- [x] `ExecuteInTransactionAsync` retries and commits after a real write conflict when a custom `IMongoClientSettingsFactory` creates the settings with the `MongoClientSettings` constructor. An integration test covers this. With driver 3.9.0 the same test fails after one attempt with a `TimeoutException` caused by the `WriteConflict`.
- [x] The reason for the minimum in `Directory.Packages.props` names the retry fix and the vulnerabilities, and says why a lower version is not enough.
- [x] `docs/requirements.md` states the new minimum and its reasons. It links the driver's [upgrade guide](https://www.mongodb.com/docs/drivers/csharp/current/reference/upgrade/v3/) and the release notes for 3.13.0, 3.14.0 and 3.14.1, and names the behavior changes applications should review: stricter input checks and changed update rendering (3.13.0), stricter allowed-type checks (3.14.0), and redacted connection strings and stricter connection string checks (3.14.1). It also says how to get the unredacted connection string, and that `MongoDB.Driver.Encryption` 3.14.0, which this minimum doesn't require, removes the encryption previews and what applications on MongoDB 8.2 or 8.3 then need.
- [x] The introduction of `docs/requirements.md` no longer presents the requirements as those of Chaos.Mongo 1.0, whose driver minimum was 3.9.0.
- [x] The Release build has no warnings, and the complete test suite passes with the new minimum and with the latest tested driver.

## Technical Details

- Only the `MongoDB.Driver` minimum changes. `LatestTestedMongoDriverVersion` (3.14.2), `renovate.json` and the CI jobs stay as they are, and so do `src/` code and the public API.
- NuGet audit doesn't report these CVEs yet, so the comment must name 3.14.0 and 3.14.1 as the releases whose CVE fixes raise the minimum above 3.13.0. The Snappier and SharpCompress reasons no longer set the minimum and can go.
- The test belongs in `MongoHelperExtensionsIntegrationTests`. The existing retry test throws a simulated error and uses `FromUrl` settings, so it doesn't catch this bug. The new test needs a real conflict: read in the transaction, change the document outside it on the first attempt only, then update it in the transaction. It asserts two attempts and the final value.
- The conflict must come from a write outside the session, and the test factory must copy the container's servers, credentials, `DirectConnection` and, if the connection string has one, replica set name into a new `MongoClientSettings`. Settings from `FromUrl`, or a clone of them, would hide the bug, because they replace the infinite timeout that the 3.9.0 constructor sets internally.
- The docs also say which changes can need work before the update:
  - `MongoDB.Driver.Encryption` 3.14.0 removed the preview prefix, suffix and substring query types of Queryable Encryption. Applications reference that package themselves, so our minimum doesn't update it. Version 3.13.0 still runs these queries with driver 3.14.1, but MongoDB doesn't document that combination, so applications should test it before relying on it. Once applications on MongoDB 8.2 or 8.3 update the package, they need MongoDB 9.0 and new encrypted collections. The docs link MongoDB's [migration procedure](https://www.mongodb.com/docs/manual/release-notes/9.0-compatibility/#queryable-encryption-prefix-suffix-and-substring-public-preview-to-ga-migration), which also covers keeping existing data.
  - The stricter type checks can make reading or writing `object` members fail in applications that allow types by assembly. The stricter detection of anonymous types can also reject types that the default settings allowed before.
  - Since driver 3.13.0, `PullAll` with a single value renders `$pullAll` instead of `$pull`. For embedded documents it then removes only exact matches, no longer every element that contains the given fields, and nothing reports the difference. Applications that rely on the old matching use `PullFilter`.
- For the redacted connection strings, the docs tell applications that need the credentials to use `MongoUrl.Url` instead of `MongoUrl.ToString()`, and `MongoUrlBuilder.ToMongoUrl().Url` instead of `MongoUrlBuilder.ToString()`. With 3.14.1, converting a `MongoUrl` to a string through its type converter loses them as well. `MongoUrl.Url` avoids this, and driver 3.14.2 fixes the converter. Creating a `MongoUrl` from a string, as configuration binding does, keeps the credentials.
- The docs also warn that the `ToString()` results of `MongoClientSettings`, `MongoServerAddress` and `MongoCredential` no longer identify a server or user, so code must not use them as keys. For the other `ToString()` and validation changes in 3.14.1, the linked upgrade guide is enough.
- The compatibility policy allows raising a minimum in a minor release when needed. `CHANGELOG.md` and the 1.0 migration guide describe the past and stay unchanged.

PR/MR description must include:

- The new minimum, and that 3.13.0 fixes the retry while later CVE fixes raise the minimum to 3.14.1.
- The driver behavior changes that applications get, with links to the [3.13.0](https://github.com/mongodb/mongo-csharp-driver/releases/tag/v3.13.0), [3.14.0](https://github.com/mongodb/mongo-csharp-driver/releases/tag/v3.14.0) and [3.14.1](https://github.com/mongodb/mongo-csharp-driver/releases/tag/v3.14.1) release notes.
