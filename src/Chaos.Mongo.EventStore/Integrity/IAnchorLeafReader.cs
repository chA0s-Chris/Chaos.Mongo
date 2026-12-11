// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Integrity;

/// <summary>
/// Streams the leaves of an anchor, which may exceed what fits into memory or one document, for example to replicate
/// them from a completion hook. Registered with integrity anchoring and with integrity verification.
/// </summary>
public interface IAnchorLeafReader
{
    /// <summary>
    /// Streams the leaves of an anchor in leaf order.
    /// </summary>
    /// <param name="anchorId">The anchor identifier.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The leaves with their inclusion proofs.</returns>
    IAsyncEnumerable<AnchorLeaf> ReadLeavesAsync(Guid anchorId, CancellationToken cancellationToken = default);
}
