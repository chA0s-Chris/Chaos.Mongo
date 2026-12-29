// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using MongoDB.Bson;

/// <summary>
/// A stored read model together with the value of its <see cref="RebuildMarker{TAggregate}"/>.
/// </summary>
/// <param name="Aggregate">The read model.</param>
/// <param name="RebuildId">The value of the marker, or <see cref="BsonNull"/> when the read model has none.</param>
/// <typeparam name="TAggregate">The aggregate type.</typeparam>
internal sealed record MarkedReadModel<TAggregate>(TAggregate Aggregate, BsonValue RebuildId)
    where TAggregate : class, IAggregate, new();
