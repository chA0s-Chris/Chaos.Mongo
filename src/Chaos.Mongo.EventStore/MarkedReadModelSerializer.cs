// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;

/// <summary>
/// Reads a stored read model and its <see cref="RebuildMarker{TAggregate}"/> from the same document, so an append
/// needs only one query for both.
/// </summary>
/// <typeparam name="TAggregate">The aggregate type.</typeparam>
internal sealed class MarkedReadModelSerializer<TAggregate> : SerializerBase<MarkedReadModel<TAggregate>>
    where TAggregate : class, IAggregate, new()
{
    private readonly IBsonSerializer<TAggregate> _aggregateSerializer;

    public MarkedReadModelSerializer(IBsonSerializer<TAggregate> aggregateSerializer)
    {
        ArgumentNullException.ThrowIfNull(aggregateSerializer);
        _aggregateSerializer = aggregateSerializer;
    }

    /// <inheritdoc/>
    public override MarkedReadModel<TAggregate> Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        var start = context.Reader.GetBookmark();
        var rebuildId = ReadMarker(context);
        context.Reader.ReturnToBookmark(start);
        return new MarkedReadModel<TAggregate>(_aggregateSerializer.Deserialize(context), rebuildId);
    }

    private static BsonValue ReadMarker(BsonDeserializationContext context)
    {
        var reader = context.Reader;
        reader.ReadStartDocument();
        while (reader.ReadBsonType() != BsonType.EndOfDocument)
        {
            if (reader.ReadName(Utf8NameDecoder.Instance) == RebuildMarker<TAggregate>.ElementName)
            {
                return BsonValueSerializer.Instance.Deserialize(context);
            }

            reader.SkipValue();
        }

        return BsonNull.Value;
    }
}
