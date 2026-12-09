// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using MongoDB.Driver;

/// <summary>
/// A GridFS bucket: files stored in the collections <c>{BucketName}.files</c> and <c>{BucketName}.chunks</c>, with
/// metadata of type <typeparamref name="TMetadata"/> and IDs of type <typeparamref name="TFileId"/>.
/// </summary>
/// <typeparam name="TMetadata">The type of the files' metadata.</typeparam>
/// <typeparam name="TFileId">The type of the files' IDs.</typeparam>
/// <remarks>Instances are thread-safe singletons.</remarks>
public interface IGridFSBucket<TMetadata, TFileId>
    where TMetadata : class
    where TFileId : notnull
{
    /// <summary>
    /// Gets the bucket name.
    /// </summary>
    String BucketName { get; }

    /// <summary>
    /// Gets the files collection, to query, aggregate and update the files documents with the collection API, also in
    /// the caller's session.
    /// </summary>
    /// <remarks>
    /// Changing <c>length</c>, <c>chunkSize</c> or the ID through this collection corrupts the file. Inserting files
    /// documents directly creates files without content.
    /// </remarks>
    IMongoCollection<GridFSFile<TMetadata, TFileId>> Files { get; }

    /// <summary>
    /// Creates the missing indexes of the bucket, regardless of the documents it holds: <c>{ filename: 1, uploadDate: 1 }</c>
    /// on the files collection and a unique <c>{ files_id: 1, n: 1 }</c> on the chunks collection. Existing indexes with
    /// the same keys count as present, whatever their names. Never runs in a caller's session.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the indexes exist.</returns>
    /// <remarks>
    /// A warning is logged when the chunks collection has no non-partial unique index on <c>{ files_id: 1, n: 1 }</c>,
    /// for example because a non-unique one already existed.
    /// </remarks>
    Task EnsureIndexesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a stream that uploads a file with the given ID. The file is stored when
    /// <see cref="GridFSUploadStream{TMetadata,TFileId}.CompleteAsync"/> is called.
    /// </summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="filename">The file's name.</param>
    /// <param name="options">The upload options, or <c>null</c> for the defaults.</param>
    /// <param name="session">The session for every write, or <c>null</c> to write without one.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The upload stream.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="filename"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">
    /// The ID serializes to a BSON array, regular expression, undefined value, all-zero timestamp or document with
    /// fields disallowed in <c>_id</c>. The metadata does not serialize to a BSON document.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The chunk size of the options is out of range.</exception>
    /// <exception cref="InvalidOperationException">
    /// Outside a transaction, the bucket's write concern is unacknowledged. For a caller-supplied ID, the chunks collection
    /// has no non-partial unique index on <c>{ files_id: 1, n: 1 }</c>, or a file with the ID exists. Inside a transaction
    /// that has already used the bucket, its missing indexes could not be created.
    /// </exception>
    /// <remarks>
    /// The stream is bound to the session's transaction state when it is opened. Keep that state unchanged until the
    /// stream is closed. The index and ID checks run before the first server write, so their
    /// <see cref="InvalidOperationException"/> comes from
    /// <see cref="Stream.WriteAsync(ReadOnlyMemory{Byte},CancellationToken)"/> or
    /// <see cref="GridFSUploadStream{TMetadata,TFileId}.CompleteAsync"/>.
    /// </remarks>
    Task<GridFSUploadStream<TMetadata, TFileId>> OpenUploadStreamAsync(TFileId id,
                                                                       String filename,
                                                                       GridFSUploadOptions<TMetadata>? options = null,
                                                                       IClientSessionHandle? session = null,
                                                                       CancellationToken cancellationToken = default);

    /// <summary>
    /// Uploads a file with the given ID from memory. The chunks are written first and the files document last.
    /// </summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="filename">The file's name.</param>
    /// <param name="content">The file's content. Unlike a stream, it can be uploaded again when a transaction is retried.</param>
    /// <param name="options">The upload options, or <c>null</c> for the defaults.</param>
    /// <param name="session">The session for every write, or <c>null</c> to write without one.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The stored file.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="filename"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">
    /// The ID serializes to a BSON array, regular expression, undefined value, all-zero timestamp or document with
    /// fields disallowed in <c>_id</c>. The metadata does not serialize to a BSON document.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The chunk size of the options is out of range.</exception>
    /// <exception cref="InvalidOperationException">
    /// Outside a transaction, the bucket's write concern is unacknowledged. For a caller-supplied ID, the chunks collection
    /// has no non-partial unique index on <c>{ files_id: 1, n: 1 }</c>, or a file with the ID exists. Inside a transaction
    /// that has already used the bucket, its missing indexes could not be created.
    /// </exception>
    Task<GridFSFile<TMetadata, TFileId>> UploadFromBytesAsync(TFileId id,
                                                              String filename,
                                                              ReadOnlyMemory<Byte> content,
                                                              GridFSUploadOptions<TMetadata>? options = null,
                                                              IClientSessionHandle? session = null,
                                                              CancellationToken cancellationToken = default);

    /// <summary>
    /// Uploads a file with the given ID from <paramref name="source"/>, read from its current position to its end.
    /// </summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="filename">The file's name.</param>
    /// <param name="source">The stream to read the content from.</param>
    /// <param name="options">The upload options, or <c>null</c> for the defaults.</param>
    /// <param name="session">The session for every write, or <c>null</c> to write without one.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The stored file.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/>, <paramref name="filename"/> or <paramref name="source"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">
    /// The ID serializes to a BSON array, regular expression, undefined value, all-zero timestamp or document with
    /// fields disallowed in <c>_id</c>. The metadata does not serialize to a BSON document. The source cannot be read, or the session is in
    /// a transaction and the source cannot seek.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The chunk size of the options is out of range.</exception>
    /// <exception cref="InvalidOperationException">
    /// Outside a transaction, the bucket's write concern is unacknowledged. For a caller-supplied ID, the chunks collection
    /// has no non-partial unique index on <c>{ files_id: 1, n: 1 }</c>, or a file with the ID exists. Inside a transaction
    /// that has already used the bucket, its missing indexes could not be created.
    /// Reading the source ended or replaced the session's transaction; the upload then writes no further chunks.
    /// </exception>
    /// <exception cref="IOException">Rewinding after a successful read failed with a retryable transaction error.</exception>
    /// <exception cref="AggregateException">The upload failed and the transactional source could not be rewound.</exception>
    /// <remarks>
    ///     <para>
    ///     Inside a transaction the source must be seekable: the upload returns it to its starting position afterwards, so
    ///     a callback of <c>ExecuteInTransactionAsync</c> that is retried after a transient error reads the same content.
    ///     The upload holds at most one chunk plus one batch of chunks in memory. An error of the source aborts the upload.
    ///     </para>
    ///     <para>
    ///     Before its first write, an upload checks the bucket's indexes once per service provider, outside the session. With
    ///     automatic index creation, missing indexes are created when the files collection is empty or the bucket is
    ///     registered. Inside a transaction, index creation is limited to five seconds, because it waits for a transaction
    ///     that has already used the bucket; create the indexes with <see cref="EnsureIndexesAsync"/> before such a
    ///     transaction starts.
    ///     </para>
    /// </remarks>
    Task<GridFSFile<TMetadata, TFileId>> UploadFromStreamAsync(TFileId id,
                                                               String filename,
                                                               Stream source,
                                                               GridFSUploadOptions<TMetadata>? options = null,
                                                               IClientSessionHandle? session = null,
                                                               CancellationToken cancellationToken = default);
}
