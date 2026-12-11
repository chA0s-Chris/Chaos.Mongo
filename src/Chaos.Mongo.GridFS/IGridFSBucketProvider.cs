// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using MongoDB.Bson;

/// <summary>
/// Resolves GridFS buckets by name, registered or not.
/// </summary>
/// <remarks>
/// The provider caches one thread-safe bucket per name and type arguments. A registered name returns the registered
/// bucket with its settings. Unregistered names can be used with any type arguments; they use the default chunk size
/// of the GridFS specification and the database's read preference, read concern and write concern.
/// </remarks>
public interface IGridFSBucketProvider
{
    /// <summary>
    /// Returns the bucket with the given name whose files have <see cref="ObjectId"/> IDs. It is the same instance as
    /// the one <see cref="GetBucket{TMetadata,TFileId}"/> returns for <see cref="ObjectId"/>.
    /// </summary>
    /// <typeparam name="TMetadata">The type of the files' metadata.</typeparam>
    /// <param name="bucketName">The bucket name.</param>
    /// <returns>The bucket.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="bucketName"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The bucket name is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The name is registered with other type arguments, or a class map of the files type does not match the GridFS
    /// wire format.
    /// </exception>
    IGridFSBucket<TMetadata> GetBucket<TMetadata>(String bucketName)
        where TMetadata : class;

    /// <summary>
    /// Returns the bucket with the given name whose files have IDs of type <typeparamref name="TFileId"/>.
    /// </summary>
    /// <typeparam name="TMetadata">The type of the files' metadata.</typeparam>
    /// <typeparam name="TFileId">The type of the files' IDs.</typeparam>
    /// <param name="bucketName">The bucket name.</param>
    /// <returns>The bucket.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="bucketName"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The bucket name is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The name is registered with other type arguments, or a class map of the files type does not match the GridFS
    /// wire format.
    /// </exception>
    IGridFSBucket<TMetadata, TFileId> GetBucket<TMetadata, TFileId>(String bucketName)
        where TMetadata : class
        where TFileId : notnull;
}
