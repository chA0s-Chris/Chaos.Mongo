// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using Chaos.Mongo.EventStore.Integrity;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

/// <summary>
/// Finds the streams of an event store in the order of their stored identifiers. The identifiers are read, written and
/// compared as the mapping of the events stores them, because an unprotected store can use any representation.
/// </summary>
/// <typeparam name="TAggregate">The aggregate type.</typeparam>
internal sealed class StoredStreamIds<TAggregate> where TAggregate : class, IAggregate, new()
{
    private readonly String _elementName;
    private readonly IMongoCollection<BsonDocument> _events;
    private readonly IBsonSerializer _serializer;
    private readonly BsonType _storedType;

    public StoredStreamIds(IMongoDatabase database, String eventsCollectionName)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrEmpty(eventsCollectionName);

        // A secondary can lag behind, so a stream that was just created could be missed.
        _events = database.GetCollection<BsonDocument>(eventsCollectionName).WithReadPreference(ReadPreference.Primary);
        _elementName = EventDocumentFields<TAggregate>.AggregateId;
        _serializer = BsonClassMap.LookupClassMap(typeof(Event<TAggregate>))
                                  .AllMemberMaps
                                  .First(m => m.MemberName == nameof(Event<TAggregate>.AggregateId))
                                  .GetSerializer();

        // Any identifier shows the type. A serializer can reject some of them, so this one has the version that the
        // documentation recommends.
        _storedType = Write(Guid.CreateVersion7()).Type;
    }

    /// <summary>
    /// Finds the first stream after the given one with one read on the index on the stream position. Values of another
    /// BSON type than the mapping writes are left out.
    /// </summary>
    /// <param name="after">The stored identifier to continue after, or <c>null</c> to start with the first stream.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The stored identifier, or <c>null</c> when there is no further stream.</returns>
    public async Task<StoredStreamId?> FindNextAsync(StoredStreamId? after, CancellationToken cancellationToken)
    {
        // An array matches the type of its items, so arrays are excluded separately.
        var filter = new BsonDocument(_elementName,
                                      new BsonDocument
                                      {
                                          { "$type", _storedType },
                                          { "$not", new BsonDocument("$type", BsonType.Array) }
                                      });
        if (after is not null)
        {
            filter = new BsonDocument("$and",
                                      new BsonArray
                                      {
                                          filter,
                                          new BsonDocument(_elementName, new RawBsonDocument(after.ToDocument("$gt")))
                                      });
        }

        using var document = await _events.Find(filter)
                                          .Sort(new BsonDocument
                                          {
                                              { _elementName, 1 },
                                              { EventDocumentFields<TAggregate>.Version, 1 }
                                          })
                                          .Project<RawBsonDocument>(new BsonDocument
                                          {
                                              { _elementName, 1 },
                                              { "_id", 0 }
                                          })
                                          .FirstOrDefaultAsync(cancellationToken);
        return document is null ? null : new StoredStreamId(document.ToBson(), _elementName);
    }

    /// <summary>
    /// Reads a stored identifier. A value that the mapping would write differently is no identifier, because the event
    /// store does not find its events either.
    /// </summary>
    /// <param name="stored">The stored value.</param>
    /// <param name="aggregateId">The identifier when the value is one.</param>
    /// <returns><c>true</c> when the value is an identifier; otherwise <c>false</c>.</returns>
    public Boolean TryRead(StoredStreamId stored, out Guid aggregateId)
    {
        try
        {
            using var stream = new MemoryStream(stored.ToDocument(_elementName), false);
            using var reader = new BsonBinaryReader(stream);
            reader.ReadStartDocument();
            reader.ReadName(Utf8NameDecoder.Instance);
            aggregateId = (Guid)_serializer.Deserialize(BsonDeserializationContext.CreateRoot(reader));
            return Write(aggregateId).IsStoredAs(stored);
        }
        catch (Exception)
        {
            // The driver rejects some stored values, and a custom serializer can fail in any way.
            aggregateId = Guid.Empty;
            return false;
        }
    }

    /// <summary>
    /// Converts an identifier to the value the mapping stores.
    /// </summary>
    /// <param name="aggregateId">The identifier.</param>
    /// <returns>The stored value.</returns>
    public StoredStreamId Write(Guid aggregateId)
    {
        using var stream = new MemoryStream();
        using var writer = new BsonBinaryWriter(stream);
        writer.WriteStartDocument();
        writer.WriteName(_elementName);
        _serializer.Serialize(BsonSerializationContext.CreateRoot(writer), aggregateId);
        writer.WriteEndDocument();
        return new StoredStreamId(stream.ToArray(), _elementName);
    }
}
