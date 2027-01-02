// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using Chaos.Mongo.Configuration;

/// <summary>
/// Creates the indexes of a registered bucket, even when the bucket already holds files. It is only registered while
/// automatic index creation is enabled for the bucket.
/// </summary>
internal sealed class GridFSBucketConfigurator : IMongoConfigurator
{
    private readonly Func<CancellationToken, Task> _ensureIndexesAsync;

    public GridFSBucketConfigurator(Func<CancellationToken, Task> ensureIndexesAsync)
    {
        ArgumentNullException.ThrowIfNull(ensureIndexesAsync);
        _ensureIndexesAsync = ensureIndexesAsync;
    }

    /// <inheritdoc/>
    public Task ConfigureAsync(IMongoHelper helper, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(helper);
        return _ensureIndexesAsync.Invoke(cancellationToken);
    }
}
