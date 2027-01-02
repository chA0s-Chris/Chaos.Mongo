// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using MongoDB.Bson;
using System.Collections.Immutable;

/// <summary>
/// Configures GridFS: the global settings and the registered buckets.
/// </summary>
public sealed class GridFSBuilder
{
    private readonly Dictionary<(Type Metadata, Type FileId), String> _bucketNamesByType = [];
    private readonly Dictionary<String, GridFSBucketRegistration> _buckets = new(StringComparer.Ordinal);
    private readonly HashSet<String> _pendingBucketNames = new(StringComparer.Ordinal);
    private Boolean _automaticIndexCreation = true;

    internal GridFSBuilder() { }

    /// <summary>
    /// Sets whether indexes are created automatically. Defaults to <c>true</c>. Registered buckets can override it;
    /// unregistered buckets follow it.
    /// </summary>
    /// <param name="enabled">Whether indexes are created automatically.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// With automatic creation turned off, missing indexes are the application's responsibility, for example through
    /// <see cref="IGridFSBucket{TMetadata,TFileId}.EnsureIndexesAsync"/> in a configurator or a migration.
    /// </remarks>
    public GridFSBuilder WithAutomaticIndexCreation(Boolean enabled)
    {
        _automaticIndexCreation = enabled;
        return this;
    }

    /// <summary>
    /// Registers a bucket with the default settings whose files have <see cref="ObjectId"/> IDs. It is injected as
    /// <see cref="IGridFSBucket{TMetadata}"/> and as <see cref="IGridFSBucket{TMetadata,TFileId}"/> with
    /// <see cref="ObjectId"/>.
    /// </summary>
    /// <typeparam name="TMetadata">The type of the files' metadata.</typeparam>
    /// <param name="bucketName">The bucket name, which prefixes the <c>.files</c> and <c>.chunks</c> collections.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="bucketName"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The bucket name is invalid.</exception>
    /// <exception cref="InvalidOperationException">The bucket name or the type pair is already registered.</exception>
    public GridFSBuilder WithBucket<TMetadata>(String bucketName)
        where TMetadata : class
        => WithBucket<TMetadata, ObjectId>(bucketName, _ => { });

    /// <summary>
    /// Registers a bucket whose files have <see cref="ObjectId"/> IDs. It is injected as
    /// <see cref="IGridFSBucket{TMetadata}"/> and as <see cref="IGridFSBucket{TMetadata,TFileId}"/> with
    /// <see cref="ObjectId"/>.
    /// </summary>
    /// <typeparam name="TMetadata">The type of the files' metadata.</typeparam>
    /// <param name="bucketName">The bucket name, which prefixes the <c>.files</c> and <c>.chunks</c> collections.</param>
    /// <param name="configure">Configures the bucket.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="bucketName"/> or <paramref name="configure"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The bucket name is invalid.</exception>
    /// <exception cref="InvalidOperationException">The bucket name or the type pair is already registered.</exception>
    public GridFSBuilder WithBucket<TMetadata>(String bucketName, Action<GridFSBucketBuilder> configure)
        where TMetadata : class
        => WithBucket<TMetadata, ObjectId>(bucketName, configure);

    /// <summary>
    /// Registers a bucket with the default settings whose files have IDs of type <typeparamref name="TFileId"/>. It is
    /// injected as <see cref="IGridFSBucket{TMetadata,TFileId}"/>, and also as <see cref="IGridFSBucket{TMetadata}"/>
    /// when <typeparamref name="TFileId"/> is <see cref="ObjectId"/>.
    /// </summary>
    /// <typeparam name="TMetadata">The type of the files' metadata.</typeparam>
    /// <typeparam name="TFileId">The type of the files' IDs.</typeparam>
    /// <param name="bucketName">The bucket name, which prefixes the <c>.files</c> and <c>.chunks</c> collections.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="bucketName"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The bucket name is invalid.</exception>
    /// <exception cref="InvalidOperationException">The bucket name or the type pair is already registered.</exception>
    /// <remarks>A metadata and file ID type pair can be registered for one bucket only.</remarks>
    public GridFSBuilder WithBucket<TMetadata, TFileId>(String bucketName)
        where TMetadata : class
        where TFileId : notnull
        => WithBucket<TMetadata, TFileId>(bucketName, _ => { });

    /// <summary>
    /// Registers a bucket whose files have IDs of type <typeparamref name="TFileId"/>. It is injected as
    /// <see cref="IGridFSBucket{TMetadata,TFileId}"/>, and also as <see cref="IGridFSBucket{TMetadata}"/> when
    /// <typeparamref name="TFileId"/> is <see cref="ObjectId"/>.
    /// </summary>
    /// <typeparam name="TMetadata">The type of the files' metadata.</typeparam>
    /// <typeparam name="TFileId">The type of the files' IDs.</typeparam>
    /// <param name="bucketName">The bucket name, which prefixes the <c>.files</c> and <c>.chunks</c> collections.</param>
    /// <param name="configure">Configures the bucket.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="bucketName"/> or <paramref name="configure"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The bucket name is invalid.</exception>
    /// <exception cref="InvalidOperationException">The bucket name or the type pair is already registered.</exception>
    /// <remarks>A metadata and file ID type pair can be registered for one bucket only.</remarks>
    public GridFSBuilder WithBucket<TMetadata, TFileId>(String bucketName, Action<GridFSBucketBuilder> configure)
        where TMetadata : class
        where TFileId : notnull
    {
        ArgumentNullException.ThrowIfNull(configure);
        GridFSWireFormat.ValidateBucketName(bucketName, nameof(bucketName));
        if (_buckets.ContainsKey(bucketName) || _pendingBucketNames.Contains(bucketName))
            throw new InvalidOperationException($"The GridFS bucket '{bucketName}' is already registered.");

        var typePair = (typeof(TMetadata), typeof(TFileId));
        if (_bucketNamesByType.TryGetValue(typePair, out var duplicateName))
        {
            throw new InvalidOperationException(
                $"The GridFS bucket '{bucketName}' uses the metadata type '{typeof(TMetadata).FullName}' and the file ID type " +
                $"'{typeof(TFileId).FullName}', which are already registered for the bucket '{duplicateName}'. " +
                "A type pair can be registered for one bucket only; resolve further buckets through IGridFSBucketProvider.");
        }

        _bucketNamesByType.Add(typePair, bucketName);
        _pendingBucketNames.Add(bucketName);
        try
        {
            var bucketBuilder = new GridFSBucketBuilder();
            configure.Invoke(bucketBuilder);
            _buckets.Add(bucketName, new GridFSBucketRegistration<TMetadata, TFileId>(bucketBuilder.Build(bucketName)));
        }
        catch
        {
            _bucketNamesByType.Remove(typePair);
            throw;
        }
        finally
        {
            _pendingBucketNames.Remove(bucketName);
        }

        return this;
    }

    internal GridFSOptions Build()
        => new()
        {
            AutomaticIndexCreation = _automaticIndexCreation,
            Buckets = _buckets.ToImmutableDictionary(StringComparer.Ordinal)
        };
}
