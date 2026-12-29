// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using MongoDB.Bson.Serialization;

/// <summary>
/// The element that a rebuild adds to the read model it writes. It holds a new random value each time, so an append
/// that loaded the read model before the rebuild notices that it was replaced: a rebuild takes no stream position,
/// which would otherwise reveal the conflict.
/// </summary>
/// <remarks>
/// Appends drop the element again. That is safe, because such an append also takes a stream position, on which every
/// append that started earlier fails.
/// </remarks>
/// <typeparam name="TAggregate">The aggregate type.</typeparam>
internal static class RebuildMarker<TAggregate> where TAggregate : class, IAggregate, new()
{
    /// <summary>
    /// The reserved element name.
    /// </summary>
    public const String ElementName = "_rebuildId";

    /// <summary>
    /// Gets a value indicating whether read models of this type can carry the marker. If not, they are never rebuilt,
    /// and an element with this name belongs to the application.
    /// </summary>
    public static Boolean IsSupported => FindObstacle() is null;

    /// <summary>
    /// Ensures that read models of this type can carry the marker.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when the mapping of the aggregate rules the marker out.</exception>
    public static void EnsureSupported()
    {
        if (FindObstacle() is { } obstacle)
        {
            throw new InvalidOperationException(
                $"Derived data of aggregate type {typeof(TAggregate).Name} cannot be rebuilt: {obstacle} A rebuilt read model carries " +
                $"the additional element '{ElementName}', which the mapping of the aggregate must ignore.");
        }
    }

    private static String? FindObstacle()
    {
        if (BsonSerializer.LookupSerializer<TAggregate>() is not BsonClassMapSerializer<TAggregate>)
        {
            return "It uses a custom serializer that is not based on a class map.";
        }

        // Looking the class map up freezes it, so inherited members and settings are included.
        var classMap = BsonClassMap.LookupClassMap(typeof(TAggregate));
        if (classMap.AllMemberMaps.FirstOrDefault(m => m.ElementName == ElementName) is { } member)
        {
            return $"Its class map stores the member {member.MemberName} as '{ElementName}'.";
        }

        if (classMap.ExtraElementsMemberMap is { } extraElements)
        {
            return $"Its class map collects unknown elements in the member {extraElements.MemberName}.";
        }

        return classMap.IgnoreExtraElements ? null : "Its class map does not ignore unknown elements.";
    }
}
