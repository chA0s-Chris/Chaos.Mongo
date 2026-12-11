// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using MongoDB.Bson;
using MongoDB.Driver;

/// <summary>
/// A GridFS bucket whose files have <see cref="ObjectId"/> IDs.
/// </summary>
/// <typeparam name="TMetadata">The type of the files' metadata.</typeparam>
public interface IGridFSBucket<TMetadata> : IGridFSBucket<TMetadata, ObjectId>
    where TMetadata : class
{
    /// <summary>
    /// Opens a stream that uploads a file with a generated <see cref="ObjectId"/>, available as
    /// <see cref="GridFSUploadStream{TMetadata,TFileId}.Id"/>.
    /// </summary>
    /// <param name="filename">The file's name.</param>
    /// <param name="options">The upload options, or <c>null</c> for the defaults.</param>
    /// <param name="session">The session for every write, or <c>null</c> to write without one.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The upload stream.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="filename"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The metadata does not serialize to a BSON document.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The chunk size of the options is out of range.</exception>
    /// <exception cref="InvalidOperationException">Outside a transaction, the bucket's write concern is unacknowledged.</exception>
    /// <remarks>
    /// Index preparation runs before the first server write, so it can fail during
    /// <see cref="Stream.WriteAsync(ReadOnlyMemory{Byte},CancellationToken)"/> or
    /// <see cref="GridFSUploadStream{TMetadata,TFileId}.CompleteAsync"/>. The stream is bound to the session's
    /// transaction state when opened. Keep that state unchanged until the stream is closed.
    /// </remarks>
    Task<GridFSUploadStream<TMetadata, ObjectId>> OpenUploadStreamAsync(String filename,
                                                                        GridFSUploadOptions<TMetadata>? options = null,
                                                                        IClientSessionHandle? session = null,
                                                                        CancellationToken cancellationToken = default);

    /// <summary>
    /// Uploads a file with a generated <see cref="ObjectId"/> from memory.
    /// </summary>
    /// <param name="filename">The file's name.</param>
    /// <param name="content">The file's content.</param>
    /// <param name="options">The upload options, or <c>null</c> for the defaults.</param>
    /// <param name="session">The session for every write, or <c>null</c> to write without one.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The stored file, including its generated ID.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="filename"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The metadata does not serialize to a BSON document.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The chunk size of the options is out of range.</exception>
    /// <exception cref="InvalidOperationException">
    /// The bucket uses unacknowledged writes outside a transaction, or the bucket's indexes could not be prepared during a transaction.
    /// </exception>
    Task<GridFSFile<TMetadata, ObjectId>> UploadFromBytesAsync(String filename,
                                                               ReadOnlyMemory<Byte> content,
                                                               GridFSUploadOptions<TMetadata>? options = null,
                                                               IClientSessionHandle? session = null,
                                                               CancellationToken cancellationToken = default);

    /// <summary>
    /// Uploads a file with a generated <see cref="ObjectId"/> from <paramref name="source"/>.
    /// </summary>
    /// <param name="filename">The file's name.</param>
    /// <param name="source">The stream to read the content from.</param>
    /// <param name="options">The upload options, or <c>null</c> for the defaults.</param>
    /// <param name="session">The session for every write, or <c>null</c> to write without one.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The stored file, including its generated ID.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="filename"/> or <paramref name="source"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">
    /// The source cannot read, the metadata does not serialize to a BSON document, or the source cannot seek in a transaction.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The chunk size of the options is out of range.</exception>
    /// <exception cref="InvalidOperationException">
    /// The bucket uses unacknowledged writes outside a transaction, its indexes could not be prepared during a transaction,
    /// or reading the source changed the session's transaction.
    /// </exception>
    /// <exception cref="IOException">Rewinding after a successful read failed with a retryable transaction error.</exception>
    /// <exception cref="AggregateException">The upload failed and the transactional source could not be rewound.</exception>
    /// <inheritdoc cref="IGridFSBucket{TMetadata,TFileId}.UploadFromStreamAsync" path="//remarks"/>
    Task<GridFSFile<TMetadata, ObjectId>> UploadFromStreamAsync(String filename,
                                                                Stream source,
                                                                GridFSUploadOptions<TMetadata>? options = null,
                                                                IClientSessionHandle? session = null,
                                                                CancellationToken cancellationToken = default);
}
