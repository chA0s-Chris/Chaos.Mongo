// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using Chaos.Mongo.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;

/// <summary>
/// A bucket registered with <c>WithBucket</c>.
/// </summary>
internal abstract class GridFSBucketRegistration
{
    protected GridFSBucketRegistration(GridFSBucketOptions options)
    {
        Options = options;
    }

    public abstract Type FileIdType { get; }

    public abstract Type MetadataType { get; }

    public GridFSBucketOptions Options { get; }

    /// <summary>
    /// Registers the injectable bucket interfaces and, while automatic index creation is enabled, the configurator
    /// that creates the bucket's indexes.
    /// </summary>
    public abstract void AddServices(IServiceCollection services, GridFSOptions gridFSOptions);
}

/// <summary>
/// A bucket registered with <c>WithBucket</c> for one metadata and file ID type pair.
/// </summary>
internal sealed class GridFSBucketRegistration<TMetadata, TFileId> : GridFSBucketRegistration
    where TMetadata : class
    where TFileId : notnull
{
    public GridFSBucketRegistration(GridFSBucketOptions options)
        : base(options) { }

    public override Type FileIdType => typeof(TFileId);

    public override Type MetadataType => typeof(TMetadata);

    public override void AddServices(IServiceCollection services, GridFSOptions gridFSOptions)
    {
        var bucketName = Options.BucketName;
        services.AddSingleton<IGridFSBucket<TMetadata, TFileId>>(sp => sp.GetRequiredService<IGridFSBucketProvider>().GetBucket<TMetadata, TFileId>(bucketName));
        if (typeof(TFileId) == typeof(ObjectId))
        {
            services.AddSingleton<IGridFSBucket<TMetadata>>(sp => sp.GetRequiredService<IGridFSBucketProvider>().GetBucket<TMetadata>(bucketName));
        }

        if (gridFSOptions.IsAutomaticIndexCreationEnabled(Options))
        {
            services.AddTransient<IMongoConfigurator>(sp => new GridFSBucketConfigurator(
                                                          sp.GetRequiredService<IGridFSBucketProvider>().GetBucket<TMetadata, TFileId>(bucketName).EnsureIndexesAsync));
        }
    }
}
