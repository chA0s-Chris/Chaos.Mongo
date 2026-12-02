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
using MongoDB.Bson;

public sealed class InvoiceAttachment
{
    public string InvoiceNumber { get; set; } = string.Empty;
}

services.AddMongo("mongodb://localhost:27017", "shop")
        .WithGridFS(gridFS => gridFS.WithBucket<InvoiceAttachment>("invoiceAttachments", null));
```

Upload and download a file:

```csharp
public sealed class InvoiceArchive(IGridFSBucket<InvoiceAttachment> attachments)
{
    public async Task<ObjectId> StoreAsync(byte[] pdf, string invoiceNumber, CancellationToken cancellationToken)
    {
        var file = await attachments.UploadFromBytesAsync(
            "invoice.pdf",
            pdf,
            new GridFSUploadOptions<InvoiceAttachment> { Metadata = new InvoiceAttachment { InvoiceNumber = invoiceNumber } },
            cancellationToken: cancellationToken);

        return file.Id;
    }

    public Task<byte[]> LoadAsync(ObjectId id, CancellationToken cancellationToken)
        => attachments.DownloadAsBytesAsync(id, cancellationToken: cancellationToken);
}
```

Every operation takes an optional `IClientSessionHandle`, so uploads, downloads and deletes can take part in a
transaction.

## Documentation

See [GridFS](https://github.com/chA0s-Chris/Chaos.Mongo/blob/main/docs/gridfs.md) for bucket settings, sessions and
transactions, indexes, streams and the differences from the driver.
