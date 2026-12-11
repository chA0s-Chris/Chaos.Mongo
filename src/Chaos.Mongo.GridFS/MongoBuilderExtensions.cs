// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.CompilerServices;

/// <summary>
/// Extension methods for <see cref="MongoBuilder"/> to register GridFS services.
/// </summary>
public static class MongoBuilderExtensions
{
    private static readonly ConditionalWeakTable<IServiceCollection, Object> PendingRegistrations = new();

    /// <summary>
    /// Registers GridFS: <see cref="IGridFSBucketProvider"/>, the registered buckets and their index configurators.
    /// </summary>
    /// <param name="builder">The Mongo builder.</param>
    /// <param name="configure">Configures the global settings and registers buckets, or <c>null</c> to use unregistered buckets only.</param>
    /// <returns>The Mongo builder for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
    /// <exception cref="InvalidOperationException">GridFS is already registered, or a bucket registration conflicts with another.</exception>
    /// <remarks>
    /// Tries to register a <see cref="MongoDB.Bson.Serialization.Serializers.GuidSerializer"/> with
    /// <see cref="MongoDB.Bson.GuidRepresentation.Standard"/> and keeps any serializer that already exists. Registered
    /// buckets are injected as <see cref="IGridFSBucket{TMetadata,TFileId}"/>, and buckets with
    /// <see cref="MongoDB.Bson.ObjectId"/> IDs also as <see cref="IGridFSBucket{TMetadata}"/>.
    /// </remarks>
    public static MongoBuilder WithGridFS(this MongoBuilder builder, Action<GridFSBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        if (services.Any(s => s.ServiceType == typeof(GridFSOptions)) || !PendingRegistrations.TryAdd(services, new Object()))
            throw new InvalidOperationException("GridFS is already registered. Call WithGridFS once and register every bucket in it.");

        var gridFSBuilder = new GridFSBuilder();
        try
        {
            configure?.Invoke(gridFSBuilder);
        }
        finally
        {
            PendingRegistrations.Remove(services);
        }

        var options = gridFSBuilder.Build();

        GridFSSerializationSetup.EnsureGuidSerializer();
        services.AddSingleton(options);
        services.AddSingleton<GridFSIndexCache>();
        services.AddSingleton<IGridFSBucketProvider>(sp => new GridFSBucketProvider(
                                                         sp.GetRequiredService<IMongoHelper>(),
                                                         options,
                                                         sp.GetRequiredService<GridFSIndexCache>(),
                                                         sp.GetService<TimeProvider>() ?? TimeProvider.System,
                                                         sp.GetService<ILogger<GridFSBucketProvider>>() ?? NullLogger<GridFSBucketProvider>.Instance));
        foreach (var registration in options.Buckets.Values)
        {
            registration.AddServices(services, options);
        }

        return builder;
    }
}
