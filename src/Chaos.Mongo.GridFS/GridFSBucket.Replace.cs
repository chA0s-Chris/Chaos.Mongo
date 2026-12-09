// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

internal partial class GridFSBucket<TMetadata, TFileId>
{
    private const Int64 ReplaceMaximumBatchBytes = 16 * 1024 * 1024;
    private const Int32 ReplaceMaximumBatchChunks = 16;

    /// <summary>
    /// Gets or sets a hook that runs at the given step of a replace, inside the step's error handling. Only tests set it,
    /// to inject failures.
    /// </summary>
    internal Func<GridFSReplaceStep, CancellationToken, Task>? ReplaceHook { get; set; }

    /// <summary>
    /// Builds the replaced file from the existing files document and the fields the replace sets, without <c>md5</c>.
    /// </summary>
    private static BsonDocument BuildReplacedFileDocument(BsonDocument existing, BsonDocument set)
    {
        var replaced = new BsonDocument(existing).Merge(set, true);
        replaced.Remove(GridFSWireFormat.FileMd5Element);
        return replaced;
    }

    private async Task AbortCallerTransactionAsync(IClientSessionHandle session)
    {
        try
        {
            if (session.IsInTransaction)
                await session.AbortTransactionAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Context.Logger.LogWarning(exception, "Aborting the transaction after a failed replace in GridFS bucket {BucketName} failed.", BucketName);
        }
    }

    private async Task DeleteStagedChunksAsync(IClientSessionHandle session, GridFSTransactionState transaction, ObjectId stagingId)
    {
        if (transaction.HasChanged(session))
        {
            LogStagedChunksAfterTransactionChange(stagingId);
            return;
        }

        try
        {
            var filter = CreateChunkFileIdFilter(stagingId);
            await ChunksRaw.DeleteManyAsync(session, filter, new DeleteOptions
                           {
                               Collation = Collation.Simple
                           }, CancellationToken.None)
                           .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Context.Logger.LogWarning(exception, "Deleting the staged chunks {StagingId} of a replace in GridFS bucket {BucketName} failed.", stagingId, BucketName);
        }
    }

    private void LogStagedChunksAfterTransactionChange(ObjectId stagingId)
        => Context.Logger.LogWarning("The GridFS replace transaction for bucket {BucketName} changed after writing staged chunks {StagingId}. " +
                                     "If that transaction committed, its staged chunks may remain.", BucketName, stagingId);

    /// <summary>
    /// Prepares the typed result from the current files document and verifies that the replace's transaction is active.
    /// Then it deletes the old chunks, promotes the staged chunks with one update per <c>{ files_id, n }</c>,
    /// and updates the files document. A staged chunk or a files
    /// document that the source deleted through the session fails the replace. This phase ignores cancellation.
    /// On failure it aborts the original transaction when still active, so the previous content stays readable.
    /// </summary>
    private async Task<GridFSFile<TMetadata, TFileId>> PromoteAsync(IClientSessionHandle session,
                                                                    GridFSTransactionState transaction,
                                                                    BsonValue idValue,
                                                                    ObjectId stagingId,
                                                                    Staged staged,
                                                                    Int32 chunkSizeBytes,
                                                                    BsonDocument? metadata)
    {
        var destructiveWritesStarted = false;
        try
        {
            // The source may have changed the files document through the session during staging.
            var current = await FindFileDocumentAsync(idValue, session, CancellationToken.None).ConfigureAwait(false)
                          ?? throw new GridFSFileNotFoundException($"The GridFS file {idValue} in bucket '{BucketName}' was deleted during the replace.");
            var previousUploadDate = current.GetValue(GridFSWireFormat.FileUploadDateElement, BsonNull.Value) is BsonDateTime previous
                ? previous.MillisecondsSinceEpoch + 1
                : Int64.MinValue;
            var uploadDate = new BsonDateTime(Math.Max(Context.TimeProvider.GetUtcNow().ToUnixTimeMilliseconds(), previousUploadDate));
            var set = new BsonDocument
            {
                { GridFSWireFormat.FileLengthElement, new BsonInt64(staged.Length) },
                { GridFSWireFormat.FileChunkSizeElement, new BsonInt32(chunkSizeBytes) },
                { GridFSWireFormat.FileUploadDateElement, uploadDate }
            };
            if (metadata is not null)
                set.Add(GridFSWireFormat.FileMetadataElement, metadata);

            var update = new BsonDocument
            {
                { "$set", set },
                { "$unset", new BsonDocument(GridFSWireFormat.FileMd5Element, "") }
            };

            var replacement = BuildReplacedFileDocument(current, set);
            var file = BsonSerializer.Deserialize<GridFSFile<TMetadata, TFileId>>(replacement.ToBson());

            // The clock and deserializers can end or replace the transaction before the first destructive write.
            await ThrowIfTransactionChangedAsync(session, transaction, stagingId, false).ConfigureAwait(false);

            var deleteOptions = new DeleteOptions
            {
                Collation = Collation.Simple
            };
            destructiveWritesStarted = true;
            await ChunksRaw.DeleteManyAsync(session, CreateSerializedIdFilter<BsonDocument>(GridFSWireFormat.ChunkFilesIdElement, idValue), deleteOptions, CancellationToken.None)
                           .ConfigureAwait(false);
            if (ReplaceHook is { } hook)
                await hook(GridFSReplaceStep.AfterOldChunksDeleted, CancellationToken.None).ConfigureAwait(false);

            // Each chunk is moved by its own update command on the full { files_id, n }. A sharded chunks collection needs
            // the full shard key to change it, and allows only one such change per command when the chunk moves to another
            // shard.
            var promote = new BsonDocument("$set", new BsonDocument(GridFSWireFormat.ChunkFilesIdElement, idValue));
            var promoteOptions = new UpdateOptions
            {
                Collation = Collation.Simple
            };
            for (var chunkNumber = 0L; chunkNumber < staged.ChunkCount; chunkNumber++)
            {
                var chunkFilter = CreateChunkFileIdFilter(stagingId)
                    .Add(GridFSWireFormat.ChunkNumberElement, new BsonDocument("$eq", (Int32)chunkNumber));
                var promoted = await ChunksRaw.UpdateOneAsync(session, chunkFilter, promote, promoteOptions, CancellationToken.None).ConfigureAwait(false);
                if (promoted.MatchedCount != 1)
                {
                    throw new InvalidOperationException(
                        $"A staged chunk of the replace of GridFS file {idValue} in bucket '{BucketName}' could not be found before it was moved to the file.");
                }
            }

            var updateOptions = new FindOneAndUpdateOptions<BsonDocument>
            {
                Collation = Collation.Simple,
                ReturnDocument = ReturnDocument.After
            };
            var fileFilter = CreateSerializedIdFilter<BsonDocument>(GridFSWireFormat.IdElement, idValue);
            // SERVER-126499: DBRef IDs need a second predicate to bypass the server's Express write path.
            if (idValue is BsonDocument { ElementCount: > 0 } idDocument && idDocument.GetElement(0).Name == "$ref")
                fileFilter &= Builders<BsonDocument>.Filter.Exists(GridFSWireFormat.IdElement);

            var updated = await FilesRaw.FindOneAndUpdateAsync(session, fileFilter, update, updateOptions, CancellationToken.None)
                                        .ConfigureAwait(false)
                          ?? throw new GridFSFileNotFoundException($"The GridFS file {idValue} in bucket '{BucketName}' was deleted during the replace.");

            // A callback could still change the document within the same transaction during deserialization.
            if (updated.ElementCount != replacement.ElementCount ||
                replacement.Elements.Any(element => !updated.TryGetValue(element.Name, out var value) || !value.Equals(element.Value)))
            {
                throw new InvalidOperationException($"The GridFS file {idValue} in bucket '{BucketName}' changed while preparing the replacement result.");
            }

            return file;
        }
        catch
        {
            // A transaction that the application's code ended or replaced is not the replace's to abort; the session may
            // already be in the application's next transaction.
            if (!transaction.HasChanged(session))
                await AbortCallerTransactionAsync(session).ConfigureAwait(false);
            else if (!destructiveWritesStarted && staged.ChunkCount > 0)
                LogStagedChunksAfterTransactionChange(stagingId);

            throw;
        }
    }

    private async Task<GridFSFile<TMetadata, TFileId>> ReplaceCoreAsync(IClientSessionHandle session,
                                                                        GridFSTransactionState transaction,
                                                                        BsonValue requestedId,
                                                                        Int32 chunkSizeBytes,
                                                                        BsonDocument? metadata,
                                                                        Func<Memory<Byte>, CancellationToken, ValueTask<Int32>> read,
                                                                        CancellationToken cancellationToken)
    {
        var stagingId = ObjectId.GenerateNewId();
        await ThrowIfTransactionChangedAsync(session, transaction, stagingId, false).ConfigureAwait(false);
        await EnsureIndexesLazilyAsync(session, cancellationToken).ConfigureAwait(false);
        await ThrowIfTransactionChangedAsync(session, transaction, stagingId, false).ConfigureAwait(false);
        var lookup = CreateSerializedIdFilter<BsonDocument>(GridFSWireFormat.IdElement, requestedId);
        var existing = await FindFirstFileDocumentAsync(lookup, null, 0, session, cancellationToken)
                           .ConfigureAwait(false)
                       ?? throw new GridFSFileNotFoundException($"GridFS bucket '{BucketName}' has no file with the ID {requestedId}.");
        var storedId = CopySerializedId(existing[GridFSWireFormat.IdElement]);

        // Probe the type before staging so an unreadable file leaves the transaction usable.
        // Set the fields that the replace overwrites so a file with unreadable values for them can be repaired.
        var probe = new BsonDocument
        {
            { GridFSWireFormat.FileLengthElement, new BsonInt64(0) },
            { GridFSWireFormat.FileChunkSizeElement, new BsonInt32(chunkSizeBytes) },
            { GridFSWireFormat.FileUploadDateElement, new BsonDateTime(0) }
        };
        if (metadata is not null)
            probe.Add(GridFSWireFormat.FileMetadataElement, metadata);

        _ = BsonSerializer.Deserialize<GridFSFile<TMetadata, TFileId>>(BuildReplacedFileDocument(existing, probe).ToBson());
        await ThrowIfTransactionChangedAsync(session, transaction, stagingId, false).ConfigureAwait(false);
        var staged = await StageAsync(session, transaction, stagingId, chunkSizeBytes, read, cancellationToken).ConfigureAwait(false);
        return await PromoteAsync(session, transaction, storedId, stagingId, staged, chunkSizeBytes, metadata).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the new content as chunks under <paramref name="stagingId"/>, in batches of at most 16 chunks and 16 MiB.
    /// Cleans up on a source error or cancellation while the original transaction is active. A failed driver call is
    /// rethrown without cleanup. When the transaction changes, it stops without touching the newer transaction.
    /// </summary>
    private async Task<Staged> StageAsync(IClientSessionHandle session,
                                          GridFSTransactionState transaction,
                                          ObjectId stagingId,
                                          Int32 chunkSizeBytes,
                                          Func<Memory<Byte>, CancellationToken, ValueTask<Int32>> read,
                                          CancellationToken cancellationToken)
    {
        var batch = new List<BsonDocument>();
        var batchBytes = 0L;
        var length = 0L;
        var chunkCount = 0L;
        var insertedAny = false;
        var buffer = new Byte[chunkSizeBytes];
        var buffered = 0;

        while (true)
        {
            Int32 count;
            try
            {
                count = await read(buffer.AsMemory(buffered), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (insertedAny)
                    await DeleteStagedChunksAsync(session, transaction, stagingId).ConfigureAwait(false);

                throw;
            }

            if (count == 0)
                break;

            buffered += count;
            length = checked(length + count);
            if (buffered < chunkSizeBytes)
                continue;

            await AddChunkAsync(buffer).ConfigureAwait(false);
            buffer = new Byte[chunkSizeBytes];
            buffered = 0;
        }

        if (buffered > 0)
            await AddChunkAsync(buffer.AsSpan(0, buffered).ToArray()).ConfigureAwait(false);

        await FlushAsync().ConfigureAwait(false);
        await ThrowIfTransactionChangedAsync(session, transaction, stagingId, insertedAny).ConfigureAwait(false);

        // The destructive phase ignores cancellation, so a cancellation requested since the last check stops the replace
        // here, while the previous content is still in place.
        if (cancellationToken.IsCancellationRequested)
        {
            if (insertedAny)
                await DeleteStagedChunksAsync(session, transaction, stagingId).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
        }

        return new Staged(length, chunkCount);

        async Task AddChunkAsync(Byte[] data)
        {
            if (chunkCount > Int32.MaxValue)
            {
                if (insertedAny)
                    await DeleteStagedChunksAsync(session, transaction, stagingId).ConfigureAwait(false);

                throw new InvalidOperationException(
                    $"The replacement content cannot be stored with a chunk size of {chunkSizeBytes} bytes: its chunk number would exceed {Int32.MaxValue}.");
            }

            batch.Add(new BsonDocument
            {
                { GridFSWireFormat.IdElement, ObjectId.GenerateNewId() },
                { GridFSWireFormat.ChunkFilesIdElement, stagingId },
                { GridFSWireFormat.ChunkNumberElement, (Int32)chunkCount },
                { GridFSWireFormat.ChunkDataElement, new BsonBinaryData(data) }
            });
            chunkCount++;
            batchBytes += data.Length;
            if (batch.Count >= ReplaceMaximumBatchChunks || batchBytes + chunkSizeBytes > ReplaceMaximumBatchBytes)
                await FlushAsync().ConfigureAwait(false);
        }

        async Task FlushAsync()
        {
            if (batch.Count == 0)
                return;

            await ThrowIfTransactionChangedAsync(session, transaction, stagingId, insertedAny).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                if (insertedAny)
                    await DeleteStagedChunksAsync(session, transaction, stagingId).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();
            }

            if (ReplaceHook is { } hook)
                await hook(GridFSReplaceStep.StagingInsert, cancellationToken).ConfigureAwait(false);

            await ChunksRaw.InsertManyAsync(session, batch, cancellationToken: cancellationToken).ConfigureAwait(false);
            insertedAny = true;
            batch.Clear();
            batchBytes = 0;
        }
    }

    /// <summary>
    /// Stops when the session's transaction is no longer the one the replace started in. If the old transaction
    /// committed staging writes, their staging ID is available in the warning.
    /// </summary>
    private async Task ThrowIfTransactionChangedAsync(IClientSessionHandle session,
                                                      GridFSTransactionState transaction,
                                                      ObjectId stagingId,
                                                      Boolean insertedAny)
    {
        if (!transaction.HasChanged(session))
            return;

        if (insertedAny)
            await DeleteStagedChunksAsync(session, transaction, stagingId).ConfigureAwait(false);

        throw new InvalidOperationException(
            $"The session's transaction ended or changed during a replace in GridFS bucket '{BucketName}', so the replace stopped " +
            "before the previous content was deleted. Application callbacks must leave the session's transaction active.");
    }

    /// <summary>
    /// Captures the active transaction and the file ID before option serialization or source callbacks.
    /// </summary>
    private (BsonValue RequestedId, Int32 ChunkSizeBytes, BsonDocument? Metadata, GridFSTransactionState Transaction) ValidateReplace(
        IClientSessionHandle session, TFileId id, GridFSUploadOptions<TMetadata>? options)
    {
        ArgumentNullException.ThrowIfNull(session);
        ThrowIfNull(id);
        var transaction = GridFSTransactionState.Capture(session);
        if (!transaction.InTransaction)
        {
            throw new InvalidOperationException(
                $"A replace in GridFS bucket '{BucketName}' needs a session in a transaction, so the old content is only removed together with the new.");
        }

        var requestedId = CaptureFileId(id);
        if (transaction.HasChanged(session))
            throw new InvalidOperationException($"The session's transaction ended or changed while capturing the file ID for GridFS bucket '{BucketName}'.");

        ValidateStoredFileId(requestedId);
        var (chunkSizeBytes, metadata) = ValidateUploadOptions(options);
        if (transaction.HasChanged(session))
            throw new InvalidOperationException($"The session's transaction ended or changed while validating options for GridFS bucket '{BucketName}'.");

        return (requestedId, chunkSizeBytes, metadata, transaction);
    }

    public async Task<GridFSFile<TMetadata, TFileId>> ReplaceFromBytesAsync(IClientSessionHandle session,
                                                                            TFileId id,
                                                                            ReadOnlyMemory<Byte> content,
                                                                            GridFSUploadOptions<TMetadata>? options = null,
                                                                            CancellationToken cancellationToken = default)
    {
        var (requestedId, chunkSizeBytes, metadata, transaction) = ValidateReplace(session, id, options);
        cancellationToken.ThrowIfCancellationRequested();

        var offset = 0;
        return await ReplaceCoreAsync(session, transaction, requestedId, chunkSizeBytes, metadata, (buffer, _) =>
        {
            var count = Math.Min(buffer.Length, content.Length - offset);
            content.Slice(offset, count).CopyTo(buffer);
            offset += count;
            return ValueTask.FromResult(count);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<GridFSFile<TMetadata, TFileId>> ReplaceFromStreamAsync(IClientSessionHandle session,
                                                                             TFileId id,
                                                                             Stream source,
                                                                             GridFSUploadOptions<TMetadata>? options = null,
                                                                             CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var (requestedId, chunkSizeBytes, metadata, transaction) = ValidateReplace(session, id, options);
        if (!source.CanRead)
            throw new ArgumentException("The source of a GridFS replace must be readable.", nameof(source));

        if (!source.CanSeek)
        {
            throw new ArgumentException("The source of a GridFS replace must be seekable, so a retried transaction can read it again.",
                                        nameof(source));
        }

        cancellationToken.ThrowIfCancellationRequested();

        // ExecuteInTransactionAsync runs its callback again after a transient error, so the source returns to its
        // starting position. It returns at the end of the source, before the destructive phase, so a failure to restore
        // the position counts as a source error and cannot follow a replace that is already applied.
        var startPosition = source.Position;
        var sourceReadStarted = false;
        var rewindAttempted = false;
        try
        {
            return await ReplaceCoreAsync(session, transaction, requestedId, chunkSizeBytes, metadata, async (buffer, token) =>
            {
                sourceReadStarted = true;
                var count = await source.ReadAsync(buffer, token).ConfigureAwait(false);
                if (count == 0)
                {
                    rewindAttempted = true;
                    RewindSource(source, startPosition);
                }

                return count;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (sourceReadStarted && !rewindAttempted)
        {
            RestoreSourcePositionAfterFailure(source, startPosition, exception);
            throw;
        }
    }

    /// <summary>
    /// The content written by the staging phase.
    /// </summary>
    private readonly record struct Staged(Int64 Length, Int64 ChunkCount);
}

/// <summary>
/// The steps of a replace at which <see cref="GridFSBucket{TMetadata,TFileId}.ReplaceHook"/> runs.
/// </summary>
internal enum GridFSReplaceStep
{
    StagingInsert,
    AfterOldChunksDeleted
}
