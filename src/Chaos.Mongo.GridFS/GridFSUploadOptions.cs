// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

/// <summary>
/// Options of an upload.
/// </summary>
/// <typeparam name="TMetadata">The type of the file's metadata.</typeparam>
public sealed class GridFSUploadOptions<TMetadata>
    where TMetadata : class
{
    /// <summary>
    /// Gets the chunk size of the file in bytes, from 1 byte to 15 MiB, or <c>null</c> to use the bucket's chunk size.
    /// </summary>
    public Int32? ChunkSizeBytes { get; init; }

    /// <summary>
    /// Gets the file's metadata, or <c>null</c> for none. It must serialize to a BSON document.
    /// </summary>
    public TMetadata? Metadata { get; init; }
}
