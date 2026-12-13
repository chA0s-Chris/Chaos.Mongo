# GridFS

GridFS for MongoDB with typed metadata, generic file IDs and full session and transaction support, built on top of
`Chaos.Mongo`.

## Table of Contents

- [Installation](#installation)
- [Overview](#overview)
- [Registration](#registration)
  - [Bucket Settings](#bucket-settings)
  - [Validation and Defaults](#validation-and-defaults)
  - [Effective Write Concern](#effective-write-concern)
- [Resolving Buckets](#resolving-buckets)
- [Uploading Files](#uploading-files)
  - [Upload Streams](#upload-streams)
  - [Caller-Supplied IDs](#caller-supplied-ids)
- [Downloading Files](#downloading-files)
  - [Validation](#validation)
  - [Concurrent Changes](#concurrent-changes)
- [Querying and Updating Metadata](#querying-and-updating-metadata)
- [Managing Files](#managing-files)
  - [Orphaned Chunks](#orphaned-chunks)
- [Replacing File Content](#replacing-file-content)
- [Sessions and Transactions](#sessions-and-transactions)
  - [Stream Retry Rule](#stream-retry-rule)
  - [Large Files](#large-files)
- [Indexes](#indexes)
  - [Lazy Index Check](#lazy-index-check)
  - [Indexes and Transactions](#indexes-and-transactions)
  - [Permissions](#permissions)
  - [Operational Boundaries](#operational-boundaries)
- [Clean-up and Cancellation](#clean-up-and-cancellation)
- [Guid File IDs](#guid-file-ids)
- [Differences from the MongoDB Driver](#differences-from-the-mongodb-driver)
- [Deviations from the GridFS Specification](#deviations-from-the-gridfs-specification)
- [Related documentation](#related-documentation)

## Installation

```bash
dotnet add package Chaos.Mongo.GridFS
```

## Overview

`Chaos.Mongo.GridFS` stores files in the standard GridFS format: a `{bucketName}.files` collection with one document
per file and a `{bucketName}.chunks` collection with its content. Files stay compatible with the MongoDB driver's
`GridFSBucket` and with `mongofiles`, in both directions.

- **Typed metadata.** Each bucket has a metadata class, mapped by your own class maps and conventions.
- **Generic file IDs.** `IGridFSBucket<TMetadata>` generates `ObjectId`s; `IGridFSBucket<TMetadata, TFileId>` takes
  IDs of any type, such as `Guid` or `string`.
- **Sessions everywhere.** Reads, uploads, renames and deletes take an optional `IClientSessionHandle`, so they can take
  part in a transaction together with your other writes; a replace requires a session in an active transaction.
- **Validated downloads.** Downloads check the chunk structure and detect files that change while they are read.
- **Transactional replace.** `ReplaceFromBytesAsync` and `ReplaceFromStreamAsync` swap a file's content inside a
  transaction while keeping its ID and filename.

## Registration

GridFS is only available after `WithGridFS(...)` on the `MongoBuilder`. Call it once and register every bucket in it.
Metadata is a class of your own:

```csharp
public sealed class InvoiceAttachment
{
    public string InvoiceNumber { get; set; } = string.Empty;
    public bool Archived { get; set; }
}
```

```csharp
using Chaos.Mongo;
using Chaos.Mongo.GridFS;
using MongoDB.Driver;

services.AddMongo("mongodb://localhost:27017", "shop")
        .WithGridFS(gridFS => gridFS
            .WithAutomaticIndexCreation(true) // the global default
            .WithBucket<InvoiceAttachment>("invoiceAttachments", bucket => bucket
                .WithChunkSize(1024 * 1024)
                .WithWriteConcern(WriteConcern.WMajority))
            .WithBucket<Scan, Guid>("scans", bucket => bucket
                .WithAutomaticIndexCreation(false)
                .WithReadPreference(ReadPreference.SecondaryPreferred)));
```

The `configure` argument of `WithGridFS` is optional: `WithGridFS()` alone enables unregistered buckets. Pass only the
bucket name to `WithBucket` to keep the default settings, for example
`WithBucket<InvoiceAttachment>("invoiceAttachments")`.

### Bucket Settings

| Setting | Default | Configure with |
| --- | --- | --- |
| Metadata type | — | The first type argument of `WithBucket` |
| File ID type | `ObjectId` | The second type argument of `WithBucket<TMetadata, TFileId>` |
| Chunk size | 261,120 bytes (255 KiB), the specification's default | `WithChunkSize(int)`; per upload with `GridFSUploadOptions<TMetadata>.ChunkSizeBytes` |
| Automatic index creation | `true` | `GridFSBuilder.WithAutomaticIndexCreation(bool)` for all buckets; `GridFSBucketBuilder.WithAutomaticIndexCreation(bool)` per bucket |
| Read preference | The database's | `WithReadPreference(ReadPreference)` |
| Read concern | The database's | `WithReadConcern(ReadConcern)` |
| Write concern | The database's | `WithWriteConcern(WriteConcern)` |

Buckets use `IMongoHelper.Database` and the collections `{bucketName}.files` and `{bucketName}.chunks`.

### Validation and Defaults

- Bucket names that are empty, contain `$` or `\0`, are `system`, or start with `system.` throw `ArgumentException`,
  both at registration and in provider lookups. Other namespace errors come from the server.
- Chunk sizes outside 1 byte to 15 MiB (15,728,640 bytes) throw `ArgumentOutOfRangeException`, at registration, in
  upload options and on replace. The limit keeps a chunk document well below the 16 MiB BSON limit.
- Duplicate bucket names, a metadata and file ID type pair registered for a second bucket, and a second `WithGridFS`
  call throw `InvalidOperationException`. A type pair belongs to one bucket only, so that the type alone resolves the
  injected interface.
- Logging and time come from DI: `ILogger<T>` with a `NullLogger` fallback, and the `TimeProvider` that `Chaos.Mongo`
  registers. Upload dates are truncated to milliseconds, so the returned file equals the stored one.

### Effective Write Concern

- **Outside a transaction**, it is the bucket's write concern. `DropAsync` applies it to both drop commands.
- **Inside a transaction**, it is the transaction's write concern: from the transaction options, then the session
  defaults, then the client. The driver refuses to start a transaction with an unacknowledged write concern.
- Operations that write outside a transaction reject an unacknowledged write concern with
  `InvalidOperationException` before their first change, because duplicate-key and not-found outcomes cannot be
  reported without acknowledgement.

## Resolving Buckets

Registered buckets are injected by their types. Buckets with `ObjectId` IDs are available as both
`IGridFSBucket<TMetadata>` and `IGridFSBucket<TMetadata, ObjectId>`:

```csharp
public sealed class InvoiceArchive(IGridFSBucket<InvoiceAttachment> attachments, IGridFSBucket<Scan, Guid> scans)
{
}
```

`IGridFSBucketProvider` resolves buckets by name, including unregistered ones:

```csharp
var attachments = provider.GetBucket<InvoiceAttachment>("invoiceAttachments");
var imports = provider.GetBucket<ImportMetadata, string>("imports");
```

- The provider caches one thread-safe singleton bucket per name and type arguments. For a bucket with `ObjectId`
  IDs, `GetBucket<T>(name)` and `GetBucket<T, ObjectId>(name)` return the same instance.
- A registered name returns the registered bucket. Requesting it with other type arguments throws
  `InvalidOperationException`.
- Unregistered names can be used with any type arguments, and use the default chunk size and the database's read
  preference, read concern and write concern.
- `BucketName` returns the name a bucket was registered or resolved with, which prefixes its `{bucketName}.files` and
  `{bucketName}.chunks` collections.

## Uploading Files

```csharp
var file = await attachments.UploadFromBytesAsync(
    "invoice.pdf",
    pdf,
    new GridFSUploadOptions<InvoiceAttachment> { Metadata = new InvoiceAttachment { InvoiceNumber = "A-1001" } },
    cancellationToken: cancellationToken);

await scans.EnsureIndexesAsync(cancellationToken); // automatic index creation is off for this bucket
await using var source = File.OpenRead(path);
var scan = await scans.UploadFromStreamAsync(Guid.NewGuid(), "scan.tiff", source, cancellationToken: cancellationToken);
```

Each upload returns the stored `GridFSFile<TMetadata, TFileId>` with its `Id`, `Filename`, `Length`, `ChunkSizeBytes`,
`UploadDateUtc` and `Metadata`.

- `IGridFSBucket<TMetadata>` has upload methods without an ID and generates an `ObjectId` before writing the first
  chunk. `IGridFSBucket<TMetadata, TFileId>` takes the ID as the first argument.
- Rejected input throws before the source is read and before any command is sent: metadata that does not serialize
  to a BSON document throws `ArgumentException`, and an out-of-range `ChunkSizeBytes` throws
  `ArgumentOutOfRangeException`.
- Chunks are written first and the files document last, so a file only becomes visible once its content is complete.
  Zero-length files have no chunks.
- Stream uploads and downloads hold at most one chunk plus one batch in memory. A batch holds at most 16 chunks and
  at most 16 MiB of chunk data, but always at least one chunk.

### Upload Streams

`OpenUploadStreamAsync` returns a write-only `GridFSUploadStream<TMetadata, TFileId>`. Its `Id` is set when the stream
is opened. Write the content, then call `CompleteAsync`, which writes the files document and returns the stored file:

```csharp
await using var upload = await attachments.OpenUploadStreamAsync("report.json.gz", cancellationToken: cancellationToken);
await using (var gzip = new GZipStream(upload, CompressionLevel.Optimal, leaveOpen: true))
{
    await JsonSerializer.SerializeAsync(gzip, report, cancellationToken: cancellationToken);
}

var file = await upload.CompleteAsync(cancellationToken);
```

Disposing the stream before `CompleteAsync` discards the upload; see
[Differences from the MongoDB Driver](#differences-from-the-mongodb-driver). `AbortAsync` discards it explicitly.
After `CompleteAsync`, `AbortAsync` or `DisposeAsync`, both `WriteAsync` and a second `CompleteAsync` throw:
`InvalidOperationException`, or `ObjectDisposedException` after dispose.

`AbortAsync` depends on the state of the stream:

| State | `AbortAsync` |
|---|---|
| Open | Throws `InvalidOperationException` if the session's transaction state changed. Otherwise marks the upload aborted and, if it inserted a chunk, deletes every chunk with the upload's file ID, but only when the ID was generated or a non-partial unique `{ files_id: 1, n: 1 }` chunks index is confirmed; otherwise it logs a warning that names the orphaned chunks and points to [`DeleteOrphanedChunksAsync`](#orphaned-chunks) |
| [Faulted](#clean-up-and-cancellation), after a failed driver call | Returns without clean-up, but still throws `InvalidOperationException` if the session's transaction state changed |
| Completing, aborted or completed | Throws `InvalidOperationException` |
| Disposed | Throws `ObjectDisposedException` |

### Caller-Supplied IDs

An upload or replace rejects an ID that serializes to a BSON array, regular expression, undefined value, an
all-zero BSON timestamp, or a document with dollar-prefixed fields that MongoDB forbids inside `_id`. Valid DBRef
fields are accepted. MongoDB preserves an all-zero timestamp in `_id` and replaces it in `files_id`, which would
disconnect the chunks from the file.
Invalid IDs throw `ArgumentException` before GridFS reads the source or sends any command.

Before writing the first chunk of a caller-ID upload, GridFS checks two things:

- **A unique chunks index.** It requires a non-partial unique index on `{ files_id: 1, n: 1 }`, confirmed from the
  [index cache](#indexes). On a cache miss it lists the indexes outside the session, even when automatic index
  creation is off. Without that index it throws `InvalidOperationException` before writing.
- **No existing file.** It reads from the primary, or in the caller's transaction, whether a files document with that
  ID exists, and throws `InvalidOperationException` if one does. This also catches stored zero-length files, which
  have no chunks.

A concurrent upload with the same ID can still race between this check and the files insert; the unique index
catches that race unless the existing file is empty. Generated `ObjectId`s cannot collide.

## Downloading Files

```csharp
var bytes = await attachments.DownloadAsBytesAsync(id, maximumLength: 10 * 1024 * 1024, cancellationToken: cancellationToken);

await attachments.DownloadToStreamAsync(id, destination, cancellationToken: cancellationToken);

await using var stream = await attachments.OpenDownloadStreamAsync(id, cancellationToken: cancellationToken);
var file = stream.File;
```

- Each method has a `…ByNameAsync` variant that takes a filename and a `revision`. Revisions sort by `uploadDate`,
  then `_id`: `0` is the oldest, `1` the second oldest, `-1` (the default) the newest, `-2` the second newest. An
  unknown filename and an out-of-range revision throw `GridFSFileNotFoundException` with distinct messages.
- An unknown ID throws `GridFSFileNotFoundException`. An ID that serializes to BSON undefined throws
  `ArgumentException` before GridFS sends a command.
- `DownloadAsBytesAsync` throws `InvalidOperationException` for a file larger than `maximumLength` or than an array
  can hold, and `ArgumentOutOfRangeException` for a non-positive `maximumLength`.
- A download stream is read-only and seekable. It uses its session for later reads and must not outlive that session.

### Validation

`DownloadAsBytesAsync`, `DownloadToStreamAsync` and a download stream read to the end are full reads. A full read
validates every chunk and detects extra chunks. A read after a seek validates only the chunks it reads. After a read
throws `GridFSCorruptFileException` or `GridFSFileChangedException`, every later read of that stream throws it again
until the stream seeks to another position.

| Checked (a failure throws `GridFSCorruptFileException`) | Trusted |
| --- | --- |
| `length` and `chunkSize` are present and integral; `length` ≥ 0; `chunkSize` > 0; the last chunk number fits an `Int32` | File content: there is no checksum, and MD5 is neither computed nor checked |
| Chunks are read sorted by `n`; `n` runs from 0 to the last chunk number without gaps; a missing, extra or out-of-order chunk is an error | `uploadDate`, `filename` and metadata values |
| Every chunk's `data` is BSON binary; every chunk except the last is `chunkSize` bytes; the last holds the rest of `length` | The maximum chunk document size, which the server enforces |

Zero-length files do not query the chunks collection. Files whose metadata cannot be deserialized fail with the
driver's serialization exception.

### Concurrent Changes

A full read checks the files document again in the same session as the caller consumes the final bytes, or after the
last destination write when copying to a stream. It also checks at the end of a zero-length file and before reporting
corruption. If `uploadDate`, `length` or `chunkSize` changed, it throws `GridFSFileChangedException`. The guarantee
holds for reads from the primary. Snapshot reads see one version and so never observe a change.

All exception types the package defines derive from `GridFSException`.

## Querying and Updating Metadata

`Files` is the typed files collection. It supports LINQ filters, projections and updates on the files documents, with
the bucket's read preference, read concern and write concern. Pass the caller's session to take part in its
transaction:

```csharp
using Chaos.Mongo;
using Chaos.Mongo.GridFS;
using MongoDB.Bson;
using MongoDB.Driver;

await mongo.ExecuteInTransactionAsync(async (helper, session, cancellationToken) =>
{
    var files = attachments.Files;
    var filter = Builders<GridFSFile<InvoiceAttachment, ObjectId>>.Filter.Eq(f => f.Metadata!.InvoiceNumber, invoiceNumber);
    var update = Builders<GridFSFile<InvoiceAttachment, ObjectId>>.Update.Set(f => f.Metadata!.Archived, true);

    await files.UpdateManyAsync(session, filter, update, cancellationToken: cancellationToken);
    await invoices.UpdateOneAsync(session, i => i.Number == invoiceNumber, invoiceUpdate, cancellationToken: cancellationToken);
});
```

Change only `filename` and `metadata` through `Files`. Uploads, deletes and replaces belong to the bucket's methods:
changing `length`, `chunkSize` or `uploadDate` by hand makes downloads report corruption or a concurrent change.

## Managing Files

- **`DeleteAsync`** deletes the files document first, then the chunks. When the files document is not found, it throws
  `GridFSFileNotFoundException` without touching any chunks, because they could belong to an upload in progress.
- **`RenameAsync`** changes the filename and throws `GridFSFileNotFoundException` for an unknown ID.
- **`DropAsync`** drops the files collection, then the chunks collection, and resets the bucket's
  [index cache](#indexes). It rejects a session that is in a transaction. Complete or abort the bucket's open upload
  streams first: an upload that wrote chunks before the drop loses them and stores a corrupt file.
- **`EnsureIndexesAsync`** creates the bucket's missing indexes; see [Indexes](#indexes).

### Orphaned Chunks

GridFS uses a chunk only when its `files_id` is present and the entire BSON value matches the file ID. A BSON-null ID
matches an explicit BSON null. A row with a missing `files_id` or an array containing the ID stays outside that file's
reads and cleanup.

Chunks without a files document remain when an upload fails in a way that prevents its clean-up: a crashed process,
a [faulted stream](#clean-up-and-cancellation), a clean-up failure, an abort without a confirmed unique chunks index,
or a change of the session's transaction while the upload was open. A delete outside a transaction can also leave
chunks if it fails or is cancelled after removing the files document. If you know the file ID, use
`DeleteOrphanedChunksAsync(id)` under the same concurrency restrictions:

- It checks for a files document with that ID: on the primary outside a transaction, and through the transaction's
  view inside one.
- Only when none exists does it delete the chunks of that ID and return how many it deleted. Otherwise it returns 0.
- It is unsafe while an upload with the same ID is running, because it would delete that upload's chunks.

Callers that need to recover orphans supply their own `ObjectId`, or record an upload stream's `Id` before writing.

`DeleteAsync`, `RenameAsync` and `DeleteOrphanedChunksAsync` reject IDs that serialize to BSON undefined with
`ArgumentException` before GridFS sends a command. To recover older malformed chunks with an undefined
`files_id`, first confirm the writer has finished and the chunks are orphaned. In the raw chunks collection,
inspect and remove only documents matching `{ $expr: { $eq: [{ $type: "$files_id" }, "undefined"] } }`.
The aggregation `$type` expression matches the field's own type and keeps arrays, null values and missing fields
out of the cleanup.

## Replacing File Content

`ReplaceFromBytesAsync` and `ReplaceFromStreamAsync` replace a file's content inside the caller's transaction. They
keep the ID, the filename and other fields such as `contentType` and `aliases`, and require an active transaction:

```csharp
await mongo.ExecuteInTransactionAsync(async (helper, session, cancellationToken) =>
{
    await attachments.ReplaceFromBytesAsync(session, id, correctedPdf, cancellationToken: cancellationToken);
    await invoices.UpdateOneAsync(session, i => i.Number == invoiceNumber, invoiceUpdate, cancellationToken: cancellationToken);
});
```

- **Staging phase.** All new chunks are written under a temporary `files_id`.
  - On a source error or a cancellation seen before the destructive phase, the replace deletes temporary chunks in
    the original active transaction and rethrows. That transaction stays usable.
  - If application code ends or replaces that transaction, the replace stops before the destructive phase. When it
    has written chunks, it logs the staging ID. Chunks committed by that transaction remain as orphans. A newer
    transaction stays under the caller's control. On buckets with `Guid` or string file IDs, the logged staging ID is
    still a BSON `ObjectId`. To recover those chunks, first verify that the old transaction has ended, no files
    document has that ID, and no writer is using it. Then delete only the raw chunks whose `files_id` exactly equals
    the logged BSON `ObjectId`.
  - A failed driver call skips clean-up because the server has already aborted the transaction or its state is unknown.
    Its error reaches the caller unchanged when the source needs no rewind or the rewind succeeds.
- **Destructive phase.** The old chunks are deleted, the temporary chunks are moved to the file's ID with one update
  command per chunk, and the files document is updated: `length`, `chunkSize` and `uploadDate` are set, `metadata` is
  set when the options provide it (a replace cannot clear metadata), and `md5` is removed. The replace returns the files
  document as stored after this update. This phase ignores the cancellation token. **On any failure, the replace aborts
  the caller's transaction before rethrowing.** A transaction callback that catches this exception must rethrow it: the
  driver returns from an aborted transaction without committing any of its writes. The session is then no longer in a
  transaction, so a later write with it is committed on its own.
- **Values.** The chunk size comes from the options or the bucket default. `uploadDate` becomes the later of now and
  the previous `uploadDate` plus 1 ms, so every replace changes it and concurrent downloads detect the change.
- **Cost.** Each chunk is written twice, which suits the small and medium files that replace targets.
- **Sharded clusters.** Each chunk's shard key changes in its own update command, as MongoDB requires when the chunk
  moves to another shard, but replace on sharded buckets is untested.

## Sessions and Transactions

- **Transaction binding.** An upload stream records whether its session is in a transaction and the latest transaction
  number the driver exposes. `UploadFromStreamAsync` captures that state before it reads the source. Keep the session's
  transaction state unchanged until the upload stream is closed. Once GridFS detects a change or a disposed session,
  `WriteAsync`, `CompleteAsync` and `AbortAsync` throw `InvalidOperationException`. Disposal and source-error
  handling skip chunk clean-up and log a warning if the upload wrote chunks. A clean-up command outside the original
  transaction could delete chunks that an abort restored. The driver can discard a completed transaction's identity
  when it sends a later command. If the session was idle when the stream opened, a transaction that starts and ends
  between checks can therefore go undetected.
- **Download streams.** A download stream opened inside a transaction must finish its reads and seeks before the
  transaction ends.
- **Hand-managed transactions.** With a transaction you manage yourself, an upload can return normally and
  `CommitTransactionAsync` throws instead.
- **Consistent reads.** Readers that need a consistent view while replaces run use a snapshot session or a
  transaction with snapshot read concern; they read the original version. On buckets with a secondary read
  preference, a read right after a write should use a causally consistent session or the primary. Writing the files
  document last guarantees complete files only for reads from one member.

### Stream Retry Rule

`ExecuteInTransactionAsync` runs its callback again after transient errors. So that a retried callback reads the same
content:

- Inside a transaction, `UploadFromStreamAsync` requires a seekable source (`CanSeek`) and throws `ArgumentException`
  otherwise. `ReplaceFromStreamAsync` always requires one. Both restore the starting position afterwards.
- If an upload or replace fails and rewinding also fails, it throws an `AggregateException` with both errors. The
  transaction callback is ineligible for automatic retry because the source position is uncertain.
- If the read succeeds and the rewind alone fails with a `MongoException` labeled `TransientTransactionError`,
  the operation throws a non-retryable `IOException` with that error as its inner exception.
- `DownloadToStreamAsync` writes its content to the destination again on a retry, so a destination that cannot be
  rewound belongs outside the transaction.

### Large Files

Large files do not belong in a transaction. The 60-second default transaction lifetime and the server's cache limit
(`TransactionTooLargeForCache`) make large transactional uploads fail. Upload them without a session, and link them to
your other data afterwards, for example through their metadata.

## Indexes

GridFS needs two indexes:

| Collection | Keys | Name when created |
| --- | --- | --- |
| `{bucketName}.files` | `{ filename: 1, uploadDate: 1 }` | `filename_1_uploadDate_1` |
| `{bucketName}.chunks` | `{ files_id: 1, n: 1 }`, unique | `files_id_1_n_1` |

They are created with the simple collation, so they match how IDs are compared even on a collection with another
default collation. They use the bucket's write concern when it is acknowledged, and `WriteConcern.Acknowledged`
otherwise. Existing indexes are matched by their keys, whatever their names; a non-partial unique chunks index among
them is enough. Matching indexes that are non-unique or partial are kept: the package never drops or recreates an
index.

Indexes are created in three ways:

- **Configurators.** Every registered bucket with automatic index creation on has a [configurator](configurators.md)
  that creates its missing indexes, even when the bucket already holds files. It runs with
  `MongoOptions.RunConfiguratorsOnStartup` or `IMongoConfiguratorRunner.RunConfiguratorsAsync`.
- **Explicitly.** `EnsureIndexesAsync` creates the missing indexes regardless of documents and refreshes the cache.
- **Lazily**, before the first upload or replace; see below.

A per-service-provider cache records which buckets were checked and whether a unique chunks index exists. A failed
check raises its error and is not cached. `DropAsync` resets the cache entry.

### Lazy Index Check

The lazy check runs before an upload's first write to the server, or at the start of a replace, while the cache has no
entry for the bucket. It never runs before reads, renames or deletes.

- It runs outside the caller's session, because `listIndexes` is not allowed in a multi-document transaction.
- With automatic creation on, it creates missing indexes on an empty files collection, as read from the primary with
  the local read concern. On a populated collection it creates them only for registered buckets, because registering a
  bucket is a deliberate choice; unregistered buckets get a logged warning instead.
- With automatic creation off, the check is read-only. When it verifies index readiness with a hint, it can also
  issue a `find` against the chunks collection.

It also covers registered buckets when `MongoOptions.RunConfiguratorsOnStartup` is `false`, its default.

### Indexes and Transactions

- **New collections.** If the check creates the collections after the caller's transaction has started, a write or
  the commit may fail with an error labelled `TransientTransactionError`, such as `WriteConflict`.
  `ExecuteInTransactionAsync` retries it.
- **The 5-second limit.** The index check runs outside the caller's session. If the caller's transaction has already
  touched an existing files collection, index creation outside the session waits for that transaction to end. When
  the caller is in a transaction, the check therefore sends `maxTimeMS: 5000` with its index creation. An upload or
  replace inside a transaction throws `InvalidOperationException`, saying that the bucket's indexes must exist before
  a transaction uses it, in two cases: when it waits more than 5 seconds for another caller's index check of the same
  bucket, and when MongoDB stops an index creation command at its `maxTimeMS`. A replace throws before it stages any
  chunk. Building the indexes of a bucket that already holds many chunks can also take longer than that. Create them
  with a configurator or `EnsureIndexesAsync` first.

### Permissions

Checking indexes needs `listIndexes` access. Standalone servers, sharded and load-balanced deployments, Stable API
strict mode, and the `local` database can also require `find` access on the chunks collection for the readiness hint.
Automatic index preparation for an unregistered bucket needs `find` on the files collection to check whether it is
empty. Uploads with caller-supplied IDs also need `find` on the files collection to check for an existing file, even
when automatic index creation is off.
Creating indexes needs the `createIndex` action. With an application role that lacks it, create the indexes before
deployment and turn automatic index creation off.

### Operational Boundaries

- The index cache covers one service provider. Dropping a bucket that other processes still write to requires them
  to pause until `EnsureIndexesAsync` has recreated the indexes and they have refreshed their cache, for example by
  calling `EnsureIndexesAsync` themselves.
- The cache also keeps a result when no matching unique chunks index exists. An index created outside the application, for
  example by a migration or an administrator, takes effect in a running process only after that process calls
  `EnsureIndexesAsync` or `DropAsync`, or restarts; until then it rejects uploads with a caller-supplied ID.
- A caller-supplied ID requires a committed, non-partial unique chunks index. A check that encounters a matching build
  in progress rechecks on the next use. On standalone servers, sharded and load-balanced deployments, with Stable API
  strict mode, and in the `local` database, GridFS lists indexes with the driver's managed cursor and verifies readiness
  with a query hint. Caller-supplied IDs on those paths require a visible matching unique index because a hidden index
  cannot be hinted.
- The package's queries use the simple collation. An existing index with matching keys but another collation, for
  example one that took a case-insensitive default collation of its collection, still counts as present, and the
  index check logs a warning. Such an index cannot serve queries on string file names or IDs, so downloads by name and
  operations on files with string IDs scan the collection. Create the indexes with the simple collation instead.
- Deletes outside a transaction and the reuse of the same ID must be serialized by the application.

## Clean-up and Cancellation

An upload stream stops accepting writes when `CompleteAsync` starts. It closes when completion succeeds or ends
in one of two ways:

- **Faulted.** Any failed driver call faults the stream, including a call that received the cancellation token and
  was cancelled while in flight. A faulted stream raises the original error without clean-up, accepts no further
  writes, and does nothing on dispose. Its chunks may remain as orphans.
- **Aborted.** A stream that is not faulted is aborted by `AbortAsync`, by `DisposeAsync` before completion, by a
  cancellation the package sees before a driver call, by an error from the source stream, or by a clock or result
  deserialization error during completion.

An abort deletes the chunks of this upload, in the caller's session, when it inserted its first chunk and either the
chunks index is confirmed unique and not partial, or this upload generated the ID. Older orphaned chunks under the
same ID may be removed too, which is harmless. Otherwise the abort deletes nothing and logs a warning that orphans
remain; remove them with [`DeleteOrphanedChunksAsync`](#orphaned-chunks).

- Outside a transaction, the clean-up uses its own token, so a cancelled upload still cleans up.
- `AbortAsync` raises clean-up failures; `DisposeAsync` only logs them.
- A clean-up failure is logged and preserves the original error from the source, clock or result deserialization.

`UploadFromBytesAsync` and `UploadFromStreamAsync` follow the same rules internally.

## Guid File IDs

`WithGridFS` tries to register a `GuidSerializer` with `GuidRepresentation.Standard`, as the event store does, and
keeps any `Guid` serializer that is already registered. The `_id` and `files_id` members of a bucket with `Guid` IDs
use the registered serializer unless it writes binary data without a specified representation, and then their own
Standard serializer. Either way, `Guid` IDs are stored as BSON binary subtype 4 unless you registered another
representation, and both members always use the same one.

## Differences from the MongoDB Driver

- **Disposing discards an unfinished upload.** With the driver, disposing an upload stream completes the upload.
  Here, `DisposeAsync` before `CompleteAsync` discards it and deletes its chunks where
  [Clean-up and Cancellation](#clean-up-and-cancellation) allows. A wrapping stream such as
  `GZipStream`, `CryptoStream` or `StreamWriter` disposes its inner stream by default, so create it with
  `leaveOpen: true`, dispose it, and then call `CompleteAsync`, as in [Upload Streams](#upload-streams).
- **Asynchronous only.** There are no synchronous bucket methods. On the streams, `Read` and `Write` throw
  `NotSupportedException`. `Flush` and `FlushAsync` do nothing, so asynchronous writers such as
  `StreamWriter.WriteAsync`/`FlushAsync`, `GZipStream` and `JsonSerializer.SerializeAsync` work. On download streams,
  `Seek`, `Position` and `Length` work synchronously because they do no I/O; upload streams report `Position` and
  `Length` as the bytes written and cannot seek. The driver closes a download stream's server cursor synchronously,
  so disposing a stream that was not read to the end, and the first read after a seek, block for that round trip.
  Only `DisposeAsync` can clean up an unfinished upload: a synchronous `Dispose` closes it without clean-up and logs
  a warning.
- **Clashing type names.** `IGridFSBucket<TMetadata>`, `GridFSException` and `GridFSFileNotFoundException` also exist
  in `MongoDB.Driver.GridFS`. The stream types share their names but not their number of type parameters, so they do
  not clash. The clash only matters in a file that imports both namespaces; resolve it with a using alias:

  ```csharp
  using Chaos.Mongo.GridFS;
  using DriverGridFS = MongoDB.Driver.GridFS;
  ```

- **Sessions as a parameter.** The session is a parameter instead of a separate overload. It is an optional
  `IClientSessionHandle? session = null` just before `cancellationToken` on every operation member except these:
  `DropAsync` takes it as an optional first parameter, `ReplaceFromBytesAsync` and `ReplaceFromStreamAsync` require it
  as their first parameter, and `EnsureIndexesAsync` takes none.

## Deviations from the GridFS Specification

- **Abort clean-up.** An abort deletes chunks only when a confirmed non-partial unique chunks index exists or the ID
  was generated by this upload. Otherwise it logs a warning. The specification says chunks MUST be deleted.
- **Clean-up on dispose.** `DisposeAsync` logs clean-up failures instead of raising them. A stream bound to a changed
  transaction state or a disposed session deletes nothing on dispose and logs a warning when it had written chunks.
- **Index creation before writes.**
  - Turning automatic index creation off skips index creation before writes.
  - Registered buckets get indexes even when their files collection is populated.
  - The check runs only before uploads and replaces.
- **Caller-supplied IDs** require a unique chunks index and no existing files document.
- **Not supported:** `timeoutMS`, `delete_by_name`, `rename_by_name` and MD5.

## Related documentation

- [Getting Started](getting-started.md)
- [Transactions](transactions.md)
- [Database Configurators](configurators.md)
- [Index Management](index-management.md)
- [Production Checklist](production-checklist.md)
- [Testing](testing.md)
- [Requirements](requirements.md)
