// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests;

using MongoDB.Bson;
using MongoDB.Driver;

/// <summary>
/// The three ways to download a file.
/// </summary>
public enum DownloadMethod
{
    Bytes,
    Stream,
    OpenStream
}

/// <summary>
/// Downloads test files with each <see cref="DownloadMethod"/>.
/// </summary>
public static class GridFSDownloads
{
    /// <summary>
    /// Downloads the file with the given ID completely.
    /// </summary>
    public static async Task<Byte[]> DownloadAsync<TMetadata, TFileId>(IGridFSBucket<TMetadata, TFileId> bucket,
                                                                       DownloadMethod method,
                                                                       TFileId id,
                                                                       IClientSessionHandle? session = null)
        where TMetadata : class
        where TFileId : notnull
    {
        switch (method)
        {
            case DownloadMethod.Bytes:
                return await bucket.DownloadAsBytesAsync(id, session: session);
            case DownloadMethod.Stream:
            {
                await using var destination = new MemoryStream();
                await bucket.DownloadToStreamAsync(id, destination, session);
                return destination.ToArray();
            }
            default:
            {
                await using var stream = await bucket.OpenDownloadStreamAsync(id, session);
                return await ReadToEndAsync(stream);
            }
        }
    }

    /// <summary>
    /// Downloads a revision of the files with the given name completely.
    /// </summary>
    public static async Task<Byte[]> DownloadByNameAsync<TMetadata>(IGridFSBucket<TMetadata, ObjectId> bucket,
                                                                    DownloadMethod method,
                                                                    String filename,
                                                                    Int32 revision = -1)
        where TMetadata : class
    {
        switch (method)
        {
            case DownloadMethod.Bytes:
                return await bucket.DownloadAsBytesByNameAsync(filename, revision);
            case DownloadMethod.Stream:
            {
                await using var destination = new MemoryStream();
                await bucket.DownloadToStreamByNameAsync(filename, destination, revision);
                return destination.ToArray();
            }
            default:
            {
                await using var stream = await bucket.OpenDownloadStreamByNameAsync(filename, revision);
                return await ReadToEndAsync(stream);
            }
        }
    }

    /// <summary>
    /// Reads <paramref name="stream"/> to its end in pieces that do not line up with chunk boundaries.
    /// </summary>
    public static async Task<Byte[]> ReadToEndAsync(Stream stream)
    {
        await using var content = new MemoryStream();
        var buffer = new Byte[700];
        Int32 read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
            content.Write(buffer, 0, read);

        return content.ToArray();
    }
}
