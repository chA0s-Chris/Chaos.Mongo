// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

/// <summary>
/// The upload stream of <see cref="GridFSBucket{TMetadata,TFileId}"/>. It holds at most one chunk plus one batch of
/// chunks in memory; a batch holds at most 16 chunks and 16 MiB of chunk data, but always at least one chunk.
/// </summary>
internal sealed class GridFSBucketUploadStream<TMetadata, TFileId> : GridFSUploadStream<TMetadata, TFileId>
    where TMetadata : class
    where TFileId : notnull
{
    private const Int64 MaximumBatchBytes = 16 * 1024 * 1024;
    private const Int32 MaximumBatchChunks = 16;
    private readonly List<BsonDocument> _batch = [];
    private readonly GridFSBucket<TMetadata, TFileId> _bucket;
    private readonly Int32 _chunkSizeBytes;
    private readonly IMongoCollection<BsonDocument> _chunks;
    private readonly BsonValue _fileId;
    private readonly String _filename;
    private readonly Boolean _idGenerated;
    private readonly ILogger _logger;
    private readonly BsonDocument? _metadata;
    private readonly IClientSessionHandle? _session;
    private readonly GridFSTransactionState _transactionState;
    private Int64 _batchBytes;
    private Int32 _bufferedBytes;
    private Byte[]? _chunkBuffer;
    private Boolean _disposed;
    private Boolean _insertedFirstChunk;
    private Int64 _length;
    private Boolean _prepared;
    private UploadState _state;
    private Boolean _transactionStateChanged;

    public GridFSBucketUploadStream(GridFSBucket<TMetadata, TFileId> bucket,
                                    BsonValue fileId,
                                    Boolean idGenerated,
                                    String filename,
                                    BsonDocument? metadata,
                                    Int32 chunkSizeBytes,
                                    IClientSessionHandle? session,
                                    GridFSTransactionState transactionState)
    {
        _bucket = bucket;
        _fileId = fileId;
        _session = session;
        _transactionState = transactionState;

        _chunks = bucket.Chunks.Database.GetCollection<BsonDocument>(bucket.Chunks.CollectionNamespace.CollectionName, bucket.Chunks.Settings);
        _idGenerated = idGenerated;
        _filename = filename;
        _metadata = metadata;
        _chunkSizeBytes = chunkSizeBytes;
        _logger = bucket.Context.Logger;
    }

    public override Boolean CanRead => false;

    public override Boolean CanSeek => false;

    public override Boolean CanWrite => !_disposed && _state == UploadState.Open && !_transactionStateChanged;

    public override TFileId Id => _bucket.ReadCapturedFileId(_fileId);

    /// <summary>
    /// Gets the number of bytes written so far.
    /// </summary>
    public override Int64 Length => _length;

    /// <summary>
    /// Gets the number of bytes written so far. Setting it is not supported.
    /// </summary>
    public override Int64 Position
    {
        get => _length;
        set => throw new NotSupportedException("A GridFS upload stream cannot seek.");
    }

    /// <summary>
    /// Gets or sets the number of the next chunk. Only tests set it, to reach the chunk number limit.
    /// </summary>
    internal Int64 NextChunkNumber { get; set; }

    private Boolean TransactionStateChanged => _transactionStateChanged = _transactionStateChanged || _transactionState.HasChanged(_session);

    public override async Task AbortAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        switch (_state)
        {
            case UploadState.Faulted:
                EnsureTransactionStateUnchanged();
                return;
            case UploadState.Completing:
                throw new InvalidOperationException("The GridFS upload is already completing.");
            case UploadState.Aborted:
                throw new InvalidOperationException("The GridFS upload is already aborted.");
            case UploadState.Completed:
                throw new InvalidOperationException("The GridFS upload is already completed.");
        }

        EnsureTransactionStateUnchanged();
        _state = UploadState.Aborted;
        ReleaseBuffers();
        var token = _session?.IsInTransaction == true ? cancellationToken : CancellationToken.None;
        await CleanUpAsync(token).ConfigureAwait(false);
    }

    public override async Task<GridFSFile<TMetadata, TFileId>> CompleteAsync(CancellationToken cancellationToken = default)
    {
        EnsureWritable();
        _state = UploadState.Completing;
        var (document, file) = await PrepareCompletionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_session is null)
                await _bucket.FilesForInsert.InsertOneAsync(document, cancellationToken: cancellationToken).ConfigureAwait(false);
            else
                await _bucket.FilesForInsert.InsertOneAsync(_session, document, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _state = UploadState.Faulted;
            ReleaseBuffers();
            throw;
        }

        _state = UploadState.Completed;
        ReleaseBuffers();
        return file;
    }

    public override async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_state == UploadState.Open)
        {
            if (TransactionStateChanged)
            {
                LogChunksKeptAfterTransactionChange();
            }
            else
            {
                _state = UploadState.Aborted;
                try
                {
                    await CleanUpAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Cleaning up the aborted upload of GridFS file {FileId} in bucket {BucketName} failed; its chunks remain as orphans.",
                                       _fileId, _bucket.BucketName);
                }
            }
        }

        ReleaseBuffers();
    }

    public override void Flush() { }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override Int32 Read(Byte[] buffer, Int32 offset, Int32 count) => throw new NotSupportedException("A GridFS upload stream cannot be read.");

    public override Int64 Seek(Int64 offset, SeekOrigin origin) => throw new NotSupportedException("A GridFS upload stream cannot seek.");

    public override void SetLength(Int64 value) => throw new NotSupportedException("A GridFS upload stream cannot change its length.");

    public override void Write(Byte[] buffer, Int32 offset, Int32 count)
        => throw new NotSupportedException("A GridFS upload stream supports asynchronous writes only. Use WriteAsync.");

    public override void Write(ReadOnlySpan<Byte> buffer)
        => throw new NotSupportedException("A GridFS upload stream supports asynchronous writes only. Use WriteAsync.");

    public override Task WriteAsync(Byte[] buffer, Int32 offset, Int32 count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<Byte> buffer, CancellationToken cancellationToken = default)
    {
        EnsureWritable();
        await AbortIfCancellationRequestedAsync(cancellationToken).ConfigureAwait(false);
        while (!buffer.IsEmpty)
        {
            var chunkBuffer = _chunkBuffer ??= new Byte[_chunkSizeBytes];
            var count = Math.Min(buffer.Length, _chunkSizeBytes - _bufferedBytes);
            buffer.Span[..count].CopyTo(chunkBuffer.AsSpan(_bufferedBytes));
            buffer = buffer[count..];
            _bufferedBytes += count;
            _length = checked(_length + count);
            if (_bufferedBytes == _chunkSizeBytes)
                await AddChunkAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads <paramref name="source"/> to its end directly into the chunk buffer. An error of the source aborts the
    /// upload and is rethrown; a failure of the clean-up is only logged, so it never replaces the source's error.
    /// </summary>
    internal async Task CopyFromAsync(Stream source, CancellationToken cancellationToken)
    {
        EnsureWritable();
        while (true)
        {
            var chunkBuffer = _chunkBuffer ??= new Byte[_chunkSizeBytes];
            Int32 read;
            try
            {
                read = await source.ReadAsync(chunkBuffer.AsMemory(_bufferedBytes, _chunkSizeBytes - _bufferedBytes), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await AbortAfterErrorAsync().ConfigureAwait(false);
                throw;
            }

            if (read == 0)
                return;

            _bufferedBytes += read;
            _length = checked(_length + read);
            if (_bufferedBytes == _chunkSizeBytes)
                await AddChunkAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    protected override void Dispose(Boolean disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            if (_state == UploadState.Open)
            {
                _logger.LogWarning("The upload stream of GridFS file {FileId} in bucket {BucketName} was disposed synchronously before it was completed. " +
                                   "The upload was discarded without clean-up; use DisposeAsync to delete its chunks.",
                                   _fileId, _bucket.BucketName);
            }

            ReleaseBuffers();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Aborts the upload after a source, pre-insert completion, or validation error. A failure of the clean-up is only
    /// logged and never replaces the original error.
    /// </summary>
    private async Task AbortAfterErrorAsync()
    {
        _state = UploadState.Aborted;
        ReleaseBuffers();
        if (TransactionStateChanged)
        {
            // A delete outside the original transaction could remove chunks that its abort restored, such as those of a
            // file the transaction had deleted before uploading under the same ID.
            LogChunksKeptAfterTransactionChange();
            return;
        }

        try
        {
            await CleanUpAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Cleaning up the aborted upload of GridFS file {FileId} in bucket {BucketName} failed; its chunks remain as orphans.",
                               _fileId, _bucket.BucketName);
        }
    }

    private async Task AbortIfCancellationRequestedAsync(CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested)
            return;

        await AbortAfterErrorAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task AddChunkAsync(CancellationToken cancellationToken)
    {
        if (NextChunkNumber > Int32.MaxValue)
        {
            await AbortAfterErrorAsync().ConfigureAwait(false);
            throw new InvalidOperationException(
                $"The GridFS file {_fileId} cannot be stored with a chunk size of {_chunkSizeBytes} bytes: its chunk number would exceed {Int32.MaxValue}. " +
                "Use a larger chunk size.");
        }

        Byte[] data;
        if (_bufferedBytes == _chunkSizeBytes && _chunkBuffer is { } fullChunk)
        {
            // A full chunk takes over the buffer, and the next write allocates a new one.
            data = fullChunk;
            _chunkBuffer = null;
        }
        else
        {
            data = _chunkBuffer.AsSpan(0, _bufferedBytes).ToArray();
        }

        _batch.Add(new BsonDocument
        {
            { GridFSWireFormat.IdElement, ObjectId.GenerateNewId() },
            { GridFSWireFormat.ChunkFilesIdElement, _fileId },
            { GridFSWireFormat.ChunkNumberElement, (Int32)NextChunkNumber },
            { GridFSWireFormat.ChunkDataElement, new BsonBinaryData(data) }
        });
        NextChunkNumber++;
        _batchBytes += data.Length;
        _bufferedBytes = 0;

        if (_batch.Count >= MaximumBatchChunks || _batchBytes + _chunkSizeBytes > MaximumBatchBytes)
            await FlushBatchAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task CleanUpAsync(CancellationToken cancellationToken)
    {
        if (!_insertedFirstChunk)
            return;

        var indexState = _bucket.Context.IndexCache.TryGet(_bucket.DatabaseName, _bucket.BucketName);
        if (!_idGenerated && indexState?.HasUniqueChunksIndex != true)
        {
            _logger.LogWarning("The aborted upload of GridFS file {FileId} in bucket {BucketName} leaves orphaned chunks: without a confirmed non-partial " +
                               "unique index on {{ files_id: 1, n: 1 }}, they could belong to another upload with the same ID. Remove them with " +
                               "DeleteOrphanedChunksAsync once no upload with this ID is running.",
                               _fileId, _bucket.BucketName);
            return;
        }

        var filter = GridFSBucket<TMetadata, TFileId>.CreateSerializedIdFilter<BsonDocument>(GridFSWireFormat.ChunkFilesIdElement, _fileId);
        var options = new DeleteOptions
        {
            Collation = Collation.Simple
        };
        if (_session is null)
            await _chunks.DeleteManyAsync(filter, options, cancellationToken).ConfigureAwait(false);
        else
            await _chunks.DeleteManyAsync(_session, filter, options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the checks that precede the first write of this upload: the lazy index check and, for a caller-supplied ID,
    /// the confirmation of a non-partial unique chunks index and the check that no file with this ID exists. A failed
    /// driver call faults the stream; a failed check aborts it. Both happen before anything is written.
    /// </summary>
    private async Task EnsurePreparedAsync(CancellationToken cancellationToken)
    {
        if (_prepared)
            return;

        GridFSIndexState indexState;
        var fileExists = false;
        try
        {
            indexState = await _bucket.EnsureIndexesLazilyAsync(_session, cancellationToken).ConfigureAwait(false);
            // An ordinary command on the session can clear the driver's completed transaction identity.
            EnsureTransactionStateUnchanged();
            if (!_idGenerated && indexState.HasUniqueChunksIndex)
                fileExists = await _bucket.FileExistsBySerializedIdAsync(_fileId, _session, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            _state = UploadState.Aborted;
            ReleaseBuffers();
            throw;
        }
        catch
        {
            _state = UploadState.Faulted;
            ReleaseBuffers();
            throw;
        }

        if (!_idGenerated && !indexState.HasUniqueChunksIndex)
        {
            _state = UploadState.Aborted;
            ReleaseBuffers();
            throw new InvalidOperationException(
                $"GridFS bucket '{_bucket.BucketName}' has no confirmed non-partial unique index on {{ files_id: 1, n: 1 }}. " +
                "Establish a committed index of that kind and call EnsureIndexesAsync to refresh the index cache, or upload with a generated ID. " +
                "The index must be visible on standalone servers and sharded or load-balanced deployments, with Stable API strict mode, or in the local database.");
        }

        if (fileExists)
        {
            _state = UploadState.Aborted;
            ReleaseBuffers();
            throw new InvalidOperationException($"GridFS bucket '{_bucket.BucketName}' already has a file with the ID {_fileId}.");
        }

        _prepared = true;
    }

    private void EnsureTransactionStateUnchanged()
    {
        if (TransactionStateChanged)
        {
            throw new InvalidOperationException(
                $"The transaction state of the session changed since the upload stream of GridFS file {_fileId} was opened. Open a new upload stream " +
                "in the current transaction.");
        }
    }

    private void EnsureWritable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        switch (_state)
        {
            case UploadState.Completing:
                throw new InvalidOperationException("The GridFS upload is already completing.");
            case UploadState.Faulted:
                throw new InvalidOperationException("The GridFS upload stream is faulted after a failed write and accepts no further writes.");
            case UploadState.Aborted:
                throw new InvalidOperationException("The GridFS upload is aborted.");
            case UploadState.Completed:
                throw new InvalidOperationException("The GridFS upload is already completed.");
        }

        EnsureTransactionStateUnchanged();
    }

    private async Task FlushBatchAsync(CancellationToken cancellationToken)
    {
        if (_batch.Count == 0)
            return;

        // A source read by UploadFromStreamAsync may end the transaction between two batches. The batch is then not
        // written, because it would be committed on its own outside the transaction.
        EnsureTransactionStateUnchanged();
        await AbortIfCancellationRequestedAsync(cancellationToken).ConfigureAwait(false);
        await EnsurePreparedAsync(cancellationToken).ConfigureAwait(false);
        // Index preparation runs outside the upload session and can call application code.
        EnsureTransactionStateUnchanged();
        await AbortIfCancellationRequestedAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_session is null)
                await _chunks.InsertManyAsync(_batch, cancellationToken: cancellationToken).ConfigureAwait(false);
            else
                await _chunks.InsertManyAsync(_session, _batch, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _state = UploadState.Faulted;
            ReleaseBuffers();
            throw;
        }

        _insertedFirstChunk = true;
        _batch.Clear();
        _batchBytes = 0;
    }

    private void LogChunksKeptAfterTransactionChange()
    {
        if (!_insertedFirstChunk)
            return;

        _logger.LogWarning("The transaction state of the session changed while the upload of GridFS file {FileId} in bucket {BucketName} was open, so its " +
                           "chunks were not deleted. Chunks it wrote outside a transaction or in a committed transaction remain as orphans; remove " +
                           "them with DeleteOrphanedChunksAsync once no upload with this ID is running.",
                           _fileId, _bucket.BucketName);
    }

    private async Task<(BsonDocument Document, GridFSFile<TMetadata, TFileId> File)> PrepareCompletionAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_bufferedBytes > 0)
                await AddChunkAsync(cancellationToken).ConfigureAwait(false);

            await FlushBatchAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await EnsurePreparedAsync(cancellationToken).ConfigureAwait(false);

            var now = _bucket.Context.TimeProvider.GetUtcNow().UtcDateTime;
            var document = new BsonDocument
            {
                { GridFSWireFormat.IdElement, _fileId },
                { GridFSWireFormat.FileFilenameElement, _filename },
                { GridFSWireFormat.FileLengthElement, new BsonInt64(_length) },
                { GridFSWireFormat.FileChunkSizeElement, _chunkSizeBytes },
                { GridFSWireFormat.FileUploadDateElement, new BsonDateTime(now) }
            };
            if (_metadata is not null)
                document.Add(GridFSWireFormat.FileMetadataElement, _metadata);

            var file = BsonSerializer.Deserialize<GridFSFile<TMetadata, TFileId>>(document.ToBson());
            // The clock and serializers run application code, which could end the transaction that holds the chunks; the files
            // document would then be stored without them.
            EnsureTransactionStateUnchanged();
            cancellationToken.ThrowIfCancellationRequested();
            return (document, file);
        }
        catch when (_state == UploadState.Completing)
        {
            await AbortAfterErrorAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void ReleaseBuffers()
    {
        _chunkBuffer = null;
        _bufferedBytes = 0;
        _batch.Clear();
        _batchBytes = 0;
    }

    private enum UploadState
    {
        Open,
        Completing,
        Faulted,
        Aborted,
        Completed
    }
}
