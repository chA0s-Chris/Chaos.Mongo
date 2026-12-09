// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using MongoDB.Bson;
using MongoDB.Driver;

internal partial class GridFSBucket<TMetadata, TFileId>
{
    private static FilterDefinition<BsonDocument> CreateFileWriteFilter(BsonValue id)
    {
        var filter = CreateSerializedIdFilter<BsonDocument>(GridFSWireFormat.IdElement, id);
        // SERVER-126499: a second predicate bypasses the Express write path for dollar-prefixed document IDs, including DBRefs.
        if (id is BsonDocument { ElementCount: > 0 } document && document.GetElement(0).Name.StartsWith('$'))
            filter &= Builders<BsonDocument>.Filter.Exists(GridFSWireFormat.IdElement);

        return filter;
    }

    private async Task<Int64> DeleteChunksAsync(BsonValue id, IClientSessionHandle? session, CancellationToken cancellationToken)
    {
        var filter = CreateSerializedIdFilter<BsonDocument>(GridFSWireFormat.ChunkFilesIdElement, id);
        var options = new DeleteOptions
        {
            Collation = Collation.Simple
        };
        var result = session is null
            ? await ChunksRaw.DeleteManyAsync(filter, options, cancellationToken).ConfigureAwait(false)
            : await ChunksRaw.DeleteManyAsync(session, filter, options, cancellationToken).ConfigureAwait(false);
        return result.DeletedCount;
    }

    private void EnsureManagementTransactionUnchanged(GridFSTransactionState transaction, IClientSessionHandle? session)
    {
        if (transaction.HasChanged(session))
            throw new InvalidOperationException($"The session's transaction state changed during the GridFS management operation for bucket '{BucketName}'.");
    }

    public async Task DeleteAsync(TFileId id, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
    {
        ThrowIfNull(id);
        var transaction = GridFSTransactionState.Capture(session);
        EnsureAcknowledgedWriteConcern(session);

        // The files document goes first: without it, the chunks could belong to an upload in progress.
        var options = new DeleteOptions
        {
            Collation = Collation.Simple
        };
        var capturedId = CaptureFileId(id);
        EnsureManagementTransactionUnchanged(transaction, session);
        ValidateLookupId(capturedId);
        var filesFilter = CreateFileWriteFilter(capturedId);
        var result = session is null
            ? await FilesRaw.DeleteOneAsync(filesFilter, options, cancellationToken).ConfigureAwait(false)
            : await FilesRaw.DeleteOneAsync(session, filesFilter, options, cancellationToken).ConfigureAwait(false);
        if (result.DeletedCount == 0)
            throw new GridFSFileNotFoundException($"GridFS bucket '{BucketName}' has no file with the ID {capturedId}.");

        EnsureManagementTransactionUnchanged(transaction, session);
        await DeleteChunksAsync(capturedId, session, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Int64> DeleteOrphanedChunksAsync(TFileId id, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
    {
        ThrowIfNull(id);
        var transaction = GridFSTransactionState.Capture(session);
        EnsureAcknowledgedWriteConcern(session);
        var capturedId = CaptureFileId(id);
        EnsureManagementTransactionUnchanged(transaction, session);
        ValidateLookupId(capturedId);
        if (await FileExistsBySerializedIdAsync(capturedId, session, cancellationToken).ConfigureAwait(false))
            return 0;

        EnsureManagementTransactionUnchanged(transaction, session);
        return await DeleteChunksAsync(capturedId, session, cancellationToken).ConfigureAwait(false);
    }

    public async Task DropAsync(IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
    {
        if (session?.IsInTransaction == true)
            throw new InvalidOperationException($"GridFS bucket '{BucketName}' cannot be dropped inside a transaction.");

        EnsureAcknowledgedWriteConcern(session);

        // The generation is raised before and after, so an index check that overlaps the drop is not recorded, and the
        // next upload checks the indexes again whether the drop succeeded or not.
        Context.IndexCache.Invalidate(DatabaseName, BucketName);
        try
        {
            // The database handle would otherwise use the database's write concern instead of the bucket's.
            var database = Context.Database.WithWriteConcern(Chunks.Settings.WriteConcern);
            foreach (var collectionName in new[]
                     {
                         $"{BucketName}{GridFSWireFormat.FilesCollectionSuffix}",
                         $"{BucketName}{GridFSWireFormat.ChunksCollectionSuffix}"
                     })
            {
                if (session is null)
                    await database.DropCollectionAsync(collectionName, cancellationToken).ConfigureAwait(false);
                else
                    await database.DropCollectionAsync(session, collectionName, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            Context.IndexCache.Invalidate(DatabaseName, BucketName);
        }
    }

    public async Task RenameAsync(TFileId id, String newFilename, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
    {
        ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(newFilename);
        var transaction = GridFSTransactionState.Capture(session);
        EnsureAcknowledgedWriteConcern(session);

        var capturedId = CaptureFileId(id);
        EnsureManagementTransactionUnchanged(transaction, session);
        ValidateLookupId(capturedId);
        var filter = CreateFileWriteFilter(capturedId);
        var update = new BsonDocument("$set", new BsonDocument(GridFSWireFormat.FileFilenameElement, newFilename));
        var options = new UpdateOptions
        {
            Collation = Collation.Simple
        };
        var result = session is null
            ? await FilesRaw.UpdateOneAsync(filter, update, options, cancellationToken).ConfigureAwait(false)
            : await FilesRaw.UpdateOneAsync(session, filter, update, options, cancellationToken).ConfigureAwait(false);
        if (result.MatchedCount == 0)
            throw new GridFSFileNotFoundException($"GridFS bucket '{BucketName}' has no file with the ID {capturedId}.");
    }
}
