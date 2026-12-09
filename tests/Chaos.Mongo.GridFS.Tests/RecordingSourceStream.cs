// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests;

/// <summary>
/// A read-only source stream over a byte array that counts the bytes read, so tests can check that a source was not
/// read, or how much of it was read when a command started.
/// </summary>
public sealed class RecordingSourceStream : Stream
{
    private readonly Boolean _canSeek;
    private readonly Byte[] _content;
    private Int64 _position;

    public RecordingSourceStream(Byte[] content, Boolean canSeek = true)
    {
        _content = content;
        _canSeek = canSeek;
    }

    /// <summary>
    /// Gets or sets an action that every read runs after it copied its bytes, with the position it reached.
    /// </summary>
    public Action<Int64>? AfterReadAction { get; set; }

    /// <summary>
    /// Gets the number of bytes read so far.
    /// </summary>
    public Int64 BytesRead => Interlocked.Read(ref _position);

    public override Boolean CanRead
    {
        get
        {
            CanReadGetterAction?.Invoke();
            return true;
        }
    }

    /// <summary>
    /// Gets or sets an action that reading <see cref="CanRead"/> runs before it returns.
    /// </summary>
    public Action? CanReadGetterAction { get; set; }

    public override Boolean CanSeek => _canSeek;

    public override Boolean CanWrite => false;

    /// <summary>
    /// Gets or sets an action that a read at the end of the content runs before it reports the end.
    /// </summary>
    public Action? EndOfContentAction { get; set; }

    /// <summary>
    /// Gets or sets an exception that a read at the end of the content throws instead of reporting the end.
    /// </summary>
    public Exception? EndOfContentException { get; set; }

    public override Int64 Length => _canSeek ? _content.Length : throw new NotSupportedException();

    public override Int64 Position
    {
        get
        {
            if (!_canSeek)
                throw new NotSupportedException();

            PositionGetterAction?.Invoke();
            return _position;
        }
        set
        {
            if (!_canSeek)
                throw new NotSupportedException();

            if (PositionSetterException is not null)
                throw PositionSetterException;

            Interlocked.Exchange(ref _position, value);
        }
    }

    /// <summary>
    /// Gets or sets an action that reading <see cref="Position"/> runs before it returns the position.
    /// </summary>
    public Action? PositionGetterAction { get; set; }

    /// <summary>
    /// Gets or sets an exception that setting <see cref="Position"/> throws.
    /// </summary>
    public Exception? PositionSetterException { get; set; }

    public override void Flush() { }

    public override Int32 Read(Byte[] buffer, Int32 offset, Int32 count) => Read(buffer.AsSpan(offset, count));

    public override Int32 Read(Span<Byte> buffer)
    {
        if (_position == _content.Length)
        {
            if (EndOfContentException is not null)
                throw EndOfContentException;

            EndOfContentAction?.Invoke();
        }

        var count = (Int32)Math.Min(buffer.Length, _content.Length - _position);
        _content.AsSpan((Int32)_position, count).CopyTo(buffer);
        Interlocked.Add(ref _position, count);
        AfterReadAction?.Invoke(_position);
        return count;
    }

    public override ValueTask<Int32> ReadAsync(Memory<Byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Read(buffer.Span));
    }

    public override Task<Int32> ReadAsync(Byte[] buffer, Int32 offset, Int32 count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Int64 Seek(Int64 offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(Int64 value) => throw new NotSupportedException();

    public override void Write(Byte[] buffer, Int32 offset, Int32 count) => throw new NotSupportedException();
}
