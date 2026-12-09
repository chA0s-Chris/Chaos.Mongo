# Add GridFS support with typed metadata and full session and transaction support

> Issue: [#331](https://github.com/chA0s-Chris/Chaos.Mongo/issues/331)

## Rationale

The driver's `IGridFSBucket<TFileId>` accepts no `IClientSessionHandle`, so GridFS operations cannot take part in a session or transaction. An application cannot upload a file and commit the document that references it atomically, and it cannot replace or delete a file all-or-nothing. The driver API also stores metadata as an untyped `BsonDocument`, offers no way to update it, and always creates indexes on the first upload.

The new package `Chaos.Mongo.GridFS` implements the GridFS storage format and operations on top of `IMongoCollection<T>`. Its deliberate departures from the GridFS specification are listed under "Deviations from the GridFS specification" in Technical Details. With it:

- every operation can use a session;
- metadata is typed;
- the files written stay compatible with the driver and with `mongofiles`.

This stays one issue because the bucket model, the document types, the session contract and the index handling must be designed together, and no part is useful on its own. It is delivered as a stack, so that each concern can be reviewed on its own:

- the foundation;
- the write path;
- index handling on writes;
- the read path;
- the management operations;
- replace;
- the documentation.

The upload layer is checked against the driver's own `GridFSBucket` and `mongofiles` before this package can read files itself.

## Acceptance Criteria

### Layer 1: Foundation

- [x] The new `Chaos.Mongo.GridFS` package builds, packs and is part of `Chaos.Mongo.slnx`.
  - Its minimal README contains registration, one upload and download example, and a link to `docs/gridfs.md`.
  - The new `Chaos.Mongo.GridFS.Tests` project is part of `Chaos.Mongo.slnx` and `tests/Tests.slnf` and runs its fixtures in parallel.
  - `tests/AGENTS.md` (parallel fixtures) and `CODESTYLE.md` (feature-package naming) name the new projects.
- [x] `MongoBuilder.WithGridFS(...)` registers the package and its buckets as described under Registration. Invalid registrations throw the exceptions listed there.
- [x] A registered bucket's read preference, read concern and write concern apply to both of its collections, and default to the database's settings. Unregistered buckets use the database's settings.
- [x] Buckets resolve as described under Registration:
  - `IGridFSBucket<TMetadata>` and `IGridFSBucket<TMetadata, ObjectId>` resolve to the same registered bucket;
  - the provider returns the same instance for both forms;
  - a registered name requested with other type arguments throws;
  - invalid names throw.
- [x] `Files` exposes the files collection as `IMongoCollection<GridFSFile<TMetadata, TFileId>>` with the wire format under Wire format. This holds even when the application registers a renaming convention and `IgnoreIfDefaultConvention(true)`:
  - zero-length files serialize with `length: 0`;
  - unmapped fields written by other drivers do not break reading.
- [x] Resolving a bucket whose files type already has a class map that does not match the pinned wire format throws `InvalidOperationException`. The message names the type and the field, and no database operation runs first.
- [x] `Guid` file IDs round-trip with the `GuidSerializer` handling under Wire format in all three cases:
  - no serializer is registered;
  - the application registered one;
  - the driver resolved a default before `WithGridFS`.
- [x] A typed filter and update on members of `Metadata` through `Files` reads and writes `metadata.<element>`, with and without a session.
- [x] `EnsureIndexesAsync` creates the indexes under Indexes, and so does the configurator of a registered bucket while automatic index creation is on. Both:
  - evaluate all matching chunks indexes, so the result does not depend on which index was created first;
  - record in the index cache whether a committed, non-partial unique chunks index has been confirmed under Indexes;
  - log a warning when none can be confirmed.
- [x] Tests cover registration, resolution, the bucket settings, the files document mapping and index creation.
- [x] On this branch, `bash ./build.sh PackCheck` passes, and `bash ./build.sh Test` passes on Primary, including the coverage gate.

### Layer 2: Upload

- [x] `UploadFromBytesAsync`, `UploadFromStreamAsync` and `OpenUploadStreamAsync` store files that the driver's `GridFSBucket` downloads byte-identically, with the expected length, chunk size, filename, upload date and metadata. This holds for empty files, files that end exactly on a chunk boundary, and files with a partial last chunk. `mongofiles get` in the test container returns such a file byte-identically.
- [x] Unregistered buckets upload with the specification's default chunk size.
- [x] A stream upload inserts its first batch of chunks before it has read more of the source than one chunk plus one batch.
- [x] Each upload returns the stored `GridFSFile`.
  - `IGridFSBucket<TMetadata>` generates the `ObjectId`.
  - An upload stream's `Id` equals the stored file's ID.
  - Explicit `ObjectId.Empty` and `Guid.Empty` IDs are stored exactly, as the files `_id` and as every chunk's `files_id`.
- [x] Input rejected under Upload › Validation throws the exception named there, before the source is read and before any command is sent.
- [x] An upload whose chunk number would exceed `Int32.MaxValue` throws `InvalidOperationException` before writing that chunk.
- [x] With a session, uploads use it for every write. An upload in an aborted transaction leaves no files document and no chunks behind.
- [x] Inside a transaction, the stream retry rule holds:
  - a non-seekable source throws `ArgumentException` before anything is written;
  - when an `ExecuteInTransactionAsync` callback is retried after a transient error, the upload stores exactly the bytes after the source's non-zero starting position, and the stream is back at that position after each pass.
  - a retry-labeled exception from rewinding after a successful source read is reported as a non-retryable `IOException` with the original error as its inner exception.
- [x] A failed write deletes no chunks and reaches the caller unchanged if no rewind is needed or the rewind succeeds. If the operation and rewind both fail, a non-retryable `AggregateException` contains both errors. An upload of a duplicate ID inside `ExecuteInTransactionAsync` surfaces the duplicate-key error and is not retried.
- [x] The upload stream follows the state rules under Upload › Upload stream states:
  - After a failed write, or a write cancelled while in flight, the stream is faulted, and `DisposeAsync` deletes nothing.
  - An abort, including one caused by a cancellation seen before a driver call, cleans up as described under Upload › Clean-up. That includes a bucket with a non-unique chunks index when the ID was generated. A file that already exists under the same ID stays byte-identical.
  - Writes after completion, abort or dispose throw.
  - A stream permanently rejects writes, completion and abort once it detects a transaction change. It stores no files document and skips clean-up. This applies when the bound transaction ends, when another transaction starts, and when an intervening transaction ends while the driver still exposes its identity. Ordinary retryable writes on a session outside a transaction preserve the binding.
  - Its synchronous members behave as described under Synchronous stream members.
- [x] Inside `ExecuteInTransactionAsync`, an upload and a document that references it commit together.
- [x] Tests cover these behaviours.
- [x] On this branch:
  - `bash ./build.sh PackCheck` passes;
  - `bash ./build.sh Test` passes on Primary, including the coverage gate;
  - the CI time budget under Stack Design holds.

### Layer 3: Lazy indexes

- [x] The lazy check under Indexes runs before the first upload per service provider while automatic index creation is enabled:
  - an empty files collection gets its indexes;
  - a populated registered bucket also gets its indexes;
  - a populated unregistered bucket gets a warning instead.

  Turning automatic creation off, globally or per bucket, skips index creation. Unregistered buckets follow the global setting.
- [x] Uploads with a caller-supplied ID are confirmed as described under Upload › Caller-supplied IDs:
  - with automatic index creation off and indexes created beforehand, the upload succeeds without sending `createIndexes`;
  - on a bucket without a non-partial unique chunks index, the upload throws `InvalidOperationException` before writing, while an upload with a generated `ObjectId` succeeds;
  - with a unique index, a duplicate-ID upload run to completion fails and the original file stays byte-identical;
  - a non-empty upload that reuses the ID of a stored zero-length file throws before writing, and the bucket's raw chunk count does not change.
- [x] Inside `ExecuteInTransactionAsync`, a callback that first writes another document and then uploads to a new, unregistered bucket commits both writes after at least one retry of the callback.
- [x] Inside a transaction that has already read an existing, empty, index-less files collection, an upload throws the `InvalidOperationException` described under Indexes, saying that the indexes must exist first. The `createIndexes` command carries `maxTimeMS: 5000`.
- [x] Inside an acknowledged transaction, an upload to a bucket registered with `w: 0` that still needs its indexes succeeds, and the indexes exist afterwards.
- [x] Tests cover these behaviours.
- [x] On this branch:
  - `bash ./build.sh PackCheck` passes;
  - `bash ./build.sh Test` passes on Primary, including the coverage gate;
  - the GridFS test project also passes with `CHAOSMONGO_MONGODB_IMAGE=MinimumSupported` and with `CHAOSMONGO_MONGODB_IMAGE=Latest`, without any test starting its own container;
  - the CI time budget under Stack Design holds.

### Layer 4: Download

- [x] `DownloadAsBytesAsync`, `DownloadToStreamAsync`, `OpenDownloadStreamAsync` and their by-name variants return the exact content of files written by this package, by the driver's `GridFSBucket` and by `mongofiles put` in the test container. This includes files whose length is an exact multiple of the chunk size.
- [x] `DownloadToStreamAsync` writes to its destination before it fetches the last batch of chunks.
- [x] Zero-length files download as empty content without querying the chunks collection, including files with one empty chunk written by older drivers.
- [x] Legacy files download correctly. This includes a files document without `filename`, and one whose `length` and `chunkSize` are integral `Int32` or `Double` values.
- [x] A full read throws `GridFSCorruptFileException` for every check in the validation table, including:
  - a missing, fractional or out-of-range `length` or `chunkSize`;
  - a chunk whose `data` is a string;
  - chunks out of order.
- [x] By-name downloads follow the specification's revision numbering. An unknown filename and a missing revision both throw `GridFSFileNotFoundException`, with distinct messages.
- [x] The download stream is read-only and seekable, exposes the `GridFSFile`, and its synchronous members behave as described under Synchronous stream members.
  - Reads after any seek return the correct bytes.
  - After a seek past a missing chunk, reading later chunks returns their bytes. Reading through the missing chunk throws `GridFSCorruptFileException`.
- [x] Full reads detect a changed file as described under Download and validation › Concurrent changes:
  - a full download from the primary throws `GridFSFileChangedException` when `Files` changes the file's `uploadDate`, `length` or `chunkSize` between chunk batches;
  - a download in a snapshot session returns the original bytes.
- [x] `DownloadAsBytesAsync` throws before reading any chunks when the file is larger than `Array.MaxLength` or than the given maximum length.
- [x] A missing file throws `GridFSFileNotFoundException`. For a bucket whose `TFileId` is `BsonValue`, a download with a `BsonRegularExpression` ID whose pattern matches an existing file's string ID also throws `GridFSFileNotFoundException`.
- [x] An ID that serializes to BSON undefined throws `ArgumentException` before any database command.
- [x] With a session, downloads use it for every read. Inside a transaction, they see the transaction's uncommitted uploads.
- [x] Tests cover these behaviours.
- [x] On this branch, `bash ./build.sh PackCheck` passes, and `bash ./build.sh Test` passes on Primary, including the coverage gate.

### Layer 5: Management

- [x] `DeleteAsync` removes the files document and all of its chunks. For an unknown ID, it throws `GridFSFileNotFoundException` without deleting any chunks.
- [x] `RenameAsync` changes the filename. For an unknown ID, it throws `GridFSFileNotFoundException`.
- [x] `DeleteAsync` and `RenameAsync` with a `BsonRegularExpression` ID throw `GridFSFileNotFoundException`. The file whose string ID matches the pattern stays unchanged, and so do its chunks.
- [x] On a chunks collection with a case-insensitive default collation, deleting a string ID leaves the chunks of an ID that differs only in case untouched.
- [x] `DeleteOrphanedChunksAsync` deletes the chunks of an ID that has no files document, and deletes nothing when one exists. On a bucket with a non-primary read preference, it checks for the files document on the primary.
- [x] `RenameAsync`, `DeleteAsync` and `DeleteOrphanedChunksAsync` reject IDs that serialize to BSON undefined with `ArgumentException` before any database command.
- [x] Downloads, `RenameAsync`, `DeleteAsync` and `DeleteOrphanedChunksAsync` on a bucket without indexes create no indexes.
- [x] `DropAsync`:
  - drops the files collection and then the chunks collection, using the session when one is given and the effective write concern for both commands, which is checked with a command listener;
  - throws `InvalidOperationException` before dropping anything when the session is in a transaction.

  After `DropAsync`, whether it succeeded or not, the next upload checks the indexes again, even when an index check overlaps the drop.
- [x] `DeleteAsync`, `RenameAsync`, `DeleteOrphanedChunksAsync` and `DropAsync` throw `InvalidOperationException` before their first change when the effective write concern is unacknowledged.
- [x] A delete inside an aborted transaction leaves the file readable.
- [x] A round trip without a session against a standalone `mongod` succeeds. This is checked once by hand, and the result is noted in the layer's commit message.
- [x] Tests cover these behaviours.
- [x] On this branch, `bash ./build.sh PackCheck` passes, and `bash ./build.sh Test` passes on Primary, including the coverage gate.

### Layer 6: Replace

- [x] `ReplaceFromBytesAsync` and `ReplaceFromStreamAsync`:
  - throw `InvalidOperationException` unless the session is in a transaction;
  - throw `GridFSFileNotFoundException` for an unknown ID;
  - follow the stream retry rule, including the non-retryable `IOException` for a retry-labeled rewind-only failure;
  - reject input as in Upload › Validation, before reading the source or sending any command.

  Inside a transaction, they replace the content under the same ID all-or-nothing: an aborted transaction leaves the previous content readable.
- [x] The first replace per service provider runs the lazy index check under Indexes, like an upload.
- [x] A committed replace that changes the number of chunks stores the new content. A download in a new session returns:
  - the new bytes and the exact new chunk count;
  - the same ID and filename;
  - the chunk size from the options or the bucket default;
  - the metadata given in the options, or the previous metadata when the options carry none.
- [x] A source failure while a replace is staging leaves the previous content readable and the caller's transaction usable. A later commit persists the callback's other writes.
- [x] A failed driver call while staging skips clean-up. It is rethrown unchanged if a rewind is unnecessary or succeeds. If the operation and rewind both fail, a non-retryable `AggregateException` contains both errors.
- [x] A failure in the destructive phase that the caller catches leaves the previous content readable, and commits none of the callback's writes.
- [x] A full download that overlaps a committed replace throws `GridFSFileChangedException`. This holds for a replace with the same length under a fixed `TimeProvider`, and for one that changes the chunk count.
- [x] Tests cover these behaviours.
- [x] On this branch:
  - `bash ./build.sh PackCheck` passes;
  - `bash ./build.sh Test` passes on Primary, with at least 90% line coverage for `Chaos.Mongo.GridFS` and at least 95% overall;
  - `bash ./build.sh Test` also passes with `CHAOSMONGO_MONGODB_IMAGE=Latest` and with `--use-latest-tested-mongo-driver`;
  - the CI time budget under Stack Design holds.

### Layer 7: Documentation

- [x] `src/Chaos.Mongo.GridFS/README.md` is completed, and a new `docs/gridfs.md` covers:
  - registration, resolution and the bucket settings;
  - an example that filters and updates a metadata member through `bucket.Files` with the caller's session;
  - the rules under "Sessions and transactions", the stream retry rule and large files;
  - the rules under "Indexes", including the 5-second limit, the required permissions and the operational boundaries;
  - the clean-up and cancellation rules, orphaned chunks and `DeleteOrphanedChunksAsync`;
  - the replace rules, including that a failure in the destructive phase aborts the caller's transaction, and that replace on sharded buckets is untested;
  - every item of "Deviations from the GridFS specification";
  - the differences from the driver:
    - `DisposeAsync` before `CompleteAsync` discards the upload, so wrappers need `leaveOpen: true`;
    - the synchronous stream members;
    - the clashing type names;
  - the `GuidSerializer` handling.
- [x] These places include the new package:
  - the intro, installation, package and documentation sections of the root `README.md`;
  - `SECURITY.md`;
  - `docs/getting-started.md`;
  - the "Related packages" section of `src/Chaos.Mongo/README.md`;
  - `docs/production-checklist.md` (which indexes are created and when);
  - `docs/index-management.md` (a link to the GridFS index rules);
  - `docs/requirements.md` (GridFS transactions need a replica set or a sharded cluster; operations without a transaction also work on a standalone server);
  - the collections table in `docs/configuration.md`;
  - `docs/transactions.md`;
  - `docs/testing.md` (test doubles for `GridFSFile`);
  - `docs/compatibility-policy.md` (the index names `filename_1_uploadDate_1` and `files_id_1_n_1` become contract);
  - the project overview in `src/AGENTS.md`.
- [x] On this branch, `bash ./build.sh PackCheck` passes.

## Technical Details

### Package and naming

- **Project.** New project `src/Chaos.Mongo.GridFS`, modelled on `Chaos.Mongo.Outbox`:
  - it references `Chaos.Mongo`;
  - it has `PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt`;
  - it packs a `README.md`;
  - it declares `InternalsVisibleTo` for the tests, without the Outbox's `DynamicProxyGenAssembly2` grant.
- **Tests project.** It follows `Chaos.Mongo.Outbox.Tests`: its own replica-set `MongoDbTestContainer`, assembly setup, parallel fixtures and `TestDatabases` naming.
- **Layering.** Each layer adds only its own interface members and `PublicAPI.Unshipped.txt` entries, with no stubs for later layers.
- **Naming.** Types use `GridFS` casing, following the two-letter acronym rule. They follow the feature-package rule in `CODESTYLE.md`, without a `Mongo` prefix.
- **Clash with the driver.** Several names also exist in `MongoDB.Driver.GridFS`, such as `IGridFSBucket<T>`, `GridFSFileNotFoundException` and `GridFSDownloadStream`. The clash only matters when a file imports both namespaces, and a using alias resolves it. If ReSharper reports `InconsistentNaming` for `GridFS`, add `FS` to the abbreviations in `Chaos.Mongo.slnx.DotSettings`.
- **Overloads.** The analyzers reject multiple public overloads with optional parameters (RS0026 and RS0027), and their warnings fail CI. New API adds no suppressions.
  - Each operation gets its own name, as in the driver.
  - The session is an optional `IClientSessionHandle? session = null` parameter, as in `IMongoMigration.ApplyAsync`.
  - The upload methods without an `id` parameter are declared on the derived `IGridFSBucket<TMetadata>`. RS0026 allows this because it only compares overloads within the declaring type.
  - `WithBucket<TMetadata>` and `WithBucket<TMetadata, TFileId>` each have an overload with only the bucket name, for the default settings, and one with a required, non-nullable `configure`.

### Public contract (illustrative)

```csharp
public interface IGridFSBucket<TMetadata, TFileId>
    where TMetadata : class
    where TFileId : notnull
{
    String BucketName { get; }
    IMongoCollection<GridFSFile<TMetadata, TFileId>> Files { get; }

    Task<GridFSFile<TMetadata, TFileId>> UploadFromBytesAsync(TFileId id, String filename, ReadOnlyMemory<Byte> content, GridFSUploadOptions<TMetadata>? options = null, IClientSessionHandle? session = null, CancellationToken cancellationToken = default);
    Task<GridFSFile<TMetadata, TFileId>> UploadFromStreamAsync(TFileId id, String filename, Stream source, /* same tail */);
    Task<GridFSUploadStream<TMetadata, TFileId>> OpenUploadStreamAsync(TFileId id, String filename, /* same tail */);

    Task<Byte[]> DownloadAsBytesAsync(TFileId id, Int64? maximumLength = null, IClientSessionHandle? session = null, CancellationToken cancellationToken = default);
    Task DownloadToStreamAsync(TFileId id, Stream destination, /* session, ct */);
    Task<GridFSDownloadStream<TMetadata, TFileId>> OpenDownloadStreamAsync(TFileId id, /* session, ct */);
    // DownloadAsBytesByNameAsync, DownloadToStreamByNameAsync, OpenDownloadStreamByNameAsync take (String filename, Int32 revision = -1, ...)

    Task DeleteAsync(TFileId id, /* session, ct */);
    Task<Int64> DeleteOrphanedChunksAsync(TFileId id, /* session, ct */);   // number of chunks deleted
    Task RenameAsync(TFileId id, String newFilename, /* session, ct */);
    Task<GridFSFile<TMetadata, TFileId>> ReplaceFromBytesAsync(IClientSessionHandle session, TFileId id, ReadOnlyMemory<Byte> content, GridFSUploadOptions<TMetadata>? options = null, CancellationToken cancellationToken = default);
    Task<GridFSFile<TMetadata, TFileId>> ReplaceFromStreamAsync(IClientSessionHandle session, TFileId id, Stream source, /* options, ct */);
    Task DropAsync(IClientSessionHandle? session = null, CancellationToken cancellationToken = default);
    Task EnsureIndexesAsync(CancellationToken cancellationToken = default);
}

public interface IGridFSBucket<TMetadata> : IGridFSBucket<TMetadata, ObjectId>
    where TMetadata : class
{
    // UploadFromBytesAsync, UploadFromStreamAsync and OpenUploadStreamAsync without the id parameter; the ObjectId is generated.
}

public interface IGridFSBucketProvider
{
    IGridFSBucket<TMetadata> GetBucket<TMetadata>(String bucketName) where TMetadata : class;
    IGridFSBucket<TMetadata, TFileId> GetBucket<TMetadata, TFileId>(String bucketName) where TMetadata : class where TFileId : notnull;
}

services.AddMongo(...)
        .WithGridFS(gridFS => gridFS.WithAutomaticIndexCreation(true)                 // global default: true
                                    .WithBucket<InvoiceAttachment>("invoiceAttachments", bucket => bucket.WithChunkSize(1024 * 1024)
                                                                                                       .WithWriteConcern(WriteConcern.WMajority))
                                    .WithBucket<Scan, Guid>("scans", bucket => bucket.WithAutomaticIndexCreation(false)
                                                                                     .WithReadPreference(ReadPreference.SecondaryPreferred)));
```

- **`GridFSFile<TMetadata, TFileId>`** (new) has public `init` setters, so applications can build test doubles. Its members are `Id`, `Filename` (`String?`, because legacy files may lack it), `Length` (`Int64`), `ChunkSizeBytes` (`Int32`), `UploadDateUtc` and `Metadata` (`TMetadata?`).
- **`GridFSUploadOptions<TMetadata>`** (new) carries `Metadata` and an optional `ChunkSizeBytes`.
- **Stream types.** `GridFSUploadStream<…>` and `GridFSDownloadStream<…>` (new) are abstract classes with internal implementations, as in the driver.
  - The upload stream is write-only. It has an `Id` property, set when the stream is opened, plus `CompleteAsync()`, which returns the stored file, and `AbortAsync()`.
  - The download stream is read-only and seekable, and has a `File` property.
- **Exceptions.** `GridFSException` (new) is the base of `GridFSFileNotFoundException`, `GridFSCorruptFileException` and `GridFSFileChangedException`.
- **Synchronous stream members.** Synchronous APIs stay out of scope:
  - `Read` and `Write` throw `NotSupportedException`;
  - `Flush` and `FlushAsync` do nothing, so asynchronous writers such as `StreamWriter.WriteAsync`/`FlushAsync`, `GZipStream` and `JsonSerializer.SerializeAsync` work;
  - `Seek`, `Position` and `Length` work synchronously, because they do no I/O;
  - only `DisposeAsync` can clean up an unfinished upload stream; a synchronous `Dispose` closes it without clean-up and logs a warning.

### Registration

- **Entry point.** The package and its buckets are only available after `WithGridFS(...)`. Its `configure` argument is optional, so `WithGridFS()` alone enables unregistered buckets.
- **Bucket options.** A registration takes:
  - a name;
  - the metadata type and an `ObjectId` or caller-chosen file ID type;
  - optionally a chunk size, the automatic index creation setting, a read preference, a read concern and a write concern.
- **Type pairs.** A metadata and file ID type pair can be registered for one bucket only, so that the type alone resolves the injected interface.
- **Provider.** It caches one thread-safe singleton bucket per name and type arguments.
  - A registered name returns that bucket.
  - For a bucket with `ObjectId` IDs, `GetBucket<T>(name)` and `GetBucket<T, ObjectId>(name)` return the same instance.
  - A registered name requested with other type arguments throws `InvalidOperationException`.
  - Unregistered names can be used with any type arguments.
- **Validation.**
  - Bucket names that are empty, contain `$` or `\0`, are `system`, or start with `system.` throw `ArgumentException`, both at registration and in provider lookups. Other namespace errors come from the server.
  - Chunk sizes outside 1 byte to 15 MiB (15,728,640 bytes) throw `ArgumentOutOfRangeException`, at registration, in upload options and on replace. The limit keeps a chunk document well below the 16 MiB BSON limit.
  - Duplicate bucket names, a type pair registered twice and a second `WithGridFS` call throw `InvalidOperationException`.
- **Defaults.** Buckets use `IMongoHelper.Database` and the collections `{bucketName}.files` and `{bucketName}.chunks`. Unregistered buckets use the specification's default chunk size of 261,120 bytes and the database's read preference, read concern and write concern.
- **Effective write concern.**
  - Outside a transaction, it is the collection's write concern. `DropAsync` applies it explicitly to the database handle that sends both drop commands, because the driver would otherwise use the database's write concern.
  - Inside a transaction, it is the transaction's write concern: from the transaction options, then the session defaults, then the client. The driver refuses to start a transaction with an unacknowledged write concern, so inside a transaction it is always acknowledged.
  - Operations that write outside a transaction reject an unacknowledged effective write concern with `InvalidOperationException` before their first change, because duplicate-key and not-found outcomes cannot be reported without acknowledgement.
- **Logging and time.** Both come from DI: `ILogger<T>` with a `NullLogger` fallback, and the `TimeProvider` that the core package registers. Upload dates are truncated to milliseconds, so the returned file equals the stored one.
- **Deviations from the issue sketch:**
  - Buckets are resolved through DI and `IGridFSBucketProvider`, not through `IMongoHelper.GetBucket<TMetadata>()`. The core package cannot reference this package, and an extension method could not reach the shared index cache, the settings and the logger.
  - Sessions are an optional trailing parameter instead of session overloads.
  - Registration uses the nested `WithGridFS(gridFS => gridFS.WithBucket<…>(…))` instead of a `WithGridFsBucket<T>` call on `MongoBuilder`.

### Wire format

- **Element names.** Files documents use `_id`, `length`, `chunkSize`, `uploadDate`, `filename` and `metadata`. Chunks documents (an internal type) use `_id` (`ObjectId`), `files_id`, `n` and `data` (binary subtype 0).
- **Class maps.** They follow `OutboxSerializationSetup`, but also pin `SetIgnoreIfDefault(false)` and explicit serializers for `_id`, `length`, `chunkSize`, `uploadDate`, `files_id`, `n` and `data`. The application's conventions therefore cannot change the wire format, while the files type still supports typed LINQ filters and updates through `Files`.
  - On read, unknown elements are ignored. `metadata` is omitted when it is null.
  - The class maps of a closed type pair are registered under a lock when the first bucket of that pair is created, whether it is registered or not. This follows `MongoSerializationSetup.RegisterQueueItemClassMap<TPayload>()`.
  - An existing class map that does not match is rejected, as `MongoEventStoreSerializationSetup` does.
- **IDs.**
  - The serializer for `TFileId` is resolved once and applied identically to `_id` and `files_id`.
  - The files collection used for inserts sets `AssignIdOnInsert = false`, and `_id` is written even when it holds a default value.
  - `IGridFSBucket<TMetadata>` generates its `ObjectId` before writing the first chunk.
  - Every command that embeds a caller-supplied ID filters `_id` or `files_id` with `$eq`, using the simple (binary) collation. A chunks filter also requires a present `files_id` equal to the entire BSON ID. BSON null is a valid ID and remains distinct from a missing field.
- **`Guid` IDs.**
  - `WithGridFS` tries to register a `GuidSerializer` with `GuidRepresentation.Standard`, as `MongoEventStoreSerializationSetup.EnsureGuidSerializer()` does, and keeps any serializer that already exists.
  - The `_id` and `files_id` members use the registry's `Guid` serializer only when it has a specified representation, and otherwise their own Standard `GuidSerializer`.
- **Metadata.** Metadata is mapped by the application's own class maps and conventions. Files whose metadata cannot be deserialized fail with the driver's serialization exception.
- **`length` and `chunkSize` on download.** Downloads read both as raw BSON values, and require them to be present, integral and in range before validating.

### Sessions and transactions

- **Transaction binding.** When an upload stream is opened, it records whether the session is in a transaction and the latest transaction number still exposed by the driver. Once GridFS detects a change, `WriteAsync`, `CompleteAsync` and `AbortAsync` throw `InvalidOperationException`, and `DisposeAsync` skips clean-up. The driver can discard the identity of a completed transaction when it sends a later command. An idle session can therefore start and finish a transaction between checks without GridFS detecting it. Callers must leave the session's transaction state unchanged for the lifetime of the stream.
- **Download streams.** A download stream uses its session for later reads and must not outlive that session. One opened inside a transaction must finish its reads and seeks before the transaction ends.
- **Stream retry rule.** `ExecuteInTransactionAsync` runs its callback again after transient errors. When `session.IsInTransaction` is true, `UploadFromStreamAsync` and `ReplaceFromStreamAsync` require `CanSeek` and restore the starting position afterwards, so a retried callback reads the same content. `DownloadToStreamAsync` writes its content again on a retry.
- **Hand-managed transactions.** With a transaction managed by hand, an upload can return normally and `CommitTransactionAsync` throws instead.
- **Consistent reads.** Readers that need a consistent view while replaces run use a snapshot session or a transaction with snapshot read concern; they read the original version. On buckets with a secondary read preference, a read right after a write should use a causally consistent session or the primary. Writing the files document last guarantees complete files only for reads from one member.
- **Large files.** Large files do not belong in a transaction: the 60-second default transaction lifetime and the server's cache limit (`TransactionTooLargeForCache`) make large transactional uploads fail.

### Upload

- **Validation.** Rejected input throws before the source is read and before any command is sent:
  - a file ID that serializes to a BSON array, regular expression or undefined value throws `ArgumentException`;
  - a file ID that serializes to a BSON timestamp with both the timestamp and increment zero throws `ArgumentException`.
    MongoDB preserves that value in `_id` and replaces it in `files_id`, which would disconnect the chunks from the file;
  - a document ID with dollar-prefixed fields that MongoDB forbids inside `_id` throws `ArgumentException`. Valid DBRef fields are accepted.
  - metadata that does not serialize to a BSON document throws `ArgumentException`;
  - an out-of-range `ChunkSizeBytes` throws `ArgumentOutOfRangeException`;
  - outside a transaction, an unacknowledged effective write concern throws `InvalidOperationException`.

  Chunk-number arithmetic is checked.
- **Order.** Chunks are written first and the files document last. Zero-length files have no chunks.
- **Memory.** Stream uploads and downloads hold at most one chunk plus one batch in memory. A batch holds at most 16 chunks and at most 16 MiB of chunk data, but always at least one chunk.
- **Upload stream states:**
  - **Faulted.** Any failed driver call faults the stream, including a call that received the cancellation token and was cancelled while in flight. A faulted stream raises the original error without clean-up, accepts no further writes, and does nothing on dispose.
  - **Aborted.** A stream that is not faulted is aborted by `AbortAsync`, by an asynchronous dispose before completion, by a cancellation the package's own check sees before a driver call, or by an error from the source stream.
  - **Completing.** Completion closes the stream to further writes. An error from the clock or result deserialization aborts the upload and attempts normal clean-up. Clean-up failures are logged and the original error is rethrown.
  - **Closed.** After `CompleteAsync`, `AbortAsync` or `DisposeAsync`, both `WriteAsync` and a second `CompleteAsync` throw: `InvalidOperationException`, or `ObjectDisposedException` after dispose.
- **Clean-up.** An abort deletes by `files_id` with `$eq`, in the caller's session, when this upload inserted its first chunk and either the chunks index is confirmed unique and not partial, or this upload generated the ID. Older orphaned chunks with `n ≥ 1` under the same ID may be removed too, which is harmless. Otherwise the abort deletes nothing and logs a warning that orphans remain.
  - Outside a transaction, the clean-up uses its own non-cancelled token.
  - `AbortAsync` raises clean-up failures; `DisposeAsync` only logs them.
  - A clean-up failure never replaces the source stream's error.
- **Caller-supplied IDs.** An upload with a caller-supplied ID needs two checks before its first chunk:
  - **Index check.** It requires a non-partial unique chunks index, confirmed from the index cache. On a cache miss, it runs a read-only `listIndexes` outside the session, even when automatic index creation is off, and caches the result under the generation rule. Without that index it throws `InvalidOperationException` before writing.
  - **Existing file check.** It reads from the primary with the local read concern, or in the caller's transaction, whether a files document with that ID exists, and throws `InvalidOperationException` if one does. This also catches stored zero-length files, which have no chunk 0. A concurrent upload with the same ID can still race between this check and the files insert; the unique index catches that race unless the existing file is empty.

  Generated `ObjectId`s cannot collide.

### Indexes

- **Required indexes.** `{ filename: 1, uploadDate: 1 }` on the files collection and a unique `{ files_id: 1, n: 1 }` on the chunks collection. Missing ones are created under the names `filename_1_uploadDate_1` and `files_id_1_n_1` with the simple collation, so they match how IDs are compared even on collections with another default collation. They use the bucket's write concern when that is acknowledged, and `WriteConcern.Acknowledged` otherwise.
- **Matching existing indexes.** Existing indexes are matched by their keys after `listIndexes`, comparing key values numerically. All matching chunks indexes are evaluated. A committed, non-partial unique index confirms uniqueness. On standalone servers, sharded and load-balanced deployments, with Stable API strict mode, and in the `local` database, GridFS lists indexes with the driver's managed cursor and verifies readiness with a query hint. Caller-supplied IDs on those paths require a visible matching unique index because a hidden index cannot be hinted. The readiness hint can require `find` access on the chunks collection. A matching unique index build is checked again on the next use until it commits or fails. Matching indexes that are non-unique or partial are kept. `MongoIndexManagerExtensions.CreateOneOrUpdateAsync` is not used, because it drops and recreates conflicting indexes.
- **Cache.** A DI singleton per service provider, keyed by database and bucket name, records the checked buckets and whether a non-partial unique chunks index exists.
  - Each entry carries a generation. A result is recorded only if the generation is unchanged since the check started. `EnsureIndexesAsync` also raises the generation when it records, so a lazy check that overlaps it cannot replace its result.
  - `DropAsync` raises the generation before and after dropping.
  - A failed check raises its error and is not cached.
- **Lazy check.** It runs before the first upload or replace while the cache has no valid entry, and never before reads, renames or deletes.
  - It runs without the caller's session, because `listIndexes` is not allowed in a multi-document transaction.
  - It decides whether the files collection is empty by reading from the primary.
  - With automatic creation on, it creates missing indexes on empty collections. On populated collections, it creates them only for registered buckets, because registering a bucket is a deliberate choice; unregistered buckets get a warning instead.
  - With automatic creation off, the check is read-only. On hint-based paths it can also read from the chunks collection to verify readiness.
  - It also applies to registered buckets when `MongoOptions.RunConfiguratorsOnStartup` is `false`, which is its default.
- **Explicit creation.** `EnsureIndexesAsync` and the configurator create missing indexes regardless of documents.
- **Permissions.** Checking indexes requires `listIndexes` and may require `find` on the chunks collection for the readiness hint. Creating indexes needs `createIndex`.
- **Collections created during a transaction.** If the check creates the collections after the caller's transaction has started, a write or the commit may fail with an error labelled `TransientTransactionError`. On 7.0, 8.0 and 9.0 the commit fails with `WriteConflict` (code 112), and `ExecuteInTransactionAsync` retries it. If the Layer 3 test fails because a server does not label that error as transient, stop and refine the plan instead of working around it.
- **Waiting on the caller's transaction.** If the caller's transaction has already touched an *existing* files collection, `createIndexes` outside the session waits for that transaction to end. Inside a transaction, index creation therefore sends `maxTimeMS: 5000`. The resulting `MaxTimeMSExpired` (code 50) becomes an `InvalidOperationException` saying that the bucket's indexes must exist before a transaction uses it. A collection that does not exist yet takes the path above instead.
- **Operational boundaries.**
  - The cache covers one service provider. Dropping a bucket that other processes still write to requires them to pause until `EnsureIndexesAsync` has recreated and refreshed the indexes.
  - Deletes outside a transaction and the reuse of the same ID must be serialized by the application.

### Download and validation

| Checked (a failure throws `GridFSCorruptFileException`) | Trusted |
| --- | --- |
| `length` and `chunkSize` present and integral; `length` ≥ 0; `chunkSize` > 0; lastN = ⌈length / chunkSize⌉ − 1 ≤ `Int32.MaxValue` | File content (no checksum; MD5 is neither computed nor checked) |
| For non-empty files, chunks are read sorted by `n`; `n` = 0…lastN is contiguous; a missing, extra or out-of-order chunk is an error | `uploadDate`, `filename` and metadata values |
| Every chunk's `data` is BSON binary, checked on the raw value before conversion; every chunk except the last is `chunkSize` bytes; the last is `length − (lastN × chunkSize)` bytes | The maximum chunk document size, which the server enforces |
| By name: an unknown filename and an out-of-range revision throw `GridFSFileNotFoundException` with distinct messages instead | |

- **Full reads.** `DownloadAsBytesAsync`, `DownloadToStreamAsync` and a download stream read to the end are full reads. A full read validates every chunk and detects extra chunks. A read after a seek validates only the chunks it reads.
- **Concurrent changes.** A full read reads the files document again in the same session, after the last chunk and before it reports corruption. If `uploadDate`, `length` or `chunkSize` changed, it throws `GridFSFileChangedException` instead. The guarantee holds for reads from the primary. Snapshot reads see one version and so never observe a change.
- **Zero-length files.** The chunks collection is not queried.
- **Size limits.** A file too large for `DownloadAsBytesAsync` throws `InvalidOperationException`, and a non-positive `maximumLength` throws `ArgumentOutOfRangeException`.
- **Revisions.** By-name revisions sort by `uploadDate`, then `_id`: ascending for revisions ≥ 0, descending for negative ones.

### Management

- **Delete.** `DeleteAsync` deletes the files document first, then the chunks. When the files document is not found, it throws without touching any chunks, because they could belong to an upload in progress.
- **Orphaned chunks.** `DeleteOrphanedChunksAsync` checks for a files document with that ID: on the primary with the local read concern outside a transaction, and through the transaction's view inside one. Only when none exists does it delete the chunks by `files_id` with `$eq` and return how many it deleted.
  - It is documented as unsafe while an upload with the same ID is running.
  - Callers that need to recover orphans supply their own `ObjectId` or use an upload stream's `Id`.
- **Drop.** `DropAsync` drops the files collection before the chunks collection. It rejects a session that is in a transaction.

### Replace

`ReplaceFrom…Async` requires an active transaction and keeps the ID and filename.

- **Staging phase.** It writes all new chunks under a temporary `files_id`, a fresh `ObjectId`.
  - On a source error or cancellation seen before a driver call, it deletes temporary chunks in the original active transaction and rethrows. If the transaction changed after staging writes, it logs the staging ID and leaves any committed chunks for orphan recovery.
  - A failed driver call skips clean-up because the server has already aborted the transaction or its state is unknown. If rewinding also fails, the operation throws a non-retryable `AggregateException` containing the driver and rewind errors.
- **Destructive phase.** It deletes the old chunks, then promotes the temporary chunks with one `updateOne` per chunk, filtered on the full `{ files_id, n }`. Per-chunk updates also change shard keys correctly. Then it updates the files document:
  - `$set` on `length`, `chunkSize` and `uploadDate`;
  - `$set` on `metadata` when the options provide it; otherwise the stored metadata is kept, so a replace cannot clear metadata;
  - `$unset` on `md5`;
  - other fields, such as `contentType` and `aliases`, are kept.

  This phase ignores the cancellation token. On any failure, the replace aborts the caller's transaction before rethrowing.
- **Values.** The chunk size comes from the options or the bucket default. `uploadDate` becomes the later of now and the previous `uploadDate` plus 1 ms, so every replace changes it.
- **Cost.** Each chunk is written twice, which is acceptable for the small and medium files replace targets.

### Deviations from the GridFS specification

- **Abort clean-up.** An abort deletes chunks only when a confirmed non-partial unique chunks index exists or the ID was generated by this upload. Otherwise it logs a warning. The specification says chunks MUST be deleted.
- **Clean-up on dispose.** `DisposeAsync` logs clean-up failures instead of raising them. A stream bound to a changed transaction state does nothing on dispose.
- **Index creation before writes.**
  - Turning automatic index creation off skips index creation before writes.
  - Registered buckets get indexes even when populated.
  - The check runs only before uploads and replaces.
- **Caller-supplied IDs** require a unique chunks index and no existing files document.
- **Not supported:** `timeoutMS`, `delete_by_name`, `rename_by_name` and MD5.

### Test setup

- **Isolated processes.** Process-global serializer and convention cases run in `IsolatedConventionTestProcess`, one case per process.
- **Command listener.** A command listener on the test client verifies sent commands and options:
  - that nothing is sent for rejected input;
  - `maxTimeMS`;
  - write concerns;
  - primary reads.
- **Interleaving.** A recording source stream and destination stream check the interleaving for bounded memory.
- **Overlaps and faults.** Internal hooks pause between steps, for example between download batches or during an index check. They also inject failures into the replace phases and set the starting chunk number for the `Int32` overflow.
- **Forced retries.** They use the labelled `MongoException` pattern of `MongoHelperExtensionsIntegrationTests`.

### Out of scope

- `BsonDocument` metadata.
- Downloads into `IBufferWriter<byte>` or a caller-owned `Memory<byte>`.
- Uploads from a stream factory.
- Synchronous APIs.
- Metrics.
- Integration with the outbox or the event store.
- Testing on sharded clusters.

### Stack Design

Every code layer is verified locally with `bash ./build.sh PackCheck` and `bash ./build.sh Test`, including the coverage gate. Hosted CI also runs for every PR of the native stack: GitHub runs `pull_request` workflows that target `main` for all PRs in a stack, evaluated against the stack base.

**CI time budget.** It applies to Layers 2, 3 and 6. On Primary, the slowest `bash ./build.sh Test --test-framework <framework>` run across the target frameworks is timed. The duration is written into the comment above the `ci` job's `timeout-minutes`. The `timeout-minutes` of the `ci` and `latest-driver` jobs stay at least three times that duration, rounded up.

1. `0331-add-gridfs-support-with-typed-metadata-foundation`: the package, registration, resolution, the bucket settings, the files and chunks types, explicit index creation and the index cache.
2. `0331-add-gridfs-support-with-typed-metadata-upload`: the write path with sessions, the retry rule, the upload stream states and abort clean-up. Depends on the foundation. Tests create indexes with `EnsureIndexesAsync`, and use the driver's `GridFSBucket` and `mongofiles` as readers.
3. `0331-add-gridfs-support-with-typed-metadata-lazy-indexes`: the lazy index check, the caller-supplied-ID checks, the 5-second limit and the first-upload transaction tests. Depends on upload.
4. `0331-add-gridfs-support-with-typed-metadata-download`: the read path, revisions, validation and the detection of concurrent changes. Depends on lazy-indexes. Also verified against files written by the driver and `mongofiles`.
5. `0331-add-gridfs-support-with-typed-metadata-management`: delete, orphaned-chunk clean-up, rename and drop. Depends on download.
6. `0331-add-gridfs-support-with-typed-metadata-replace`: the two-phase replace and its transaction tests. Depends on management.
7. `0331-add-gridfs-support-with-typed-metadata-docs`: the package README, `docs/gridfs.md` and the repository-wide package lists. Depends on the complete API.

PR/MR description must include:

- Layers 1–6: a note that no release may be cut before the top layer of the stack has merged, because every project under `src/` is packed.

Verified by PR/MR checks:

- Layers 1–6: the hosted `ci` legs (MinimumSupported, Primary, Latest), `latest-driver` and `pack-check` pass for the layer's PR within the configured `timeout-minutes`.
- Layer 7: `pack-check` passes for its PR.
