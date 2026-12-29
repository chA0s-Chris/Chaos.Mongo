// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Tests.Integration;

using Chaos.Mongo.EventStore.Errors;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.Serializers;

/// <summary>
/// A tally as an earlier version of an application computed it. <see cref="TallyAggregate"/> reads the same documents.
/// </summary>
public class OldTallyAggregate : Aggregate
{
    public Int64 Total { get; set; }
}

public class OldTallyCountedEvent : Event<OldTallyAggregate>
{
    public Int64 Amount { get; set; }

    public override void Execute(OldTallyAggregate aggregate) => aggregate.Total += Amount;
}

public class OldTallyViewedEvent : ObservationalEvent<OldTallyAggregate> { }

/// <summary>
/// The current tally, whose event counts every amount ten times.
/// </summary>
public class TallyAggregate : Aggregate
{
    public Int64 Total { get; set; }
}

public class TallyCountedEvent : Event<TallyAggregate>
{
    public Int64 Amount { get; set; }

    /// <summary>
    /// Makes the replay throw when a test adds it to the stored event: <c>validation</c> for an exception of the event
    /// store, and any other value for one of the application.
    /// </summary>
    [BsonIgnoreIfNull]
    public String? Failure { get; set; }

    [BsonIgnoreIfNull]
    public DateTime? StartedUtc { get; set; }

    public override void Execute(TallyAggregate aggregate)
    {
        if (Failure is not null)
        {
            throw Failure == "validation" ? new MongoEventValidationException(Failure) : new TimeoutException(Failure);
        }

        aggregate.CreatedUtc = StartedUtc ?? aggregate.CreatedUtc;
        aggregate.Total += Amount * 10;
    }
}

public class TallyViewedEvent : ObservationalEvent<TallyAggregate> { }

/// <summary>
/// An aggregate that is serialized with its identifier first. Only then does MongoDB recognize a replacement with
/// identical content and write nothing, so aggregates that extend <see cref="Aggregate"/> do not cover that case.
/// </summary>
public class MemoAggregate : IMemoAggregate
{
    public DateTime CreatedUtc { get; set; }

    [BsonElement(Order = 0)]
    public Guid Id { get; set; }

    public List<String?> Memos { get; set; } = [];
    public Int64 Revision { get; set; }
    public Int64 Version { get; set; }
}

public class MemoRecordedEvent : MemoRecordedEvent<MemoAggregate> { }

/// <summary>
/// A <see cref="MemoAggregate"/> whose class map stores the identifier as a string, unlike the events.
/// </summary>
public class StringIdMemoAggregate : IMemoAggregate
{
    public DateTime CreatedUtc { get; set; }

    [BsonElement(Order = 0)]
    public Guid Id { get; set; }

    public List<String?> Memos { get; set; } = [];
    public Int64 Revision { get; set; }
    public Int64 Version { get; set; }
}

public class StringIdMemoRecordedEvent : MemoRecordedEvent<StringIdMemoAggregate> { }

/// <summary>
/// A <see cref="MemoAggregate"/> whose class map stores nothing but the identifier after the first event.
/// </summary>
public class IdOnlyMemoAggregate : IMemoAggregate
{
    [BsonIgnore]
    public DateTime CreatedUtc { get; set; }

    public Guid Id { get; set; }

    [BsonIgnore]
    public List<String?> Memos { get; set; } = [];

    [BsonDefaultValue(1L)]
    [BsonIgnoreIfDefault]
    public Int64 Revision { get; set; }

    [BsonDefaultValue(1L)]
    [BsonIgnoreIfDefault]
    public Int64 Version { get; set; }
}

public class IdOnlyMemoRecordedEvent : MemoRecordedEvent<IdOnlyMemoAggregate> { }

public interface IMemoAggregate : IAggregate
{
    List<String?> Memos { get; }
}

public abstract class MemoRecordedEvent<TAggregate> : Event<TAggregate>
    where TAggregate : class, IMemoAggregate, new()
{
    public String? Memo { get; set; }

    public override void Execute(TAggregate aggregate) => aggregate.Memos.Add(Memo);
}

/// <summary>
/// An aggregate that stores its creation time as a string and records it when an event is executed.
/// </summary>
public class StringDateAggregate : IAggregate
{
    public List<DateTime> Observed { get; set; } = [];

    [BsonRepresentation(BsonType.String)]
    public DateTime CreatedUtc { get; set; }

    public Guid Id { get; set; }
    public Int64 Revision { get; set; }
    public Int64 Version { get; set; }
}

public class StringDateObservedEvent : Event<StringDateAggregate>
{
    public override void Execute(StringDateAggregate aggregate) => aggregate.Observed.Add(aggregate.CreatedUtc);
}

/// <summary>
/// An aggregate whose class maps store identifiers as strings and rename the elements.
/// </summary>
public class StringIdAggregate : ICountingAggregate
{
    public Int64 Count { get; set; }
    public DateTime CreatedUtc { get; set; }
    public Guid Id { get; set; }
    public Int64 Revision { get; set; }
    public Int64 Version { get; set; }
}

public class StringIdCountedEvent : MappedCountedEvent<StringIdAggregate> { }

/// <summary>
/// An aggregate whose class map rejects unknown elements.
/// </summary>
public class StrictAggregate : MappedAggregate { }

public class StrictCountedEvent : MappedCountedEvent<StrictAggregate> { }

/// <summary>
/// An aggregate whose class map collects unknown elements.
/// </summary>
public class CapturingAggregate : MappedAggregate
{
    [BsonExtraElements]
    public BsonDocument? Extra { get; set; }
}

public class CapturingCountedEvent : MappedCountedEvent<CapturingAggregate> { }

/// <summary>
/// An aggregate that stores a member of its own under the element name of the rebuild marker.
/// </summary>
public class OwnMarkerAggregate : MappedAggregate
{
    [BsonElement("_rebuildId")]
    public String Marker { get; set; } = "own";
}

public class OwnMarkerCountedEvent : MappedCountedEvent<OwnMarkerAggregate> { }

/// <summary>
/// An aggregate with a serializer that is not based on a class map.
/// </summary>
public class CustomSerializerAggregate : MappedAggregate { }

public class CustomSerializerCountedEvent : MappedCountedEvent<CustomSerializerAggregate> { }

public sealed class CustomAggregateSerializer : SerializerBase<CustomSerializerAggregate>, IBsonDocumentSerializer
{
    private readonly BsonClassMapSerializer<CustomSerializerAggregate> _inner = new(BsonClassMap.LookupClassMap(typeof(CustomSerializerAggregate)));

    public override CustomSerializerAggregate Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
        => _inner.Deserialize(context, args);

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, CustomSerializerAggregate value)
        => _inner.Serialize(context, args, value);

    public Boolean TryGetMemberSerializationInfo(String memberName, out BsonSerializationInfo serializationInfo)
        => _inner.TryGetMemberSerializationInfo(memberName, out serializationInfo);
}

/// <summary>
/// A base for aggregates whose class maps the tests register themselves. It does not extend <see cref="Aggregate"/>,
/// because the event store registers that class map for all aggregates.
/// </summary>
public abstract class MappedAggregate : ICountingAggregate
{
    public Int64 Count { get; set; }
    public DateTime CreatedUtc { get; set; }
    public Guid Id { get; set; }
    public Int64 Revision { get; set; }
    public Int64 Version { get; set; }
}

public interface ICountingAggregate : IAggregate
{
    Int64 Count { get; set; }
}

public abstract class MappedCountedEvent<TAggregate> : Event<TAggregate>
    where TAggregate : class, ICountingAggregate, new()
{
    public override void Execute(TAggregate aggregate) => aggregate.Count++;
}
