# Chaos.Mongo.GridFS

[![GitHub License](https://img.shields.io/github/license/chA0s-Chris/Chaos.Mongo?style=for-the-badge)](https://github.com/chA0s-Chris/Chaos.Mongo/blob/main/LICENSE)
[![NuGet Version](https://img.shields.io/nuget/v/Chaos.Mongo.GridFS?style=for-the-badge)](https://www.nuget.org/packages/Chaos.Mongo.GridFS)
[![NuGet Downloads](https://img.shields.io/nuget/dt/Chaos.Mongo.GridFS?style=for-the-badge)](https://www.nuget.org/packages/Chaos.Mongo.GridFS)
[![GitHub last commit](https://img.shields.io/github/last-commit/chA0s-Chris/Chaos.Mongo?style=for-the-badge)](https://github.com/chA0s-Chris/Chaos.Mongo/commits/)
[![GitHub Actions Workflow Status](https://img.shields.io/github/actions/workflow/status/chA0s-Chris/Chaos.Mongo/ci.yml?style=for-the-badge)](https://github.com/chA0s-Chris/Chaos.Mongo/actions/workflows/ci.yml)

GridFS for MongoDB with typed metadata, generic file IDs and full session and transaction support. Files stay
compatible with the MongoDB driver's `GridFSBucket` and with `mongofiles`.

## Installation

```bash
dotnet add package Chaos.Mongo.GridFS
```

## Quick start

Register GridFS and a bucket:

```csharp
using Chaos.Mongo;
using Chaos.Mongo.GridFS;

services.AddMongo("mongodb://localhost:27017", "shop")
        .WithGridFS(gridFS => gridFS.WithBucket<InvoiceAttachment>("invoiceAttachments"));

public sealed class InvoiceAttachment
{
    public string InvoiceNumber { get; set; } = string.Empty;
}
```

Upload and download a file:

```csharp
using Chaos.Mongo.GridFS;
using MongoDB.Bson;

public sealed class InvoiceArchive
{
    private readonly IGridFSBucket<InvoiceAttachment> _attachments;

    public InvoiceArchive(IGridFSBucket<InvoiceAttachment> attachments)
    {
        _attachments = attachments;
    }

    public async Task<ObjectId> StoreAsync(byte[] pdf, string invoiceNumber, CancellationToken cancellationToken)
    {
        var file = await _attachments.UploadFromBytesAsync(
            "invoice.pdf",
            pdf,
            new GridFSUploadOptions<InvoiceAttachment> { Metadata = new InvoiceAttachment { InvoiceNumber = invoiceNumber } },
            cancellationToken: cancellationToken);

        return file.Id;
    }

    public Task<byte[]> LoadAsync(ObjectId id, CancellationToken cancellationToken)
        => _attachments.DownloadAsBytesAsync(id, cancellationToken: cancellationToken);
}
```

## Features

- **Buckets through DI.** Registered buckets are injected as `IGridFSBucket<TMetadata>` or
  `IGridFSBucket<TMetadata, TFileId>`, with their own chunk size, read preference, read concern and write concern.
  `IGridFSBucketProvider` resolves any bucket by name.
- **Typed metadata and file IDs.** Metadata is a class of your own; file IDs are generated `ObjectId`s or any type
  you choose, such as `Guid` or `string`. `Files` is the typed files collection for queries and metadata updates.
- **Sessions and transactions.** Reads, uploads, renames and deletes take an optional `IClientSessionHandle`.
  `ReplaceFromBytesAsync` and `ReplaceFromStreamAsync` require one in an active transaction and swap a file's content
  inside it.
- **Streams with bounded memory.** Upload and download streams hold at most one chunk plus one batch in memory.
- **Validated downloads.** Downloads check the chunk structure and detect files that change while they are read.
- **Indexes.** The GridFS indexes are created by configurators, by `EnsureIndexesAsync`, or before the first upload.

## Using a transaction

```csharp
await mongo.ExecuteInTransactionAsync(async (helper, session, cancellationToken) =>
{
    var file = await attachments.UploadFromBytesAsync("invoice.pdf", pdf, session: session, cancellationToken: cancellationToken);
    await invoices.UpdateOneAsync(session,
                                  i => i.Number == invoiceNumber,
                                  Builders<Invoice>.Update.Set(i => i.AttachmentId, file.Id),
                                  cancellationToken: cancellationToken);
});
```

Inside a transaction, stream uploads need a seekable source, so that a retried callback reads the same content.
Large files belong outside a transaction. Create the bucket's indexes before a transaction first uses it.

## Differences from the driver

- Disposing an upload stream before `CompleteAsync` **discards** the upload. Create wrapping streams such as
  `GZipStream` with `leaveOpen: true`, dispose them, then call `CompleteAsync`.
- There are no synchronous methods; `Read` and `Write` on the streams throw `NotSupportedException`.
- Several type names also exist in `MongoDB.Driver.GridFS`. Use a using alias in files that import both namespaces.

## Package relationships

This package references [`Chaos.Mongo`](https://www.nuget.org/packages/Chaos.Mongo), which provides MongoDB
registration, configurators and transaction helpers.

## Documentation

- [Complete GridFS documentation](https://github.com/chA0s-Chris/Chaos.Mongo/blob/main/docs/gridfs.md): bucket
  settings, sessions and transactions, indexes, clean-up, replace, and the deviations from the driver and the GridFS
  specification
- [Production Checklist](https://github.com/chA0s-Chris/Chaos.Mongo/blob/main/docs/production-checklist.md)
- [Transactions](https://github.com/chA0s-Chris/Chaos.Mongo/blob/main/docs/transactions.md)
- [Getting Started with Chaos.Mongo](https://github.com/chA0s-Chris/Chaos.Mongo/blob/main/docs/getting-started.md)
- [Testing](https://github.com/chA0s-Chris/Chaos.Mongo/blob/main/docs/testing.md)
- [Compatibility Policy](https://github.com/chA0s-Chris/Chaos.Mongo/blob/main/docs/compatibility-policy.md)
- [Requirements](https://github.com/chA0s-Chris/Chaos.Mongo/blob/main/docs/requirements.md)
- [Project overview](https://github.com/chA0s-Chris/Chaos.Mongo)
