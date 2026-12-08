// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using MongoDB.Bson;
using MongoDB.Bson.Serialization;

/// <summary>
/// A files document read for a download, with its validated <c>length</c> and <c>chunkSize</c>.
/// </summary>
internal sealed class GridFSStoredFile
{
    private GridFSStoredFile(BsonDocument document, BsonValue id, Int64 length, Int32 chunkSizeBytes, Int32 lastChunkNumber)
    {
        Document = document;
        Id = id;
        Length = length;
        ChunkSizeBytes = chunkSizeBytes;
        LastChunkNumber = lastChunkNumber;
    }

    /// <summary>
    /// Gets the projection for a version check.
    /// </summary>
    public static BsonDocument VersionProjection { get; } = new()
    {
        { GridFSWireFormat.IdElement, 0 },
        { GridFSWireFormat.FileUploadDateElement, 1 },
        { GridFSWireFormat.FileLengthElement, 1 },
        { GridFSWireFormat.FileChunkSizeElement, 1 }
    };

    /// <summary>
    /// Gets the chunk size in bytes.
    /// </summary>
    public Int32 ChunkSizeBytes { get; }

    /// <summary>
    /// Gets the raw files document.
    /// </summary>
    public BsonDocument Document { get; }

    /// <summary>
    /// Gets the raw <c>_id</c>, which the chunks reference as <c>files_id</c>.
    /// </summary>
    public BsonValue Id { get; }

    /// <summary>
    /// Gets the number of the last chunk, or <c>-1</c> for a zero-length file.
    /// </summary>
    public Int32 LastChunkNumber { get; }

    /// <summary>
    /// Gets the length in bytes.
    /// </summary>
    public Int64 Length { get; }

    /// <summary>
    /// Creates the exception for a corrupt file with <paramref name="id"/>.
    /// </summary>
    public static GridFSCorruptFileException Corrupt(BsonValue id, String bucketName, String reason)
        => new($"The GridFS file {id} in bucket '{bucketName}' is corrupt: {reason}.");

    /// <summary>
    /// Validates <c>length</c> and <c>chunkSize</c> of <paramref name="document"/>. Both must be present and integral,
    /// <c>length</c> must not be negative, <c>chunkSize</c> must be positive, and the last chunk number must fit an
    /// <see cref="Int32"/>.
    /// </summary>
    /// <exception cref="GridFSCorruptFileException">The files document fails validation.</exception>
    public static GridFSStoredFile Parse(BsonDocument document, String bucketName)
    {
        var id = document.GetValue(GridFSWireFormat.IdElement, BsonNull.Value);
        var length = ReadIntegral(document, GridFSWireFormat.FileLengthElement, id, bucketName);
        if (length < 0)
            throw Corrupt(id, bucketName, $"its length {length} is negative");

        var chunkSize = ReadIntegral(document, GridFSWireFormat.FileChunkSizeElement, id, bucketName);
        if (chunkSize is <= 0 or > Int32.MaxValue)
            throw Corrupt(id, bucketName, $"its chunk size {chunkSize} is not between 1 and {Int32.MaxValue}");

        var chunkCount = length == 0 ? 0 : ((length - 1) / chunkSize) + 1;
        if (chunkCount - 1 > Int32.MaxValue)
            throw Corrupt(id, bucketName, $"its length {length} needs more than {Int32.MaxValue} chunks of {chunkSize} bytes");

        return new GridFSStoredFile(document, id, length, (Int32)chunkSize, (Int32)(chunkCount - 1));
    }

    /// <summary>
    /// Returns the expected size of chunk <paramref name="chunkNumber"/>.
    /// </summary>
    public Int32 ExpectedChunkSize(Int64 chunkNumber)
        => chunkNumber < LastChunkNumber ? ChunkSizeBytes : (Int32)(Length - ((Int64)LastChunkNumber * ChunkSizeBytes));

    /// <summary>
    /// Returns whether <paramref name="current"/> is the same version of the file: <c>uploadDate</c>, <c>length</c> and
    /// <c>chunkSize</c> are unchanged.
    /// </summary>
    public Boolean IsSameVersion(BsonDocument current)
        => SameValue(current, GridFSWireFormat.FileUploadDateElement)
           && SameValue(current, GridFSWireFormat.FileLengthElement)
           && SameValue(current, GridFSWireFormat.FileChunkSizeElement);

    /// <summary>
    /// Deserializes the typed file, with <c>length</c> and <c>chunkSize</c> converted to their wire types.
    /// </summary>
    public GridFSFile<TMetadata, TFileId> ToFile<TMetadata, TFileId>()
        where TMetadata : class
        where TFileId : notnull
    {
        var normalized = new BsonDocument(Document)
        {
            [GridFSWireFormat.FileLengthElement] = new BsonInt64(Length),
            [GridFSWireFormat.FileChunkSizeElement] = new BsonInt32(ChunkSizeBytes)
        };
        if (normalized.TryGetValue(GridFSWireFormat.IdElement, out var id))
            normalized[GridFSWireFormat.IdElement] = GridFSBucket<TMetadata, TFileId>.CopySerializedId(id);

        return BsonSerializer.Deserialize<GridFSFile<TMetadata, TFileId>>(normalized);
    }

    /// <summary>
    /// Reads <paramref name="value"/> as an integer in the <see cref="Int64"/> range when it is an <c>Int32</c>, an
    /// <c>Int64</c>, or an integral <c>Double</c> or <c>Decimal128</c>, as other GridFS implementations may write them.
    /// </summary>
    internal static Boolean TryReadIntegral(BsonValue value, out Int64 result)
    {
        switch (value)
        {
            case BsonInt32 int32:
                result = int32.Value;
                return true;
            case BsonInt64 int64:
                result = int64.Value;
                return true;
            // 2^63 is the first double above Int64.MaxValue.
            case BsonDouble { Value: var number } when Double.IsInteger(number) && number >= Int64.MinValue && number < 9223372036854775808.0:
                result = (Int64)number;
                return true;
            case BsonDecimal128 { Value: var number }:
                return TryConvertToInt64(number, out result);
            default:
                result = 0;
                return false;
        }
    }

    private static Int64 ReadIntegral(BsonDocument document, String elementName, BsonValue id, String bucketName)
    {
        if (!document.TryGetValue(elementName, out var value))
            throw Corrupt(id, bucketName, $"it has no {elementName}");

        return TryReadIntegral(value, out var integral)
            ? integral
            : throw Corrupt(id, bucketName, $"its {elementName} {value} is not an integral number");
    }

    /// <summary>
    /// Converts a <see cref="Decimal128"/> that is an integer in the <see cref="Int64"/> range, in any notation such as
    /// <c>10</c>, <c>10.00</c> or <c>1E+1</c>.
    /// </summary>
    private static Boolean TryConvertToInt64(Decimal128 value, out Int64 result)
    {
        result = 0;
        if (Decimal128.IsNaN(value) || Decimal128.IsInfinity(value))
            return false;

        // The value is its significand times ten to the power of its exponent. 2^63 is the magnitude of Int64.MinValue.
        var magnitude = new UInt128(Decimal128.GetSignificandHighBits(value), Decimal128.GetSignificandLowBits(value));
        var limit = (UInt128)Int64.MaxValue + 1;
        for (var exponent = Decimal128.GetExponent(value); exponent < 0 && magnitude != 0; exponent++)
        {
            if (magnitude % 10 != 0)
                return false;

            magnitude /= 10;
        }

        for (var exponent = Decimal128.GetExponent(value); exponent > 0 && magnitude != 0; exponent--)
        {
            if (magnitude > limit / 10)
                return false;

            magnitude *= 10;
        }

        var negative = Decimal128.IsNegative(value);
        if (magnitude > (negative ? limit : limit - 1))
            return false;

        result = negative ? unchecked((Int64)(0UL - (UInt64)magnitude)) : (Int64)magnitude;
        return true;
    }

    private Boolean SameValue(BsonDocument current, String elementName)
    {
        var hasOriginal = Document.TryGetValue(elementName, out var original);
        var hasCurrent = current.TryGetValue(elementName, out var value);
        return hasOriginal == hasCurrent && (!hasOriginal || original.CompareTo(value) == 0);
    }
}
