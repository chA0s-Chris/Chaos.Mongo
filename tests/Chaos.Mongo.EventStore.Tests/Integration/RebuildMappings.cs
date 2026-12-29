// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Tests.Integration;

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;

/// <summary>
/// The class maps of the aggregates in the rebuild tests that do not use the mapping of the event store.
/// </summary>
internal static class RebuildMappings
{
    /// <summary>
    /// Registers the class maps of the aggregates with a mapping of their own. Class maps are process-wide, so every
    /// fixture that uses these types must call this first.
    /// </summary>
    public static void Register()
    {
        // Building a class map makes the driver cache its default Guid serializer for the whole process, so the one of the
        // event store must be registered first.
        MongoEventStoreSerializationSetup.EnsureGuidSerializer();
        var guidAsString = new GuidSerializer(BsonType.String);
        RegisterAggregate<StringIdAggregate>(true, cm =>
        {
            cm.MapIdMember(a => a.Id).SetSerializer(guidAsString);
            cm.GetMemberMap(a => a.CreatedUtc).SetElementName("created");
            cm.GetMemberMap(a => a.Revision).SetElementName("rev");
            cm.GetMemberMap(a => a.Version).SetElementName("ver");
        });
        BsonClassMap.TryRegisterClassMap<Event<StringIdAggregate>>(cm =>
        {
            cm.AutoMap();
            cm.SetIgnoreExtraElements(true);
            cm.SetIsRootClass(true);
            cm.MapIdMember(e => e.Id).SetSerializer(new GuidSerializer(GuidRepresentation.Standard));
            cm.GetMemberMap(e => e.AggregateId).SetSerializer(new Version7GuidSerializer(guidAsString));
        });

        BsonClassMap.TryRegisterClassMap<MappedAggregate>(cm =>
        {
            cm.AutoMap();
            cm.MapIdMember(a => a.Id).SetSerializer(new GuidSerializer(GuidRepresentation.Standard));
        });
        RegisterAggregate<StrictAggregate>(false);
        RegisterAggregate<CapturingAggregate>(false);
        RegisterAggregate<OwnMarkerAggregate>(true);
        RegisterAggregate<CustomSerializerAggregate>(true);
        BsonSerializer.TryRegisterSerializer(new CustomAggregateSerializer());
    }

    private static void RegisterAggregate<TAggregate>(Boolean ignoreExtraElements, Action<BsonClassMap<TAggregate>>? configure = null)
        where TAggregate : ICountingAggregate
        => BsonClassMap.TryRegisterClassMap<TAggregate>(cm =>
        {
            cm.AutoMap();
            cm.SetIgnoreExtraElements(ignoreExtraElements);
            configure?.Invoke(cm);
        });

    /// <summary>
    /// Rejects identifiers of other versions, as an application can do that only creates version 7.
    /// </summary>
    private sealed class Version7GuidSerializer : SerializerBase<Guid>
    {
        private readonly GuidSerializer _inner;

        public Version7GuidSerializer(GuidSerializer inner)
        {
            _inner = inner;
        }

        public override Guid Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
            => _inner.Deserialize(context, args);

        public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, Guid value)
        {
            if (value.Version != 7)
            {
                throw new BsonSerializationException($"The identifier has version {value.Version} instead of 7.");
            }

            _inner.Serialize(context, args, value);
        }
    }
}
