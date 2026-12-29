// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

/// <summary>
/// Reads single members from stored aggregate states without deserializing the states as a whole, so a state that no
/// longer deserializes still yields them. The serializers of the mapped members apply, so custom representations are
/// read as they were written.
/// </summary>
/// <typeparam name="TAggregate">The aggregate type.</typeparam>
internal static class StoredAggregateState<TAggregate> where TAggregate : class, IAggregate, new()
{
    /// <summary>
    /// Creates the filter for the read model of an aggregate, for writes that work with the raw document. The mapped
    /// serializer applies, because an aggregate can store its identifier in another representation than the events.
    /// </summary>
    /// <param name="readModels">The collection of the read models.</param>
    /// <param name="aggregateId">The aggregate identifier.</param>
    /// <returns>The rendered filter.</returns>
    public static BsonDocument CreateIdFilter(IMongoCollection<TAggregate> readModels, Guid aggregateId)
        => Builders<TAggregate>.Filter
                               .Eq(a => a.Id, aggregateId)
                               .Render(new RenderArgs<TAggregate>(readModels.DocumentSerializer, readModels.Settings.SerializerRegistry));

    /// <summary>
    /// Gets the element name of a member, or the member's name when it is not mapped.
    /// </summary>
    /// <param name="memberName">The name of the member.</param>
    /// <returns>The element name.</returns>
    public static String ElementNameOf(String memberName) => MemberMapOf(memberName)?.ElementName ?? memberName;

    /// <summary>
    /// Reads the creation time of a stored state.
    /// </summary>
    /// <param name="state">The stored state.</param>
    /// <returns>The creation time, or <c>null</c> when the state records none that can be read.</returns>
    public static DateTime? ReadCreatedUtc(BsonDocument state) => Read<DateTime>(state, nameof(IAggregate.CreatedUtc));

    /// <summary>
    /// Reads the revision of a stored state.
    /// </summary>
    /// <param name="state">The stored state.</param>
    /// <returns>The revision, or <c>null</c> when the state records none that can be read.</returns>
    public static Int64? ReadRevision(BsonDocument state) => Read<Int64>(state, nameof(IAggregate.Revision));

    /// <summary>
    /// Reads the version of a stored state.
    /// </summary>
    /// <param name="state">The stored state.</param>
    /// <returns>The version, or <c>null</c> when the state records none that can be read.</returns>
    public static Int64? ReadVersion(BsonDocument state) => Read<Int64>(state, nameof(IAggregate.Version));

    private static BsonMemberMap? MemberMapOf(String memberName)
        => BsonClassMap.LookupClassMap(typeof(TAggregate)).AllMemberMaps.FirstOrDefault(m => m.MemberName == memberName);

    private static TValue? Read<TValue>(BsonDocument state, String memberName) where TValue : struct
    {
        if (MemberMapOf(memberName) is not { } memberMap)
        {
            return null;
        }

        try
        {
            if (!state.TryGetValue(memberMap.ElementName, out var value))
            {
                return null;
            }

            using var reader = new BsonDocumentReader(new BsonDocument(memberMap.ElementName, value));
            reader.ReadStartDocument();
            reader.ReadName(Utf8NameDecoder.Instance);
            return memberMap.GetSerializer().Deserialize(BsonDeserializationContext.CreateRoot(reader)) as TValue?;
        }
        catch (Exception)
        {
            // A custom serializer can fail in any way, and the callers continue without the value.
            return null;
        }
    }
}
