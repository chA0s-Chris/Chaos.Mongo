// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

/// <summary>
/// A files document of a GridFS bucket: the description of one stored file, without its content.
/// </summary>
/// <typeparam name="TMetadata">The type of the file's metadata.</typeparam>
/// <typeparam name="TFileId">The type of the file's ID.</typeparam>
/// <remarks>
/// The element names follow the GridFS specification and do not depend on the application's conventions:
/// <c>_id</c>, <c>filename</c>, <c>length</c>, <c>chunkSize</c>, <c>uploadDate</c> and <c>metadata</c>. Other
/// elements that other drivers write, such as <c>md5</c>, <c>contentType</c> and <c>aliases</c>, are ignored on
/// read. The setters are public so that tests can build instances.
/// </remarks>
public sealed class GridFSFile<TMetadata, TFileId>
    where TMetadata : class
    where TFileId : notnull
{
    /// <summary>
    /// Gets the size of each chunk in bytes. The last chunk of a file may be smaller.
    /// </summary>
    public Int32 ChunkSizeBytes { get; init; }

    /// <summary>
    /// Gets the file's name, or <c>null</c> for legacy files stored without one.
    /// </summary>
    public String? Filename { get; init; }

    /// <summary>
    /// Gets the file's ID.
    /// </summary>
    public TFileId Id { get; init; } = default!;

    /// <summary>
    /// Gets the length of the file's content in bytes.
    /// </summary>
    public Int64 Length { get; init; }

    /// <summary>
    /// Gets the file's metadata, or <c>null</c> when it has none.
    /// </summary>
    public TMetadata? Metadata { get; init; }

    /// <summary>
    /// Gets the date and time in UTC when the file was stored, with millisecond precision.
    /// </summary>
    public DateTime UploadDateUtc { get; init; }
}
