// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using MongoDB.Bson;
using MongoDB.Driver;
using System.Runtime.ExceptionServices;

/// <summary>
/// The download stream of <see cref="GridFSBucket{TMetadata,TFileId}"/>. It reads chunks with a cursor whose batches
/// hold at most 16 chunks and 16 MiB of chunk data, but always at least one chunk.
/// </summary>
internal sealed class GridFSBucketDownloadStream<TMetadata, TFileId> : GridFSDownloadStream<TMetadata, TFileId>
    where TMetadata : class
    where TFileId : notnull
{
    private const Int64 MaximumBatchBytes = 16 * 1024 * 1024;
    private const Int32 MaximumBatchChunks = 16;

    private readonly GridFSBucket<TMetadata, TFileId> _bucket;
    private readonly IClientSessionHandle? _session;
    private readonly GridFSStoredFile _stored;
    private IEnumerator<BsonDocument>? _batch;
    private Byte[]? _chunkData;
    private Int64 _chunkNumber = -1;
    private IAsyncCursor<BsonDocument>? _cursor;
    private Boolean _cursorHasFetched;
    private Int64? _cursorNextChunkNumber;
    private Boolean _disposed;
    private ExceptionDispatchInfo? _failure;
    private Boolean _fullReadChecked;
    private Boolean _isFullRead = true;
    private String? _pendingCorruption;
    private Int64 _position;
    private Int64? _resumedAfterChunkNumber;

    public GridFSBucketDownloadStream(GridFSBucket<TMetadata, TFileId> bucket, GridFSStoredFile stored, IClientSessionHandle? session)
    {
        _bucket = bucket;
        _stored = stored;
        _session = session;
        File = stored.ToFile<TMetadata, TFileId>();
    }

    public override Boolean CanRead => !_disposed;

    public override Boolean CanSeek => !_disposed;

    public override Boolean CanWrite => false;

    public override GridFSFile<TMetadata, TFileId> File { get; }

    public override Int64 Length
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _stored.Length;
        }
    }

    public override Int64 Position
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _position;
        }
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Seek(value, SeekOrigin.Begin);
        }
    }

    public override async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        DisposeCursor();
        _chunkData = null;
        await base.DisposeAsync().ConfigureAwait(false);
    }

    public override void Flush() { }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override Int32 Read(Byte[] buffer, Int32 offset, Int32 count)
        => throw new NotSupportedException("A GridFS download stream supports asynchronous reads only. Use ReadAsync.");

    public override Int32 Read(Span<Byte> buffer)
        => throw new NotSupportedException("A GridFS download stream supports asynchronous reads only. Use ReadAsync.");

    public override Task<Int32> ReadAsync(Byte[] buffer, Int32 offset, Int32 count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask<Int32> ReadAsync(Memory<Byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty)
            return 0;

        if (_position >= _stored.Length)
        {
            await CheckCompletedFullReadAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        var chunk = await ReadChunkAtPositionAsync(cancellationToken).ConfigureAwait(false);
        var count = Math.Min(buffer.Length, chunk.Length);
        if (count == _stored.Length - _position)
            await CheckCompletedFullReadAsync(cancellationToken).ConfigureAwait(false);

        chunk.Span[..count].CopyTo(buffer.Span);
        _position += count;
        return count;
    }

    public override Int64 Seek(Int64 offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _stored.Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, null)
        };
        if (position < 0)
            throw new IOException("A GridFS download stream cannot seek before its beginning.");

        if (position != _position)
        {
            _isFullRead = false;
            _cursorNextChunkNumber = null;
            _failure = null;
            _pendingCorruption = null;
        }

        _position = position;
        return position;
    }

    public override void SetLength(Int64 value) => throw new NotSupportedException("A GridFS download stream cannot change its length.");

    public override void Write(Byte[] buffer, Int32 offset, Int32 count) => throw new NotSupportedException("A GridFS download stream is read-only.");

    /// <summary>
    /// Returns the rest of the chunk at the current position and moves past it, or <c>null</c> at the end of the file.
    /// Full downloads read the file chunk by chunk with it, without copying the chunks.
    /// </summary>
    internal async Task<ReadOnlyMemory<Byte>?> ReadNextChunkAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_position >= _stored.Length)
        {
            await CheckCompletedFullReadAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var chunk = await ReadChunkAtPositionAsync(cancellationToken).ConfigureAwait(false);
        _position += chunk.Length;
        return chunk;
    }

    protected override void Dispose(Boolean disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            DisposeCursor();
            _chunkData = null;
        }

        base.Dispose(disposing);
    }

    private static Int64? ReadChunkNumber(BsonDocument chunk)
        => GridFSStoredFile.TryReadIntegral(chunk.GetValue(GridFSWireFormat.ChunkNumberElement, BsonNull.Value), out var number) ? number : null;

    /// <summary>
    /// Checks once when the caller reaches the end of a full read. A copy checks after its last destination write.
    /// A detected change is thrown again by every later read until a seek changes the position.
    /// </summary>
    private async Task CheckCompletedFullReadAsync(CancellationToken cancellationToken)
    {
        if (!_isFullRead || _fullReadChecked)
            return;

        _failure?.Throw();
        try
        {
            await EnsureUnchangedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (GridFSFileChangedException exception)
        {
            _failure = ExceptionDispatchInfo.Capture(exception);
            throw;
        }

        _fullReadChecked = true;
    }

    /// <summary>
    /// Returns the exception for a corrupt file, unless the file changed since the read started: then it throws
    /// <see cref="GridFSFileChangedException"/>, because the corruption may come from the concurrent change.
    /// </summary>
    private async Task<GridFSCorruptFileException> CorruptAsync(String reason, CancellationToken cancellationToken)
    {
        // The corruption is kept before the version lookup, because the failed check may have consumed chunks from the
        // cursor: when the lookup is cancelled or fails, the next read runs it again instead of reading on.
        _pendingCorruption = reason;
        DisposeCursor();
        await EnsureUnchangedAsync(cancellationToken).ConfigureAwait(false);
        return GridFSStoredFile.Corrupt(_stored.Id, _bucket.BucketName, reason);
    }

    private void DisposeCursor()
    {
        _batch?.Dispose();
        _batch = null;
        _cursor?.Dispose();
        _cursor = null;
    }

    private async Task EnsureUnchangedAsync(CancellationToken cancellationToken)
    {
        var current = await _bucket.FindFileDocumentAsync(_stored.Id, _session, GridFSStoredFile.VersionProjection, cancellationToken).ConfigureAwait(false);
        if (current is null || !_stored.IsSameVersion(current))
        {
            throw new GridFSFileChangedException(
                $"The GridFS file {_stored.Id} in bucket '{_bucket.BucketName}' was changed or deleted while it was read. Read it again.");
        }
    }

    private async Task<Byte[]> GetChunkAsync(Int64 chunkNumber, CancellationToken cancellationToken)
    {
        if (_chunkNumber == chunkNumber && _chunkData is not null)
            return _chunkData;

        if (_cursor is null || _cursorNextChunkNumber != chunkNumber)
            await OpenCursorAsync(chunkNumber, cancellationToken).ConfigureAwait(false);

        var chunk = await NextChunkDocumentAsync(cancellationToken).ConfigureAwait(false);

        // A resumed full read returns the chunk it read last again, which was already checked.
        if (_resumedAfterChunkNumber is { } resumedAfter)
        {
            _resumedAfterChunkNumber = null;
            if (chunk is not null && ReadChunkNumber(chunk) == resumedAfter)
                chunk = await NextChunkDocumentAsync(cancellationToken).ConfigureAwait(false);
        }

        if (chunk is null)
            throw await CorruptAsync($"chunk {chunkNumber} is missing", cancellationToken).ConfigureAwait(false);

        var number = ReadChunkNumber(chunk);
        if (number is null)
        {
            throw await CorruptAsync($"a chunk has the invalid number {chunk.GetValue(GridFSWireFormat.ChunkNumberElement, BsonNull.Value)} where chunk {chunkNumber} was expected",
                                     cancellationToken).ConfigureAwait(false);
        }

        if (number > chunkNumber)
            throw await CorruptAsync($"chunk {chunkNumber} is missing", cancellationToken).ConfigureAwait(false);

        if (number < chunkNumber)
            throw await CorruptAsync($"chunk {number} is out of order where chunk {chunkNumber} was expected", cancellationToken).ConfigureAwait(false);

        // The type is checked on the raw value, so a chunk whose data is a string is corrupt and not converted.
        if (!chunk.TryGetValue(GridFSWireFormat.ChunkDataElement, out var dataValue) || dataValue is not BsonBinaryData binary)
            throw await CorruptAsync($"the data of chunk {chunkNumber} is not binary", cancellationToken).ConfigureAwait(false);

        var expectedSize = _stored.ExpectedChunkSize(chunkNumber);
        if (binary.Bytes.Length != expectedSize)
        {
            throw await CorruptAsync($"chunk {chunkNumber} has {binary.Bytes.Length} bytes instead of {expectedSize}", cancellationToken)
                .ConfigureAwait(false);
        }

        _cursorNextChunkNumber = chunkNumber + 1;

        // Check for extra chunks before exposing any of the final chunk. The file version is checked when the caller
        // finishes consuming the bytes, since it can take several reads to consume one buffered chunk.
        if (chunkNumber == _stored.LastChunkNumber && _isFullRead)
        {
            if (await NextChunkDocumentAsync(cancellationToken).ConfigureAwait(false) is { } extra)
            {
                throw await CorruptAsync($"it has an extra chunk {extra.GetValue(GridFSWireFormat.ChunkNumberElement, BsonNull.Value)} after its last chunk {chunkNumber}",
                                         cancellationToken).ConfigureAwait(false);
            }

            DisposeCursor();
        }

        _chunkNumber = chunkNumber;
        _chunkData = binary.Bytes;
        return _chunkData;
    }

    private async Task<BsonDocument?> NextChunkDocumentAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_batch?.MoveNext() == true)
                return _batch.Current;

            if (_cursor is null)
                return null;

            if (_cursorHasFetched && _bucket.BetweenDownloadBatchesHook is { } hook)
                await hook.Invoke(cancellationToken).ConfigureAwait(false);

            _batch?.Dispose();
            _batch = null;
            if (!await _cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                DisposeCursor();
                return null;
            }

            _cursorHasFetched = true;
            _batch = _cursor.Current.GetEnumerator();
        }
    }

    private async Task OpenCursorAsync(Int64 chunkNumber, CancellationToken cancellationToken)
    {
        DisposeCursor();
        var filter = GridFSBucket<TMetadata, TFileId>.CreateChunkFileIdFilter(_stored.Id);

        // A full read starts without a filter on n, so chunks with an invalid number are found as extra chunks. A full
        // read that resumes after a failed batch fetch also returns the chunk it read last and every chunk whose number
        // is not a number, so a duplicate or an invalid chunk at the point where it resumes is still found.
        _resumedAfterChunkNumber = null;
        if (!_isFullRead)
        {
            filter.Add(GridFSWireFormat.ChunkNumberElement, new BsonDocument("$gte", chunkNumber));
        }
        else if (chunkNumber > 0)
        {
            filter.Add(GridFSWireFormat.ChunkNumberElement, new BsonDocument("$not", new BsonDocument("$lt", chunkNumber - 1)));
            _resumedAfterChunkNumber = chunkNumber - 1;
        }

        var options = new FindOptions<BsonDocument>
        {
            Sort = new BsonDocument(GridFSWireFormat.ChunkNumberElement, 1),
            Projection = new BsonDocument
            {
                { GridFSWireFormat.IdElement, 0 },
                { GridFSWireFormat.ChunkNumberElement, 1 },
                { GridFSWireFormat.ChunkDataElement, 1 }
            },
            Collation = Collation.Simple,
            BatchSize = (Int32)Math.Max(1, Math.Min(MaximumBatchChunks, MaximumBatchBytes / _stored.ChunkSizeBytes))
        };
        _cursor = _session is null
            ? await _bucket.ChunksRaw.FindAsync(filter, options, cancellationToken).ConfigureAwait(false)
            : await _bucket.ChunksRaw.FindAsync(_session, filter, options, cancellationToken).ConfigureAwait(false);
        _cursorHasFetched = false;
        _cursorNextChunkNumber = chunkNumber;
    }

    private async Task<ReadOnlyMemory<Byte>> ReadChunkAtPositionAsync(CancellationToken cancellationToken)
    {
        _failure?.Throw();
        var chunkNumber = _position / _stored.ChunkSizeBytes;
        var offset = (Int32)(_position % _stored.ChunkSizeBytes);
        Byte[] data;
        try
        {
            data = _pendingCorruption is { } reason
                ? throw await CorruptAsync(reason, cancellationToken).ConfigureAwait(false)
                : await GetChunkAsync(chunkNumber, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is GridFSCorruptFileException or GridFSFileChangedException)
        {
            // The failed check may have consumed chunks from the cursor, so reading on could skip the corruption. Every
            // later read throws again until a seek to another position, which also ends the full read.
            DisposeCursor();
            _failure = ExceptionDispatchInfo.Capture(exception);
            throw;
        }
        catch
        {
            // A failed or cancelled fetch may have consumed a batch on the server, so the next read reopens the cursor at
            // this chunk instead of reading on.
            DisposeCursor();
            throw;
        }

        return data.AsMemory(offset);
    }
}
