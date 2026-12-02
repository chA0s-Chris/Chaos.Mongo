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
    /// <inheritdoc cref="IGridFSBucket{TMetadata,TFileId}.OpenUploadStreamAsync" path="/exception"/>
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
    /// <inheritdoc cref="IGridFSBucket{TMetadata,TFileId}.UploadFromBytesAsync" path="/exception"/>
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
    /// <inheritdoc cref="IGridFSBucket{TMetadata,TFileId}.UploadFromStreamAsync" path="/exception"/>
    /// <inheritdoc cref="IGridFSBucket{TMetadata,TFileId}.UploadFromStreamAsync" path="/remarks"/>
    Task<GridFSFile<TMetadata, ObjectId>> UploadFromStreamAsync(String filename,
                                                                Stream source,
                                                                GridFSUploadOptions<TMetadata>? options = null,
                                                                IClientSessionHandle? session = null,
                                                                CancellationToken cancellationToken = default);
}
