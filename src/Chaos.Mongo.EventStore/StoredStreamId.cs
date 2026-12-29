// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using Chaos.Mongo.EventStore.Integrity;
using MongoDB.Bson;
using System.Buffers.Binary;
using System.Text;

/// <summary>
/// The identifier of a stream as the bytes that MongoDB stores. They are kept undecoded, because the driver rejects some
/// values that MongoDB accepts, such as a UUID with a wrong length.
/// </summary>
internal sealed class StoredStreamId
{
    private readonly BsonType _type;
    private readonly Byte[] _value;

    /// <summary>
    /// Creates the identifier from a serialized document that contains it.
    /// </summary>
    /// <param name="document">The serialized document.</param>
    /// <param name="elementName">The name of the top-level element with the identifier.</param>
    public StoredStreamId(Byte[] document, String elementName)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrEmpty(elementName);
        if (!RawBsonElements.TryLocate(document, elementName, out _type, out var value))
        {
            throw new ArgumentException($"The document has no element '{elementName}'.", nameof(document));
        }

        _value = document[value];
    }

    /// <summary>
    /// Gets the BSON type of the stored value.
    /// </summary>
    public BsonType Type => _type;

    /// <summary>
    /// Gets a value indicating whether another identifier is stored with the same type and bytes.
    /// </summary>
    /// <param name="other">The other identifier.</param>
    /// <returns><c>true</c> when both are stored identically; otherwise <c>false</c>.</returns>
    public Boolean IsStoredAs(StoredStreamId other) => _type == other._type && _value.AsSpan().SequenceEqual(other._value);

    /// <summary>
    /// Creates a serialized document with the identifier as its only element.
    /// </summary>
    /// <param name="elementName">The name of the element.</param>
    /// <returns>The serialized document.</returns>
    public Byte[] ToDocument(String elementName)
    {
        Byte[] element = [(Byte)_type, .. Encoding.UTF8.GetBytes(elementName), 0, .. _value];
        var length = new Byte[sizeof(Int32)];
        BinaryPrimitives.WriteInt32LittleEndian(length, sizeof(Int32) + element.Length + 1);
        return [.. length, .. element, 0];
    }

    /// <summary>
    /// Describes the stored value for a log message, as bytes if the driver cannot read it.
    /// </summary>
    /// <returns>The description.</returns>
    public override String ToString()
    {
        try
        {
            using var document = new RawBsonDocument(ToDocument("value"));
            return $"{document[0]}";
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException)
        {
            return $"{_type} 0x{Convert.ToHexString(_value)}";
        }
    }
}
