// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

/// <summary>
/// The result of rebuilding one aggregate during <see cref="IDerivedDataRebuilder{TAggregate}.RebuildAllAsync"/>.
/// </summary>
public sealed class DerivedDataRebuildResult
{
    /// <summary>
    /// Gets the identifier of the aggregate. Pass the last one to
    /// <see cref="IDerivedDataRebuilder{TAggregate}.RebuildAllAsync"/> to continue a run.
    /// </summary>
    public required Guid AggregateId { get; init; }

    /// <summary>
    /// Gets the error that prevented the rebuild, or <c>null</c> when it succeeded. The stored data of an aggregate with
    /// an error is unchanged.
    /// </summary>
    public Exception? Error { get; init; }

    /// <summary>
    /// Gets a value indicating whether the derived data of the aggregate was rebuilt.
    /// </summary>
    public Boolean Succeeded => Error is null;
}
