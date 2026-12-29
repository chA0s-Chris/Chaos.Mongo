// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using Chaos.Mongo.EventStore.Integrity;
using MongoDB.Driver;

/// <summary>
/// The position and revision of the last event in a stream; both are zero for an empty stream.
/// </summary>
/// <param name="Version">The version of the last event.</param>
/// <param name="Revision">The normalized revision of the last event.</param>
/// <param name="Exists">
/// Whether the stream has an event. The version does not tell, because a damaged event can be stored at version 0.
/// </param>
internal readonly record struct StreamHead(Int64 Version, Int64 Revision, Boolean Exists)
{
    /// <summary>
    /// Reads the position and normalized revision of the last event in the stream through an indexed
    /// point read on <c>(AggregateId, Version)</c>. Only these two elements are projected, so the head is
    /// read without deserializing the event itself.
    /// </summary>
    public static async Task<StreamHead> ReadAsync<TAggregate>(
        IMongoCollection<Event<TAggregate>> eventsCollection,
        Guid aggregateId,
        CancellationToken cancellationToken,
        IClientSessionHandle? session = null)
        where TAggregate : class, IAggregate, new()
    {
        var versionElement = EventDocumentFields<TAggregate>.Version;
        var revisionElement = EventDocumentFields<TAggregate>.Revision;

        var filter = Builders<Event<TAggregate>>.Filter.Eq(e => e.AggregateId, aggregateId);
        var query = session is null ? eventsCollection.Find(filter) : eventsCollection.Find(session, filter);
        var lastEvent = await query
                              .SortByDescending(e => e.Version)
                              .Limit(1)
                              .Project(Builders<Event<TAggregate>>.Projection
                                                                  .Include(versionElement)
                                                                  .Include(revisionElement)
                                                                  .Exclude("_id"))
                              .FirstOrDefaultAsync(cancellationToken);

        if (lastEvent is null)
        {
            return new StreamHead(0, 0, false);
        }

        var version = lastEvent[versionElement].ToInt64();
        var revision = lastEvent.TryGetValue(revisionElement, out var revisionValue) ? revisionValue.ToInt64() : 0;
        return new StreamHead(version, LegacyRevision.Of(revision, version), true);
    }
}
