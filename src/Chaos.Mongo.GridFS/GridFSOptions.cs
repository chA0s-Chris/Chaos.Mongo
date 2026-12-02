// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using System.Collections.Immutable;

/// <summary>
/// The GridFS settings registered by <c>WithGridFS</c>.
/// </summary>
internal sealed class GridFSOptions
{
    /// <summary>
    /// Gets the global automatic index creation setting, which unregistered buckets follow.
    /// </summary>
    public Boolean AutomaticIndexCreation { get; init; } = true;

    /// <summary>
    /// Gets the registered buckets by name.
    /// </summary>
    public ImmutableDictionary<String, GridFSBucketRegistration> Buckets { get; init; } =
        ImmutableDictionary<String, GridFSBucketRegistration>.Empty.WithComparers(StringComparer.Ordinal);

    /// <summary>
    /// Returns whether indexes are created automatically for <paramref name="bucket"/>.
    /// </summary>
    public Boolean IsAutomaticIndexCreationEnabled(GridFSBucketOptions bucket) => bucket.AutomaticIndexCreation ?? AutomaticIndexCreation;
}
