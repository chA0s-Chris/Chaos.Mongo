// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

/// <summary>
/// The GridFS bucket implementation on top of <see cref="IMongoCollection{TDocument}"/>.
/// </summary>
internal class GridFSBucket<TMetadata, TFileId> : IGridFSBucket<TMetadata, TFileId>
    where TMetadata : class
    where TFileId : notnull
{
    private readonly GridFSIndexes _indexes;

    public GridFSBucket(GridFSBucketContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        GridFSSerializationSetup.RegisterClassMaps<TMetadata, TFileId>();

        Context = context;
        var options = context.Options;
        var settings = options.CreateCollectionSettings();
        BucketName = options.BucketName;
        Files = context.Database.GetCollection<GridFSFile<TMetadata, TFileId>>($"{options.BucketName}{GridFSWireFormat.FilesCollectionSuffix}", settings);
        Chunks = context.Database.GetCollection<GridFSChunk<TFileId>>($"{options.BucketName}{GridFSWireFormat.ChunksCollectionSuffix}", settings);
        _indexes = new GridFSIndexes(context.Database, options.BucketName, settings, context.IndexCache, context.Logger);
    }

    public String BucketName { get; }

    public IMongoCollection<GridFSFile<TMetadata, TFileId>> Files { get; }

    internal IMongoCollection<GridFSChunk<TFileId>> Chunks { get; }

    internal GridFSBucketContext Context { get; }

    public Task EnsureIndexesAsync(CancellationToken cancellationToken = default) => _indexes.EnsureAsync(cancellationToken);
}

/// <summary>
/// The GridFS bucket implementation for files with <see cref="ObjectId"/> IDs.
/// </summary>
internal sealed class GridFSBucket<TMetadata> : GridFSBucket<TMetadata, ObjectId>, IGridFSBucket<TMetadata>
    where TMetadata : class
{
    public GridFSBucket(GridFSBucketContext context)
        : base(context) { }
}

/// <summary>
/// The dependencies of one bucket.
/// </summary>
internal sealed record GridFSBucketContext(
    GridFSBucketOptions Options,
    GridFSOptions GridFSOptions,
    IMongoDatabase Database,
    GridFSIndexCache IndexCache,
    TimeProvider TimeProvider,
    ILogger Logger);
