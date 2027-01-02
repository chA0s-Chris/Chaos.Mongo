// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;

/// <summary>
/// Registers the class maps of the files and chunks documents with the element names, defaults and serializers of the
/// GridFS specification, so the application's conventions cannot change the wire format.
/// </summary>
internal static class GridFSSerializationSetup
{
    private static readonly GuidSerializer GuidStandardSerializer = new(GuidRepresentation.Standard);

    /// <summary>
    /// Serializes <see cref="RegisterClassMaps{TMetadata,TFileId}"/>. Class maps are process-global and checked before
    /// they are registered, so concurrent calls would otherwise both register the same class map.
    /// </summary>
    private static readonly Object RegistrationLock = new();

    /// <summary>
    /// Tries to register a <see cref="GuidSerializer"/> with <see cref="GuidRepresentation.Standard"/> and keeps any
    /// serializer that is already registered.
    /// </summary>
    public static void EnsureGuidSerializer()
    {
        try
        {
            BsonSerializer.RegisterSerializer(GuidStandardSerializer);
        }
        catch (BsonSerializationException)
        {
            // A serializer is already registered or was already resolved; the ID members fall back to their own.
        }
    }

    /// <summary>
    /// Registers the class maps of <see cref="GridFSFile{TMetadata,TFileId}"/> and <see cref="GridFSChunk{TFileId}"/>,
    /// or checks that existing ones match the wire format. Calling it repeatedly and from several threads at once is
    /// safe.
    /// </summary>
    /// <exception cref="InvalidOperationException">An existing class map does not match the wire format.</exception>
    public static void RegisterClassMaps<TMetadata, TFileId>()
        where TMetadata : class
        where TFileId : notnull
    {
        lock (RegistrationLock)
        {
            var fileClassMap = RegisterFileClassMap<TMetadata, TFileId>();
            var idSerializer = fileClassMap.IdMemberMap.GetSerializer();
            RegisterChunkClassMap<TFileId>(idSerializer, fileClassMap.ClassType);
        }
    }

    /// <summary>
    /// Resolves the serializer of the file ID once. A <see cref="Guid"/> ID uses the registry's serializer unless it
    /// writes binary data without a specified representation, and then a serializer with
    /// <see cref="GuidRepresentation.Standard"/>.
    /// </summary>
    internal static IBsonSerializer ResolveIdSerializer<TFileId>()
    {
        var serializer = BsonSerializer.LookupSerializer<TFileId>();
        return IsUnspecifiedBinaryGuidSerializer(serializer)
            ? GuidStandardSerializer
            : serializer;
    }

    /// <summary>
    /// Returns whether both serializers write the same BSON. The driver's serializers compare their configuration, such as
    /// the representation, in <see cref="Object.Equals(Object)"/>.
    /// </summary>
    private static Boolean AreEquivalent(IBsonSerializer expected, IBsonSerializer actual)
        => ReferenceEquals(expected, actual) || expected.Equals(actual);

    private static void CheckIgnoreExtraElements(BsonClassMap classMap)
    {
        if (!classMap.IgnoreExtraElements)
            throw Mismatch(classMap.ClassType, "class map must ignore extra elements");
    }

    private static void CheckMember(BsonClassMap classMap,
                                    String memberName,
                                    String elementName,
                                    Boolean pinned,
                                    Func<IBsonSerializer, Boolean>? serializerMatches,
                                    Boolean omittedWhenNull = false)
    {
        var memberMap = classMap.GetMemberMap(memberName);
        if (memberMap is null || !String.Equals(memberMap.ElementName, elementName, StringComparison.Ordinal) ||
            (pinned && memberMap.IgnoreIfDefault) ||
            (omittedWhenNull && (!memberMap.IgnoreIfNull || memberMap.IsRequired || memberMap.DefaultValue is not null)) ||
            memberMap.ShouldSerializeMethod is not null ||
            (serializerMatches is not null && !serializerMatches.Invoke(memberMap.GetSerializer())))
        {
            throw Mismatch(classMap.ClassType, $"member '{memberName}' must be mapped to the element '{elementName}'" +
                                               (pinned ? " with IgnoreIfDefault disabled," : String.Empty) +
                                               (omittedWhenNull ? " with IgnoreIfNull enabled, IsRequired disabled and no default value," : String.Empty) +
                                               " without a ShouldSerialize method" +
                                               (serializerMatches is null ? String.Empty : " and with the GridFS serializer"));
        }
    }

    /// <summary>
    /// Returns whether <paramref name="serializer"/> writes a <see cref="Guid"/> as binary data without a specified
    /// representation, so it cannot serialize one. A <see cref="Guid"/> serializer with another BSON type, such as a
    /// string, needs no representation.
    /// </summary>
    private static Boolean IsUnspecifiedBinaryGuidSerializer(IBsonSerializer serializer)
        => serializer is GuidSerializer { Representation: BsonType.Binary, GuidRepresentation: GuidRepresentation.Unspecified };

    private static InvalidOperationException Mismatch(Type classType, String detail)
        => new($"The class map of '{classType.FullName}' does not match the GridFS wire format: its {detail}. " +
               "If the application registered the class map, remove that registration. The MongoDB driver can also create a class map automatically. " +
               "Resolve the GridFS bucket before using its file type with the driver.");

    private static void RegisterChunkClassMap<TFileId>(IBsonSerializer idSerializer, Type fileType)
        where TFileId : notnull
    {
        if (BsonClassMap.IsClassMapRegistered(typeof(GridFSChunk<TFileId>)))
        {
            var existing = BsonClassMap.LookupClassMap(typeof(GridFSChunk<TFileId>));
            CheckIgnoreExtraElements(existing);
            CheckMember(existing, nameof(GridFSChunk<TFileId>.Id), GridFSWireFormat.IdElement, true,
                        s => s is ObjectIdSerializer { Representation: BsonType.ObjectId });
            CheckMember(existing, nameof(GridFSChunk<TFileId>.FilesId), GridFSWireFormat.ChunkFilesIdElement, true, null);

            // The chunks class map takes its files_id serializer from the first files class map of this ID type, so a
            // later files class map with another ID serializer conflicts with that one, not with the chunks class map.
            if (existing.GetMemberMap(nameof(GridFSChunk<TFileId>.FilesId)) is { } filesIdMemberMap &&
                !AreEquivalent(idSerializer, filesIdMemberMap.GetSerializer()))
            {
                throw new InvalidOperationException(
                    $"The class map of '{fileType.FullName}' serializes its ID differently from the files class map that GridFS buckets " +
                    $"with the ID type '{typeof(TFileId).FullName}' already use. Use the same ID serializer in every files class map of " +
                    "that ID type.");
            }

            CheckMember(existing, nameof(GridFSChunk<TFileId>.N), GridFSWireFormat.ChunkNumberElement, true,
                        s => s is Int32Serializer { Representation: BsonType.Int32 });
            CheckMember(existing, nameof(GridFSChunk<TFileId>.Data), GridFSWireFormat.ChunkDataElement, true,
                        s => s is ByteArraySerializer { Representation: BsonType.Binary });
            if (existing.IdMemberMap?.MemberName != nameof(GridFSChunk<TFileId>.Id))
                throw Mismatch(existing.ClassType, $"member '{nameof(GridFSChunk<TFileId>.Id)}' must be its ID member");

            return;
        }

        var classMap = new BsonClassMap<GridFSChunk<TFileId>>();
        classMap.SetIgnoreExtraElements(true);
        classMap.MapIdMember(c => c.Id).SetElementName(GridFSWireFormat.IdElement).SetSerializer(new ObjectIdSerializer()).SetIgnoreIfDefault(false);
        classMap.MapMember(c => c.FilesId).SetElementName(GridFSWireFormat.ChunkFilesIdElement).SetSerializer(idSerializer).SetIgnoreIfDefault(false);
        classMap.MapMember(c => c.N).SetElementName(GridFSWireFormat.ChunkNumberElement).SetSerializer(new Int32Serializer(BsonType.Int32)).SetIgnoreIfDefault(false);
        classMap.MapMember(c => c.Data)
                .SetElementName(GridFSWireFormat.ChunkDataElement)
                .SetSerializer(new ByteArraySerializer(BsonType.Binary))
                .SetIgnoreIfDefault(false);
        BsonClassMap.RegisterClassMap(classMap);
    }

    private static BsonClassMap RegisterFileClassMap<TMetadata, TFileId>()
        where TMetadata : class
        where TFileId : notnull
    {
        if (BsonClassMap.IsClassMapRegistered(typeof(GridFSFile<TMetadata, TFileId>)))
        {
            var existing = BsonClassMap.LookupClassMap(typeof(GridFSFile<TMetadata, TFileId>));
            if (existing.ExtraElementsMemberMap is { } extraElements)
                throw Mismatch(existing.ClassType, $"member '{extraElements.MemberName}' must not capture extra elements");

            CheckIgnoreExtraElements(existing);

            // Validate Guid IDs against the resolved serializer before any files map can set the shared chunks serializer.
            var guidIdSerializer = typeof(TFileId) == typeof(Guid) ? ResolveIdSerializer<TFileId>() : null;
            var filesIdSerializer = BsonClassMap.IsClassMapRegistered(typeof(GridFSChunk<TFileId>))
                ? BsonClassMap.LookupClassMap(typeof(GridFSChunk<TFileId>)).GetMemberMap(nameof(GridFSChunk<TFileId>.FilesId))?.GetSerializer()
                : null;
            CheckMember(existing, nameof(GridFSFile<TMetadata, TFileId>.Id), GridFSWireFormat.IdElement, true,
                        s => (guidIdSerializer is null || AreEquivalent(guidIdSerializer, s)) &&
                             (filesIdSerializer is null || AreEquivalent(filesIdSerializer, s)));
            CheckMember(existing, nameof(GridFSFile<TMetadata, TFileId>.Filename), GridFSWireFormat.FileFilenameElement, false,
                        s => s is StringSerializer { Representation: BsonType.String }, true);
            CheckMember(existing, nameof(GridFSFile<TMetadata, TFileId>.Length), GridFSWireFormat.FileLengthElement, true,
                        s => s is Int64Serializer { Representation: BsonType.Int64 });
            CheckMember(existing, nameof(GridFSFile<TMetadata, TFileId>.ChunkSizeBytes), GridFSWireFormat.FileChunkSizeElement, true,
                        s => s is Int32Serializer { Representation: BsonType.Int32 });
            CheckMember(existing, nameof(GridFSFile<TMetadata, TFileId>.UploadDateUtc), GridFSWireFormat.FileUploadDateElement, true,
                        s => s is DateTimeSerializer { Kind: DateTimeKind.Utc, Representation: BsonType.DateTime, DateOnly: false });
            CheckMember(existing, nameof(GridFSFile<TMetadata, TFileId>.Metadata), GridFSWireFormat.FileMetadataElement, false, null, true);
            if (existing.IdMemberMap?.MemberName != nameof(GridFSFile<TMetadata, TFileId>.Id))
                throw Mismatch(existing.ClassType, $"member '{nameof(GridFSFile<TMetadata, TFileId>.Id)}' must be its ID member");

            return existing;
        }

        var classMap = new BsonClassMap<GridFSFile<TMetadata, TFileId>>();
        classMap.SetIgnoreExtraElements(true);
        classMap.MapIdMember(f => f.Id)
                .SetElementName(GridFSWireFormat.IdElement)
                .SetSerializer(ResolveIdSerializer<TFileId>())
                .SetIgnoreIfDefault(false);
        classMap.MapMember(f => f.Filename)
                .SetElementName(GridFSWireFormat.FileFilenameElement)
                .SetSerializer(new StringSerializer())
                .SetIgnoreIfDefault(false)
                .SetIgnoreIfNull(true);
        classMap.MapMember(f => f.Length).SetElementName(GridFSWireFormat.FileLengthElement).SetSerializer(new Int64Serializer(BsonType.Int64)).SetIgnoreIfDefault(false);
        classMap.MapMember(f => f.ChunkSizeBytes)
                .SetElementName(GridFSWireFormat.FileChunkSizeElement)
                .SetSerializer(new Int32Serializer(BsonType.Int32))
                .SetIgnoreIfDefault(false);
        classMap.MapMember(f => f.UploadDateUtc)
                .SetElementName(GridFSWireFormat.FileUploadDateElement)
                .SetSerializer(new DateTimeSerializer(DateTimeKind.Utc, BsonType.DateTime))
                .SetIgnoreIfDefault(false);
        classMap.MapMember(f => f.Metadata).SetElementName(GridFSWireFormat.FileMetadataElement).SetIgnoreIfDefault(false).SetIgnoreIfNull(true);
        BsonClassMap.RegisterClassMap(classMap);
        return classMap;
    }
}
