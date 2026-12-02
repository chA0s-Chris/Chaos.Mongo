// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using MongoDB.Driver;

/// <summary>
/// Configures one registered GridFS bucket.
/// </summary>
public sealed class GridFSBucketBuilder
{
    private Boolean? _automaticIndexCreation;
    private Int32 _chunkSizeBytes = GridFSWireFormat.DefaultChunkSizeBytes;
    private ReadConcern? _readConcern;
    private ReadPreference? _readPreference;
    private WriteConcern? _writeConcern;

    internal GridFSBucketBuilder() { }

    /// <summary>
    /// Overrides the global automatic index creation setting for this bucket. While it is enabled, the bucket's
    /// configurator and the check before the first upload create missing indexes, even when the bucket already holds
    /// files.
    /// </summary>
    /// <param name="enabled">Whether indexes are created automatically.</param>
    /// <returns>This builder instance for method chaining.</returns>
    public GridFSBucketBuilder WithAutomaticIndexCreation(Boolean enabled)
    {
        _automaticIndexCreation = enabled;
        return this;
    }

    /// <summary>
    /// Sets the chunk size of new files. Defaults to 261,120 bytes (255 KiB), the chunk size of the GridFS
    /// specification.
    /// </summary>
    /// <param name="chunkSizeBytes">The chunk size in bytes, from 1 byte to 15 MiB (15,728,640 bytes).</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The chunk size is out of range.</exception>
    public GridFSBucketBuilder WithChunkSize(Int32 chunkSizeBytes)
    {
        GridFSWireFormat.ValidateChunkSize(chunkSizeBytes, nameof(chunkSizeBytes));
        _chunkSizeBytes = chunkSizeBytes;
        return this;
    }

    /// <summary>
    /// Sets the read concern of the bucket's files and chunks collections. Defaults to the database's.
    /// </summary>
    /// <param name="readConcern">The read concern.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="readConcern"/> is <c>null</c>.</exception>
    public GridFSBucketBuilder WithReadConcern(ReadConcern readConcern)
    {
        ArgumentNullException.ThrowIfNull(readConcern);
        _readConcern = readConcern;
        return this;
    }

    /// <summary>
    /// Sets the read preference of the bucket's files and chunks collections. Defaults to the database's.
    /// </summary>
    /// <param name="readPreference">The read preference.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="readPreference"/> is <c>null</c>.</exception>
    public GridFSBucketBuilder WithReadPreference(ReadPreference readPreference)
    {
        ArgumentNullException.ThrowIfNull(readPreference);
        _readPreference = readPreference;
        return this;
    }

    /// <summary>
    /// Sets the write concern of the bucket's files and chunks collections. Defaults to the database's.
    /// </summary>
    /// <param name="writeConcern">The write concern.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="writeConcern"/> is <c>null</c>.</exception>
    public GridFSBucketBuilder WithWriteConcern(WriteConcern writeConcern)
    {
        ArgumentNullException.ThrowIfNull(writeConcern);
        _writeConcern = writeConcern;
        return this;
    }

    internal GridFSBucketOptions Build(String bucketName)
        => new()
        {
            BucketName = bucketName,
            AutomaticIndexCreation = _automaticIndexCreation,
            ChunkSizeBytes = _chunkSizeBytes,
            IsRegistered = true,
            ReadConcern = _readConcern,
            ReadPreference = _readPreference,
            WriteConcern = _writeConcern
        };
}
