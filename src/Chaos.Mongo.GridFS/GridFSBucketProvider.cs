// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using System.Collections.Concurrent;

/// <summary>
/// Resolves and caches the buckets of one service provider.
/// </summary>
internal sealed class GridFSBucketProvider : IGridFSBucketProvider
{
    private readonly ConcurrentDictionary<(String Name, Type Metadata, Type FileId), Lazy<Object>> _buckets = new();
    private readonly IMongoHelper _helper;
    private readonly GridFSIndexCache _indexCache;
    private readonly ILogger _logger;
    private readonly GridFSOptions _options;
    private readonly TimeProvider _timeProvider;

    public GridFSBucketProvider(IMongoHelper helper,
                                GridFSOptions options,
                                GridFSIndexCache indexCache,
                                TimeProvider timeProvider,
                                ILogger<GridFSBucketProvider> logger)
    {
        ArgumentNullException.ThrowIfNull(helper);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(indexCache);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _helper = helper;
        _options = options;
        _indexCache = indexCache;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    private Object CreateBucket<TMetadata, TFileId>(GridFSBucketOptions bucketOptions)
        where TMetadata : class
        where TFileId : notnull
    {
        var context = new GridFSBucketContext(bucketOptions, _options, _helper.Database, _indexCache, _timeProvider, _logger);
        return typeof(TFileId) == typeof(ObjectId)
            ? new GridFSBucket<TMetadata>(context)
            : new GridFSBucket<TMetadata, TFileId>(context);
    }

    public IGridFSBucket<TMetadata> GetBucket<TMetadata>(String bucketName)
        where TMetadata : class
        => (IGridFSBucket<TMetadata>)GetBucket<TMetadata, ObjectId>(bucketName);

    public IGridFSBucket<TMetadata, TFileId> GetBucket<TMetadata, TFileId>(String bucketName)
        where TMetadata : class
        where TFileId : notnull
    {
        GridFSWireFormat.ValidateBucketName(bucketName, nameof(bucketName));
        GridFSBucketOptions bucketOptions;
        if (_options.Buckets.TryGetValue(bucketName, out var registration))
        {
            if (registration.MetadataType != typeof(TMetadata) || registration.FileIdType != typeof(TFileId))
            {
                throw new InvalidOperationException(
                    $"The GridFS bucket '{bucketName}' is registered with the metadata type '{registration.MetadataType.FullName}' and the file ID " +
                    $"type '{registration.FileIdType.FullName}', not with '{typeof(TMetadata).FullName}' and '{typeof(TFileId).FullName}'.");
            }

            bucketOptions = registration.Options;
        }
        else
        {
            bucketOptions = new GridFSBucketOptions
            {
                BucketName = bucketName
            };
        }

        var lazy = _buckets.GetOrAdd((bucketName, typeof(TMetadata), typeof(TFileId)),
                                     _ => new Lazy<Object>(() => CreateBucket<TMetadata, TFileId>(bucketOptions)));
        return (IGridFSBucket<TMetadata, TFileId>)lazy.Value;
    }
}
