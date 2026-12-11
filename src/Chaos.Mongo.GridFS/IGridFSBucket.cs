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
    /// Deletes the file with the given ID: its files document first, then its chunks.
    /// </summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="session">The session for every write, or <c>null</c> to write without one.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the file is deleted.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The ID serializes to BSON undefined.</exception>
    /// <exception cref="GridFSFileNotFoundException">
    /// No file has the ID. No chunk is deleted, because chunks without a files document may belong to an upload in progress.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The session's transaction state changed before a command could use it, or the bucket's write concern is
    /// unacknowledged outside a transaction.
    /// </exception>
    /// <remarks>
    /// Outside a transaction, a failure after the files document was deleted leaves orphaned chunks, which
    /// <see cref="DeleteOrphanedChunksAsync"/> removes. Deletes and the reuse of the same ID must be serialized by the
    /// application.
    /// </remarks>
    Task DeleteAsync(TFileId id, IClientSessionHandle? session = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the chunks with the given file ID when no files document with that ID exists, for example after an upload
    /// was aborted without clean-up.
    /// </summary>
    /// <param name="id">The file ID of the chunks, for example the ID of an upload stream.</param>
    /// <param name="session">The session for every read and write, or <c>null</c> to use none.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The number of chunks deleted; <c>0</c> when a files document with the ID exists.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The ID serializes to BSON undefined.</exception>
    /// <exception cref="InvalidOperationException">
    /// The session's transaction state changed before a command could use it, or the bucket's write concern is
    /// unacknowledged outside a transaction.
    /// </exception>
    /// <remarks>
    /// The files document is looked up on the primary, or through the transaction's view inside one. This is unsafe
    /// while an upload with the same ID is running, because that upload's chunks have no files document yet.
    /// </remarks>
    Task<Int64> DeleteOrphanedChunksAsync(TFileId id, IClientSessionHandle? session = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads the file with the given ID into a new array.
    /// </summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="maximumLength">
    /// The largest file length to accept, or <c>null</c> for <see cref="Array.MaxLength"/>, which is also the upper limit.
    /// </param>
    /// <param name="session">The session for every read, or <c>null</c> to read without one.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The file's content.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The ID serializes to BSON undefined.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumLength"/> is not positive.</exception>
    /// <exception cref="GridFSFileNotFoundException">No file has the ID.</exception>
    /// <exception cref="InvalidOperationException">The file is longer than the maximum length; no chunk is read.</exception>
    /// <exception cref="GridFSCorruptFileException">The file fails validation.</exception>
    /// <exception cref="GridFSFileChangedException">The file changed or was deleted while it was read.</exception>
    Task<Byte[]> DownloadAsBytesAsync(TFileId id,
                                      Int64? maximumLength = null,
                                      IClientSessionHandle? session = null,
                                      CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads a revision of the files with the given name into a new array.
    /// </summary>
    /// <param name="filename">The file name.</param>
    /// <param name="revision">
    /// The revision, ordered by upload date and then ID: <c>0</c> is the oldest, <c>1</c> the second oldest, <c>-1</c>
    /// the newest and <c>-2</c> the second newest.
    /// </param>
    /// <param name="maximumLength">
    /// The largest file length to accept, or <c>null</c> for <see cref="Array.MaxLength"/>, which is also the upper limit.
    /// </param>
    /// <param name="session">The session for every read, or <c>null</c> to read without one.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The file's content.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="filename"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumLength"/> is not positive.</exception>
    /// <exception cref="GridFSFileNotFoundException">No file has the name, or the revision does not exist.</exception>
    /// <exception cref="InvalidOperationException">The file is longer than the maximum length; no chunk is read.</exception>
    /// <exception cref="GridFSCorruptFileException">The file fails validation.</exception>
    /// <exception cref="GridFSFileChangedException">The file changed or was deleted while it was read.</exception>
    Task<Byte[]> DownloadAsBytesByNameAsync(String filename,
                                            Int32 revision = -1,
                                            Int64? maximumLength = null,
                                            IClientSessionHandle? session = null,
                                            CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads the file with the given ID to <paramref name="destination"/>, writing each batch of chunks before it
    /// reads the next.
    /// </summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="destination">The stream to write the content to.</param>
    /// <param name="session">The session for every read, or <c>null</c> to read without one.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the content is written.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="destination"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The ID serializes to BSON undefined, or the destination cannot write.</exception>
    /// <exception cref="GridFSFileNotFoundException">No file has the ID.</exception>
    /// <exception cref="GridFSCorruptFileException">The file fails validation.</exception>
    /// <exception cref="GridFSFileChangedException">The file changed or was deleted while it was read.</exception>
    /// <remarks>
    /// Content is written before the whole file is validated, so the destination may hold part of the file when an
    /// exception is thrown. When a transaction is retried, the content is written again.
    /// </remarks>
    Task DownloadToStreamAsync(TFileId id,
                               Stream destination,
                               IClientSessionHandle? session = null,
                               CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads a revision of the files with the given name to <paramref name="destination"/>.
    /// </summary>
    /// <param name="filename">The file name.</param>
    /// <param name="destination">The stream to write the content to.</param>
    /// <param name="revision">The revision, as for <see cref="DownloadAsBytesByNameAsync"/>.</param>
    /// <param name="session">The session for every read, or <c>null</c> to read without one.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the content is written.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="filename"/> or <paramref name="destination"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The destination cannot write.</exception>
    /// <exception cref="GridFSFileNotFoundException">No file has the name, or the revision does not exist.</exception>
    /// <exception cref="GridFSCorruptFileException">The file fails validation.</exception>
    /// <exception cref="GridFSFileChangedException">The file changed or was deleted while it was read.</exception>
    /// <inheritdoc cref="DownloadToStreamAsync" path="//remarks"/>
    Task DownloadToStreamByNameAsync(String filename,
                                     Stream destination,
                                     Int32 revision = -1,
                                     IClientSessionHandle? session = null,
                                     CancellationToken cancellationToken = default);

    /// <summary>
    /// Drops the files collection and then the chunks collection of the bucket, with the bucket's write concern.
    /// </summary>
    /// <param name="session">The session for both drops, or <c>null</c> to drop without one.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when both collections are dropped.</returns>
    /// <exception cref="InvalidOperationException">
    /// The session is in a transaction, or the bucket's write concern is unacknowledged. Nothing is dropped.
    /// </exception>
    /// <remarks>
    /// The next upload checks the bucket's indexes again, whether the drop succeeded or not. Other processes that write to
    /// the bucket must pause until <see cref="EnsureIndexesAsync"/> has recreated the indexes. Complete or abort the
    /// bucket's open upload streams first: an upload that wrote chunks before the drop loses them and stores a corrupt file.
    /// </remarks>
    Task DropAsync(IClientSessionHandle? session = null, CancellationToken cancellationToken = default);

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
    /// Opens a read-only, seekable stream over the file with the given ID.
    /// </summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="session">
    /// The session for every read of the stream, or <c>null</c> to read without one. The stream must not outlive it.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The download stream.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The ID serializes to BSON undefined.</exception>
    /// <exception cref="GridFSFileNotFoundException">No file has the ID.</exception>
    /// <exception cref="GridFSCorruptFileException">The files document fails validation.</exception>
    /// <remarks>
    /// After a read throws <see cref="GridFSCorruptFileException"/> or <see cref="GridFSFileChangedException"/>, every later
    /// read throws it again until the stream seeks to another position.
    /// </remarks>
    Task<GridFSDownloadStream<TMetadata, TFileId>> OpenDownloadStreamAsync(TFileId id,
                                                                           IClientSessionHandle? session = null,
                                                                           CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a read-only, seekable stream over a revision of the files with the given name.
    /// </summary>
    /// <param name="filename">The file name.</param>
    /// <param name="revision">The revision, as for <see cref="DownloadAsBytesByNameAsync"/>.</param>
    /// <param name="session">
    /// The session for every read of the stream, or <c>null</c> to read without one. The stream must not outlive it.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The download stream.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="filename"/> is <c>null</c>.</exception>
    /// <exception cref="GridFSFileNotFoundException">No file has the name, or the revision does not exist.</exception>
    /// <exception cref="GridFSCorruptFileException">The files document fails validation.</exception>
    /// <inheritdoc cref="OpenDownloadStreamAsync" path="//remarks"/>
    Task<GridFSDownloadStream<TMetadata, TFileId>> OpenDownloadStreamByNameAsync(String filename,
                                                                                 Int32 revision = -1,
                                                                                 IClientSessionHandle? session = null,
                                                                                 CancellationToken cancellationToken = default);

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
    /// Changes the filename of the file with the given ID.
    /// </summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="newFilename">The new filename.</param>
    /// <param name="session">The session for the write, or <c>null</c> to write without one.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the file is renamed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="newFilename"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The ID serializes to BSON undefined.</exception>
    /// <exception cref="GridFSFileNotFoundException">No file has the ID.</exception>
    /// <exception cref="InvalidOperationException">
    /// The session's transaction state changed before a command could use it, or the bucket's write concern is
    /// unacknowledged outside a transaction.
    /// </exception>
    Task RenameAsync(TFileId id, String newFilename, IClientSessionHandle? session = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the content of the file with the given ID inside the session's transaction, all-or-nothing.
    /// </summary>
    /// <param name="session">The session, which must be in a transaction.</param>
    /// <param name="id">The file's ID.</param>
    /// <param name="content">The new content.</param>
    /// <param name="options">
    /// The chunk size and metadata of the new content, or <c>null</c>. Without a chunk size, the bucket's chunk size
    /// applies; without metadata, the stored metadata is kept.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The replaced file.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> or <paramref name="id"/> is <c>null</c>.</exception>
    /// <exception cref="InvalidOperationException">
    /// The session is not in a transaction; the transaction has already used the bucket and its missing indexes could not
    /// be created; or the new content needs a chunk number beyond <see cref="Int32.MaxValue"/> at its chunk size.
    /// </exception>
    /// <exception cref="GridFSFileNotFoundException">No file has the ID.</exception>
    /// <exception cref="ArgumentException">
    /// The ID serializes to a BSON array, regular expression, undefined value, all-zero timestamp or document with
    /// fields disallowed in <c>_id</c>. The metadata does not serialize to a BSON document.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The chunk size of the options is out of range.</exception>
    /// <remarks>
    ///     <para>
    ///     The new content is staged as chunks under a temporary ID. Then the old chunks are deleted, the staged chunks are
    ///     moved to the file's ID, and the files document gets the new <c>length</c>, <c>chunkSize</c> and
    ///     <c>uploadDate</c>. The ID, the filename and other fields stay. <c>uploadDate</c> becomes the later of now and the
    ///     previous upload date plus one millisecond. A concurrent full download that observes the changed version
    ///     throws <see cref="GridFSFileChangedException"/>. A snapshot read can continue reading the original version.
    ///     </para>
    ///     <para>
    ///     A source error or cancellation before the destructive phase cleans up staged chunks in the original active
    ///     transaction. If that transaction changed, the replace stops and logs the ID of any chunks it staged.
    ///     A failed staging write skips cleanup and preserves its driver error when any required source rewind succeeds.
    ///     A failure in the destructive phase aborts the original active transaction. A transaction callback that
    ///     catches this exception must rethrow it, since later writes on the session run outside the aborted transaction.
    ///     The destructive phase ignores cancellation. Each chunk is written twice, which suits small and medium files.
    ///     </para>
    /// </remarks>
    Task<GridFSFile<TMetadata, TFileId>> ReplaceFromBytesAsync(IClientSessionHandle session,
                                                               TFileId id,
                                                               ReadOnlyMemory<Byte> content,
                                                               GridFSUploadOptions<TMetadata>? options = null,
                                                               CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the content of the file with the given ID inside the session's transaction, all-or-nothing, with the
    /// content of <paramref name="source"/> from its current position to its end.
    /// </summary>
    /// <param name="session">The session, which must be in a transaction.</param>
    /// <param name="id">The file's ID.</param>
    /// <param name="source">
    /// The stream to read the new content from. It must be seekable, and is returned to its starting position afterwards,
    /// so a retried transaction reads the same content.
    /// </param>
    /// <param name="options">
    /// The chunk size and metadata of the new content, or <c>null</c>. Without a chunk size, the bucket's chunk size
    /// applies; without metadata, the stored metadata is kept.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The replaced file.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="session"/>, <paramref name="id"/> or <paramref name="source"/> is <c>null</c>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The session is not in a transaction; the transaction has already used the bucket and its missing indexes could not
    /// be created; the new content needs a chunk number beyond <see cref="Int32.MaxValue"/> at its chunk size; or the
    /// source ended or replaced the session's transaction, and the replace stopped before the old chunks were deleted.
    /// </exception>
    /// <exception cref="GridFSFileNotFoundException">
    /// No file has the ID, or the source deleted the file through the session. The transaction is aborted in the second case.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The ID serializes to a BSON array, regular expression, undefined value, all-zero timestamp or document with
    /// fields disallowed in <c>_id</c>. The metadata does not serialize to a BSON document. The source cannot read or seek.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The chunk size of the options is out of range.</exception>
    /// <exception cref="IOException">Rewinding after a successful read failed with a retryable transaction error.</exception>
    /// <exception cref="AggregateException">The replace failed and the source could not be rewound.</exception>
    /// <inheritdoc cref="ReplaceFromBytesAsync" path="//remarks"/>
    Task<GridFSFile<TMetadata, TFileId>> ReplaceFromStreamAsync(IClientSessionHandle session,
                                                                TFileId id,
                                                                Stream source,
                                                                GridFSUploadOptions<TMetadata>? options = null,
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
    ///     a callback of <see cref="MongoHelperExtensions.ExecuteInTransactionAsync"/> that is retried after a
    ///     transient error reads the same content.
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
