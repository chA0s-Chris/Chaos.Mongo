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
}
