// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

/// <summary>
/// A read-only, seekable stream over the content of a GridFS file.
/// </summary>
/// <typeparam name="TMetadata">The type of the file's metadata.</typeparam>
/// <typeparam name="TFileId">The type of the file's ID.</typeparam>
/// <remarks>
///     <para>
///     Only the asynchronous reads do I/O, apart from closing the driver's cursor: disposing a stream that was not read to
///     the end, and the first read after a seek, close the cursor on the server, which the driver does synchronously.
///     <see cref="System.IO.Stream.Read(Byte[],Int32,Int32)"/> and
///     <see cref="System.IO.Stream.Write(Byte[],Int32,Int32)"/> throw <see cref="NotSupportedException"/>, while
///     <see cref="System.IO.Stream.Seek"/>, <see cref="System.IO.Stream.Position"/> and
///     <see cref="System.IO.Stream.Length"/> work synchronously.
///     </para>
///     <para>
///     The stream reads chunks in batches and holds at most one chunk plus one batch in memory. Read from the start to
///     the end without a seek, it validates every chunk, detects extra chunks, and throws
///     <see cref="GridFSFileChangedException"/> when the file changed while it was read. A read after a seek validates
///     only the chunks it reads. A stream opened with a session uses it for every read and must not outlive it; inside a
///     transaction, finish reading before the transaction ends.
///     </para>
/// </remarks>
public abstract class GridFSDownloadStream<TMetadata, TFileId> : Stream
    where TMetadata : class
    where TFileId : notnull
{
    /// <summary>
    /// Initializes a new instance of the <see cref="GridFSDownloadStream{TMetadata,TFileId}"/> class, for example for a
    /// test double.
    /// </summary>
    protected GridFSDownloadStream() { }

    /// <summary>
    /// Gets the file the stream reads.
    /// </summary>
    public abstract GridFSFile<TMetadata, TFileId> File { get; }
}
