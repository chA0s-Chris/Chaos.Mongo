// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using MongoDB.Bson;
using MongoDB.Driver;

internal partial class GridFSBucket<TMetadata, TFileId>
{
    /// <summary>
    /// Reads the raw files document with the raw <paramref name="id"/>, or returns <c>null</c> when it does not exist.
    /// </summary>
    internal async Task<BsonDocument?> FindFileDocumentAsync(BsonValue id,
                                                             IClientSessionHandle? session,
                                                             CancellationToken cancellationToken,
                                                             BsonDocument? projection = null)
    {
        var filter = new BsonDocument(GridFSWireFormat.IdElement, new BsonDocument("$eq", id));
        return await FindFirstFileDocumentAsync(filter, null, 0, session, cancellationToken, projection).ConfigureAwait(false);
    }

    private static void ThrowIfNotWritable(Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite)
            throw new ArgumentException("The destination of a GridFS download must be writable.", nameof(destination));
    }

    private static void ThrowIfNull(TFileId id)
    {
        if (id is null)
            throw new ArgumentNullException(nameof(id));
    }

    private static void ValidateMaximumLength(Int64? maximumLength)
    {
        if (maximumLength is <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumLength), maximumLength, "The maximum length must be positive.");
    }

    private async Task<Byte[]> DownloadAsBytesCoreAsync(GridFSStoredFile stored,
                                                        Int64? maximumLength,
                                                        IClientSessionHandle? session,
                                                        CancellationToken cancellationToken)
    {
        var limit = Math.Min(maximumLength ?? Array.MaxLength, Array.MaxLength);
        if (stored.Length > limit)
        {
            throw new InvalidOperationException(
                $"The GridFS file {stored.Id} in bucket '{BucketName}' has {stored.Length} bytes, more than the {limit} bytes a download as bytes allows. " +
                "Download it to a stream instead.");
        }

        var content = new Byte[stored.Length];
        var offset = 0;
        await using var stream = new GridFSBucketDownloadStream<TMetadata, TFileId>(this, stored, session);
        while (await stream.ReadNextChunkAsync(cancellationToken).ConfigureAwait(false) is { } chunk)
        {
            chunk.CopyTo(content.AsMemory(offset));
            offset += chunk.Length;
        }

        return content;
    }

    private async Task DownloadToStreamCoreAsync(GridFSStoredFile stored,
                                                 Stream destination,
                                                 IClientSessionHandle? session,
                                                 CancellationToken cancellationToken)
    {
        await using var stream = new GridFSBucketDownloadStream<TMetadata, TFileId>(this, stored, session);
        while (await stream.ReadNextChunkAsync(cancellationToken).ConfigureAwait(false) is { } chunk)
            await destination.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
    }

    private async Task<GridFSStoredFile> FindFileAsync(TFileId id, IClientSessionHandle? session, CancellationToken cancellationToken)
    {
        var filter = CreateIdFilter<BsonDocument>(GridFSWireFormat.IdElement, id);
        var document = await FindFirstFileDocumentAsync(filter, null, 0, session, cancellationToken).ConfigureAwait(false)
                       ?? throw new GridFSFileNotFoundException($"GridFS bucket '{BucketName}' has no file with the ID {id}.");
        return GridFSStoredFile.Parse(document, BucketName);
    }

    /// <summary>
    /// Finds a revision of the files named <paramref name="filename"/>, sorted by <c>uploadDate</c>, then <c>_id</c>:
    /// revision 0 is the oldest and -1 the newest.
    /// </summary>
    private async Task<GridFSStoredFile> FindFileByNameAsync(String filename, Int32 revision, IClientSessionHandle? session, CancellationToken cancellationToken)
    {
        var filter = new BsonDocument(GridFSWireFormat.FileFilenameElement, new BsonDocument("$eq", filename));
        var direction = revision >= 0 ? 1 : -1;
        var sort = new BsonDocument
        {
            { GridFSWireFormat.FileUploadDateElement, direction },
            { GridFSWireFormat.IdElement, direction }
        };
        var skip = revision >= 0 ? revision : -(revision + 1);
        var document = await FindFirstFileDocumentAsync(filter, sort, skip, session, cancellationToken).ConfigureAwait(false);
        if (document is not null)
            return GridFSStoredFile.Parse(document, BucketName);

        if (skip > 0 && await FindFirstFileDocumentAsync(filter, null, 0, session, cancellationToken).ConfigureAwait(false) is not null)
            throw new GridFSFileNotFoundException($"GridFS bucket '{BucketName}' has no revision {revision} of the file named '{filename}'.");

        throw new GridFSFileNotFoundException($"GridFS bucket '{BucketName}' has no file named '{filename}'.");
    }

    private async Task<BsonDocument?> FindFirstFileDocumentAsync(FilterDefinition<BsonDocument> filter,
                                                                 BsonDocument? sort,
                                                                 Int32 skip,
                                                                 IClientSessionHandle? session,
                                                                 CancellationToken cancellationToken,
                                                                 BsonDocument? projection = null)
    {
        var options = new FindOptions<BsonDocument>
        {
            Collation = Collation.Simple,
            Limit = 1,
            Projection = projection,
            Skip = skip,
            Sort = sort
        };
        using var cursor = session is null
            ? await FilesRaw.FindAsync(filter, options, cancellationToken).ConfigureAwait(false)
            : await FilesRaw.FindAsync(session, filter, options, cancellationToken).ConfigureAwait(false);
        return await cursor.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<Byte[]> DownloadAsBytesAsync(TFileId id,
                                                   Int64? maximumLength = null,
                                                   IClientSessionHandle? session = null,
                                                   CancellationToken cancellationToken = default)
    {
        ThrowIfNull(id);
        ValidateMaximumLength(maximumLength);
        var stored = await FindFileAsync(id, session, cancellationToken).ConfigureAwait(false);
        return await DownloadAsBytesCoreAsync(stored, maximumLength, session, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Byte[]> DownloadAsBytesByNameAsync(String filename,
                                                         Int32 revision = -1,
                                                         Int64? maximumLength = null,
                                                         IClientSessionHandle? session = null,
                                                         CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filename);
        ValidateMaximumLength(maximumLength);
        var stored = await FindFileByNameAsync(filename, revision, session, cancellationToken).ConfigureAwait(false);
        return await DownloadAsBytesCoreAsync(stored, maximumLength, session, cancellationToken).ConfigureAwait(false);
    }

    public async Task DownloadToStreamAsync(TFileId id,
                                            Stream destination,
                                            IClientSessionHandle? session = null,
                                            CancellationToken cancellationToken = default)
    {
        ThrowIfNull(id);
        ThrowIfNotWritable(destination);
        var stored = await FindFileAsync(id, session, cancellationToken).ConfigureAwait(false);
        await DownloadToStreamCoreAsync(stored, destination, session, cancellationToken).ConfigureAwait(false);
    }

    public async Task DownloadToStreamByNameAsync(String filename,
                                                  Stream destination,
                                                  Int32 revision = -1,
                                                  IClientSessionHandle? session = null,
                                                  CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filename);
        ThrowIfNotWritable(destination);
        var stored = await FindFileByNameAsync(filename, revision, session, cancellationToken).ConfigureAwait(false);
        await DownloadToStreamCoreAsync(stored, destination, session, cancellationToken).ConfigureAwait(false);
    }

    public async Task<GridFSDownloadStream<TMetadata, TFileId>> OpenDownloadStreamAsync(TFileId id,
                                                                                        IClientSessionHandle? session = null,
                                                                                        CancellationToken cancellationToken = default)
    {
        ThrowIfNull(id);
        var stored = await FindFileAsync(id, session, cancellationToken).ConfigureAwait(false);
        return new GridFSBucketDownloadStream<TMetadata, TFileId>(this, stored, session);
    }

    public async Task<GridFSDownloadStream<TMetadata, TFileId>> OpenDownloadStreamByNameAsync(String filename,
                                                                                              Int32 revision = -1,
                                                                                              IClientSessionHandle? session = null,
                                                                                              CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filename);
        var stored = await FindFileByNameAsync(filename, revision, session, cancellationToken).ConfigureAwait(false);
        return new GridFSBucketDownloadStream<TMetadata, TFileId>(this, stored, session);
    }
}
