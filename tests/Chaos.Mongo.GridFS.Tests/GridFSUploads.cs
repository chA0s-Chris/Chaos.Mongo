// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests;

using MongoDB.Bson;
using MongoDB.Driver;

/// <summary>
/// The three ways to upload a file.
/// </summary>
public enum UploadMethod
{
    Bytes,
    Stream,
    OpenStream
}

/// <summary>
/// Uploads test files with each <see cref="UploadMethod"/>.
/// </summary>
public static class GridFSUploads
{
    /// <summary>
    /// The size of the pieces <see cref="UploadMethod.OpenStream"/> writes, which does not divide the test chunk sizes.
    /// </summary>
    private const Int32 WriteSize = 700;

    /// <summary>
    /// Returns <paramref name="length"/> bytes of a repeating pattern that differs between neighbouring chunks.
    /// </summary>
    public static Byte[] Content(Int32 length) => Enumerable.Range(0, length).Select(i => (Byte)((i * 7) + (i / 251))).ToArray();

    /// <summary>
    /// Uploads <paramref name="content"/> with the given ID.
    /// </summary>
    public static async Task<GridFSFile<TMetadata, TFileId>> UploadAsync<TMetadata, TFileId>(IGridFSBucket<TMetadata, TFileId> bucket,
                                                                                             UploadMethod method,
                                                                                             TFileId id,
                                                                                             String filename,
                                                                                             Byte[] content,
                                                                                             GridFSUploadOptions<TMetadata>? options = null,
                                                                                             IClientSessionHandle? session = null,
                                                                                             CancellationToken cancellationToken = default)
        where TMetadata : class
        where TFileId : notnull
    {
        switch (method)
        {
            case UploadMethod.Bytes:
                return await bucket.UploadFromBytesAsync(id, filename, content, options, session, cancellationToken);
            case UploadMethod.Stream:
            {
                await using var source = new MemoryStream(content);
                return await bucket.UploadFromStreamAsync(id, filename, source, options, session, cancellationToken);
            }
            default:
            {
                await using var stream = await bucket.OpenUploadStreamAsync(id, filename, options, session, cancellationToken);
                await WriteInPiecesAsync(stream, content, cancellationToken);
                return await stream.CompleteAsync(cancellationToken);
            }
        }
    }

    /// <summary>
    /// Uploads <paramref name="content"/> with a generated ID.
    /// </summary>
    public static async Task<GridFSFile<TMetadata, ObjectId>> UploadAsync<TMetadata>(IGridFSBucket<TMetadata> bucket,
                                                                                     UploadMethod method,
                                                                                     String filename,
                                                                                     Byte[] content,
                                                                                     GridFSUploadOptions<TMetadata>? options = null,
                                                                                     IClientSessionHandle? session = null,
                                                                                     CancellationToken cancellationToken = default)
        where TMetadata : class
    {
        switch (method)
        {
            case UploadMethod.Bytes:
                return await bucket.UploadFromBytesAsync(filename, content, options, session, cancellationToken);
            case UploadMethod.Stream:
            {
                await using var source = new MemoryStream(content);
                return await bucket.UploadFromStreamAsync(filename, source, options, session, cancellationToken);
            }
            default:
            {
                await using var stream = await bucket.OpenUploadStreamAsync(filename, options, session, cancellationToken);
                await WriteInPiecesAsync(stream, content, cancellationToken);
                var file = await stream.CompleteAsync(cancellationToken);
                if (!file.Id.Equals(stream.Id))
                    throw new InvalidOperationException("The stored file's ID differs from the upload stream's ID.");

                return file;
            }
        }
    }

    /// <summary>
    /// Writes <paramref name="content"/> in pieces that do not line up with chunk boundaries.
    /// </summary>
    public static async Task WriteInPiecesAsync(Stream stream, Byte[] content, CancellationToken cancellationToken = default)
    {
        for (var offset = 0; offset < content.Length; offset += WriteSize)
            await stream.WriteAsync(content.AsMemory(offset, Math.Min(WriteSize, content.Length - offset)), cancellationToken);
    }

    internal static BsonDocument ChunkWithoutExactReference(BsonValue id, Int32 number, Boolean missingFileId)
    {
        var chunk = new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() },
            { "n", number },
            { "data", new BsonBinaryData([0x55]) }
        };
        if (!missingFileId)
        {
            chunk.Add("files_id", new BsonArray
            {
                id
            });
        }

        return chunk;
    }
}
