// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests;

using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Conventions;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using NUnit.Framework;

public class GridFSSerializationSetupTests
{
    [Test]
    public void Deserialize_DocumentWithUnmappedAndLegacyFields_ReadsTheFile()
    {
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");
        _ = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("legacy");
        var id = ObjectId.GenerateNewId();
        var document = new BsonDocument
        {
            { "_id", id },
            { "length", 5 },
            { "chunkSize", 1024.0 },
            { "uploadDate", new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc) },
            { "md5", "5d41402abc4b2a76b9719d911017c592" },
            { "contentType", "text/plain" },
            {
                "aliases", new BsonArray
                {
                    "a"
                }
            }
        };

        var file = BsonSerializer.Deserialize<GridFSFile<TestMetadata, ObjectId>>(document);

        file.Id.Should().Be(id);
        file.Filename.Should().BeNull();
        file.Length.Should().Be(5);
        file.ChunkSizeBytes.Should().Be(1024);
        file.UploadDateUtc.Should().Be(new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        file.UploadDateUtc.Kind.Should().Be(DateTimeKind.Utc);
        file.Metadata.Should().BeNull();
    }

    [Test]
    public void GetBucket_ChunkClassMapWithOtherElementName_ThrowsInvalidOperationException()
    {
        BsonClassMap.RegisterClassMap<GridFSChunk<Decimal>>(cm =>
        {
            cm.SetIgnoreExtraElements(true);
            cm.MapIdMember(c => c.Id);
            cm.MapMember(c => c.FilesId).SetElementName("files_id");
            cm.MapMember(c => c.N).SetElementName("number");
            cm.MapMember(c => c.Data).SetElementName("data");
        });
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");
        var provider = serviceProvider.GetRequiredService<IGridFSBucketProvider>();

        var act = () => provider.GetBucket<TestMetadata, Decimal>("decimals");

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{typeof(GridFSChunk<Decimal>).FullName}*'N'*'n'*");
    }

    [Test]
    public void GetBucket_ChunkClassMapWithoutIdMember_ThrowsInvalidOperationException()
    {
        BsonClassMap.RegisterClassMap<GridFSChunk<SByte>>(cm =>
        {
            cm.SetIgnoreExtraElements(true);
            cm.MapMember(c => c.Id).SetElementName("_id").SetSerializer(new ObjectIdSerializer());
            cm.MapMember(c => c.FilesId).SetElementName("files_id");
            cm.MapMember(c => c.N).SetElementName("n").SetSerializer(new Int32Serializer());
            cm.MapMember(c => c.Data).SetElementName("data").SetSerializer(new ByteArraySerializer());
        });
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");
        var provider = serviceProvider.GetRequiredService<IGridFSBucketProvider>();

        var act = () => provider.GetBucket<TestMetadata, SByte>("signedbytes");

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{typeof(GridFSChunk<SByte>).FullName}*'Id'*ID member*");
    }

    [Test]
    public void GetBucket_ChunkClassMapWithStringObjectIds_ThrowsInvalidOperationException()
    {
        BsonClassMap.RegisterClassMap<GridFSChunk<UInt16>>(cm =>
        {
            cm.SetIgnoreExtraElements(true);
            cm.MapIdMember(c => c.Id).SetElementName("_id").SetSerializer(new ObjectIdSerializer(BsonType.String));
            cm.MapMember(c => c.FilesId).SetElementName("files_id");
            cm.MapMember(c => c.N).SetElementName("n").SetSerializer(new Int32Serializer());
            cm.MapMember(c => c.Data).SetElementName("data").SetSerializer(new ByteArraySerializer());
        });
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");
        var provider = serviceProvider.GetRequiredService<IGridFSBucketProvider>();

        var act = () => provider.GetBucket<TestMetadata, UInt16>("strings");

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{typeof(GridFSChunk<UInt16>).FullName}*'Id'*'_id'*serializer*");
    }

    [Test]
    public void GetBucket_DefaultFileClassMapAfterOneWithOtherIdSerializer_ThrowsInvalidOperationExceptionNamingTheConflict()
    {
        BsonClassMap.RegisterClassMap<GridFSFile<CustomIdSerializerMetadata, Int16>>(cm =>
        {
            cm.SetIgnoreExtraElements(true);
            cm.MapIdMember(f => f.Id).SetElementName("_id").SetSerializer(new Int16Serializer(BsonType.String));
            MapRemainingMembers(cm);
        });
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");
        var provider = serviceProvider.GetRequiredService<IGridFSBucketProvider>();
        _ = provider.GetBucket<CustomIdSerializerMetadata, Int16>("custom");

        var act = () => provider.GetBucket<DefaultIdSerializerMetadata, Int16>("default");

        act.Should().Throw<InvalidOperationException>()
           .WithMessage($"*{typeof(GridFSFile<DefaultIdSerializerMetadata, Int16>).FullName}*serializes its ID differently*'{typeof(Int16).FullName}'*");
    }

    [Test]
    public void GetBucket_FileClassMapThatKeepsExtraElements_ThrowsInvalidOperationException()
    {
        RegisterFileClassMap<ExtraElementsMetadata>(cm => cm.SetIgnoreExtraElements(false));

        AssertResolutionThrows<ExtraElementsMetadata>("*ignore extra elements*");
    }

    [Test]
    public void GetBucket_FileClassMapWithMetadataAsExtraElements_ThrowsBeforeAnyCommand()
    {
        RegisterFileClassMap<BsonDocument>(cm => cm.SetExtraElementsMember(cm.GetMemberMap(f => f.Metadata)));
        var recorder = new CommandRecorder();
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit", recorder: recorder);
        var provider = serviceProvider.GetRequiredService<IGridFSBucketProvider>();

        var act = () => provider.GetBucket<BsonDocument>("mismatch");

        act.Should().Throw<InvalidOperationException>()
           .WithMessage($"*{typeof(GridFSFile<BsonDocument, ObjectId>).FullName}*'Metadata'*must not capture extra elements*");
        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public void GetBucket_FileClassMapWithIgnoreIfDefault_ThrowsInvalidOperationException()
    {
        RegisterFileClassMap<IgnoreIfDefaultMetadata>(cm => cm.GetMemberMap(f => f.Length).SetIgnoreIfDefault(true));

        AssertResolutionThrows<IgnoreIfDefaultMetadata>("*'Length'*'length'*IgnoreIfDefault*");
    }

    [Test]
    public void GetBucket_FileClassMapWithIdSerializerOfOtherBuckets_ThrowsInvalidOperationException()
    {
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");
        _ = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("objectIds");
        RegisterFileClassMap<StringIdMetadata>(cm => cm.IdMemberMap.SetSerializer(new ObjectIdSerializer(BsonType.String)));

        AssertResolutionThrows<StringIdMetadata>("*'Id'*'_id'*serializer*");
    }

    [Test]
    public void GetBucket_FileClassMapWithOtherElementName_ThrowsInvalidOperationException()
    {
        RegisterFileClassMap<ElementNameMetadata>(cm => cm.GetMemberMap(f => f.Length).SetElementName("size"));

        AssertResolutionThrows<ElementNameMetadata>("*'Length'*'length'*");
    }

    [Test]
    public void GetBucket_FileClassMapWithOtherSerializer_ThrowsInvalidOperationException()
    {
        RegisterFileClassMap<SerializerMetadata>(cm => cm.GetMemberMap(f => f.UploadDateUtc).SetSerializer(new DateTimeSerializer(DateTimeKind.Local)));

        AssertResolutionThrows<SerializerMetadata>("*'UploadDateUtc'*'uploadDate'*serializer*");
    }

    [Test]
    public void GetBucket_FileClassMapWithDateOnlyUploadDate_ThrowsInvalidOperationException()
    {
        RegisterFileClassMap<DateOnlyUploadDateMetadata>(cm => cm.GetMemberMap(f => f.UploadDateUtc).SetSerializer(new DateTimeSerializer(true)));

        AssertResolutionThrows<DateOnlyUploadDateMetadata>("*'UploadDateUtc'*'uploadDate'*serializer*");
    }

    [Test]
    public void GetBucket_FileClassMapWithShouldSerializeMethod_ThrowsInvalidOperationException()
    {
        RegisterFileClassMap<ShouldSerializeMetadata>(cm => cm.GetMemberMap(f => f.Length)
                                                              .SetShouldSerializeMethod(f => ((GridFSFile<ShouldSerializeMetadata, ObjectId>)f).Length != 0));

        AssertResolutionThrows<ShouldSerializeMetadata>("*'Length'*'length'*ShouldSerialize*");
    }

    [Test]
    public void GetBucket_FileClassMapWithFilenameAsObjectId_ThrowsInvalidOperationException()
    {
        RegisterFileClassMap<FilenameSerializerMetadata>(cm => cm.GetMemberMap(f => f.Filename).SetSerializer(new StringSerializer(BsonType.ObjectId)));

        AssertResolutionThrows<FilenameSerializerMetadata>("*'Filename'*'filename'*serializer*");
    }

    [Test]
    public void GetBucket_FileClassMapThatWritesNullFilename_ThrowsInvalidOperationException()
    {
        RegisterFileClassMap<NullFilenameMetadata>(cm => cm.GetMemberMap(f => f.Filename).SetIgnoreIfNull(false));

        AssertResolutionThrows<NullFilenameMetadata>("*'Filename'*IgnoreIfNull*");
    }

    [Test]
    public void GetBucket_FileClassMapWithRequiredFilename_ThrowsInvalidOperationException()
    {
        RegisterFileClassMap<RequiredFilenameMetadata>(cm => cm.GetMemberMap(f => f.Filename).SetIsRequired(true));

        AssertResolutionThrows<RequiredFilenameMetadata>("*'Filename'*IsRequired disabled*");
    }

    [Test]
    public void GetBucket_FileClassMapWithFilenameDefaultValue_ThrowsInvalidOperationException()
    {
        RegisterFileClassMap<FilenameDefaultValueMetadata>(cm => cm.GetMemberMap(f => f.Filename).SetDefaultValue("unnamed"));

        AssertResolutionThrows<FilenameDefaultValueMetadata>("*'Filename'*no default value*");
    }

    [Test]
    public void GetBucket_FileClassMapWithGuidIdWithoutRepresentation_ThrowsInvalidOperationException()
    {
        BsonClassMap.RegisterClassMap<GridFSFile<UnspecifiedGuidIdMetadata, Guid>>(cm =>
        {
            cm.SetIgnoreExtraElements(true);
            cm.MapIdMember(f => f.Id).SetElementName("_id").SetSerializer(new GuidSerializer(GuidRepresentation.Unspecified));
            MapRemainingMembers(cm);
        });

        AssertResolutionThrows<UnspecifiedGuidIdMetadata, Guid>("*'Id'*'_id'*serializer*");
    }

    [Test]
    public void GetBucket_FileClassMapWithConflictingGuidSerializer_LeavesChunksMapUnregistered()
    {
        var result = IsolatedConventionTestProcess.Run(
            $"{typeof(GridFSSerializationSetupTests).FullName}.{nameof(GetBucket_FileClassMapWithConflictingGuidSerializer_IsolatedCase)}");

        result.ExitCode.Should().Be(0, "the isolated case must pass; output:\n{0}\n{1}", result.StandardOutput, result.StandardError);
    }

    [Test]
    [Explicit("Runs in an isolated process through GetBucket_FileClassMapWithConflictingGuidSerializer_LeavesChunksMapUnregistered.")]
    public void GetBucket_FileClassMapWithConflictingGuidSerializer_IsolatedCase()
    {
        var serializer = new GuidSerializer(GuidRepresentation.Standard);
        BsonSerializer.RegisterSerializer(serializer);
        BsonClassMap.RegisterClassMap<GridFSFile<ConflictingGuidIdMetadata, Guid>>(cm =>
        {
            cm.SetIgnoreExtraElements(true);
            cm.MapIdMember(f => f.Id).SetElementName("_id").SetSerializer(new GuidSerializer(GuidRepresentation.CSharpLegacy));
            MapRemainingMembers(cm);
        });

        AssertResolutionThrows<ConflictingGuidIdMetadata, Guid>("*'Id'*'_id'*serializer*");

        BsonClassMap.IsClassMapRegistered(typeof(GridFSChunk<Guid>)).Should().BeFalse();
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, Guid>("matching");
        bucket.BucketName.Should().Be("matching");
        var chunksMap = BsonClassMap.LookupClassMap(typeof(GridFSChunk<Guid>));
        chunksMap.GetMemberMap(nameof(GridFSChunk<Guid>.FilesId)).GetSerializer().Should().BeSameAs(serializer);
    }

    [Test]
    public void GetBucket_FileClassMapThatWritesNullMetadata_ThrowsInvalidOperationException()
    {
        RegisterFileClassMap<NullMetadataMetadata>(cm => cm.GetMemberMap(f => f.Metadata).SetIgnoreIfNull(false));

        AssertResolutionThrows<NullMetadataMetadata>("*'Metadata'*IgnoreIfNull*");
    }

    [Test]
    public void GetBucket_FileClassMapWithoutIdMember_ThrowsInvalidOperationException()
    {
        BsonClassMap.RegisterClassMap<GridFSFile<MissingIdMetadata, ObjectId>>(cm =>
        {
            cm.SetIgnoreExtraElements(true);
            cm.MapMember(f => f.Id).SetElementName("_id");
            MapRemainingMembers(cm);
        });

        AssertResolutionThrows<MissingIdMetadata>("*'Id'*ID member*");
    }

    [Test]
    public void GetBucket_MatchingFileClassMap_IsAccepted()
    {
        RegisterFileClassMap<MatchingMetadata>(_ => { });
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");
        var provider = serviceProvider.GetRequiredService<IGridFSBucketProvider>();

        var act = () => provider.GetBucket<MatchingMetadata>("matching");

        act.Should().NotThrow();
    }

    [Test]
    public void GetBucket_RegisteredBucketWithMismatchingClassMap_ThrowsOnInjection()
    {
        RegisterFileClassMap<InjectedMismatchMetadata>(cm => cm.GetMemberMap(f => f.ChunkSizeBytes).SetElementName("chunk_size"));
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit",
                                                              gridFS => gridFS.WithBucket<InjectedMismatchMetadata>("injected"));

        serviceProvider.Invoking(ResolveBucket<InjectedMismatchMetadata>)
                       .Should().Throw<InvalidOperationException>().WithMessage("*'ChunkSizeBytes'*'chunkSize'*");
    }

    [Test]
    public void Serialize_EmptyFileWithoutMetadataAndFilename_WritesTheSpecificationElements()
    {
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");
        _ = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("empty");
        var file = new GridFSFile<TestMetadata, ObjectId>
        {
            Id = ObjectId.Empty,
            UploadDateUtc = new DateTime(2024, 1, 2, 3, 4, 5, 6, DateTimeKind.Utc)
        };

        var document = file.ToBsonDocument();

        ((Object)document).Should().Be(new BsonDocument
        {
            { "_id", ObjectId.Empty },
            { "length", 0L },
            { "chunkSize", 0 },
            { "uploadDate", new DateTime(2024, 1, 2, 3, 4, 5, 6, DateTimeKind.Utc) }
        });
    }

    [Test]
    public void Serialize_WithRenamingAndIgnoreIfDefaultConventions_KeepsTheWireFormat()
    {
        // The inner case registers a convention pack for every type, so it runs in its own process.
        var result = IsolatedConventionTestProcess.Run(
            $"{typeof(GridFSSerializationSetupTests).FullName}.{nameof(Serialize_WithRenamingAndIgnoreIfDefaultConventions_IsolatedCase)}");

        result.ExitCode.Should().Be(0, "the isolated case must pass; output:\n{0}\n{1}", result.StandardOutput, result.StandardError);
    }

    [Test]
    [Explicit("Runs in an isolated process through Serialize_WithRenamingAndIgnoreIfDefaultConventions_KeepsTheWireFormat.")]
    public void Serialize_WithRenamingAndIgnoreIfDefaultConventions_IsolatedCase()
    {
        ConventionRegistry.Register("isolated-renaming",
                                    new ConventionPack
                                    {
                                        new UpperCaseElementNameConvention(),
                                        new IgnoreIfDefaultConvention(true)
                                    },
                                    _ => true);
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");
        _ = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("conventions");
        var file = new GridFSFile<TestMetadata, ObjectId>
        {
            Id = ObjectId.Empty,
            Filename = "empty.txt",
            Metadata = new TestMetadata
            {
                Customer = "c"
            }
        };

        var document = file.ToBsonDocument();
        var extraFields = new BsonDocument(document)
        {
            { "md5", "x" },
            { "contentType", "text/plain" }
        };
        var read = BsonSerializer.Deserialize<GridFSFile<TestMetadata, ObjectId>>(extraFields);
        var filter = Builders<GridFSFile<TestMetadata, ObjectId>>.Filter.Eq(f => f.Metadata!.Customer, "c")
                                                                 .Render(new RenderArgs<GridFSFile<TestMetadata, ObjectId>>(
                                                                             BsonSerializer.LookupSerializer<GridFSFile<TestMetadata, ObjectId>>(),
                                                                             BsonSerializer.SerializerRegistry));

        document.Names.Should().Equal("_id", "filename", "length", "chunkSize", "uploadDate", "metadata");
        document["length"].Should().Be(new BsonInt64(0));
        document["chunkSize"].Should().Be(new BsonInt32(0));
        document["metadata"].AsBsonDocument.Names.Should().Equal("CUSTOMER");
        read.Metadata!.Customer.Should().Be("c");
        read.Filename.Should().Be("empty.txt");
        filter.Should().BeEquivalentTo(new BsonDocument("metadata.CUSTOMER", "c"));
    }

    private static void AssertResolutionThrows<TMetadata>(String messagePattern)
        where TMetadata : class
        => AssertResolutionThrows<TMetadata, ObjectId>(messagePattern);

    private static void AssertResolutionThrows<TMetadata, TFileId>(String messagePattern)
        where TMetadata : class
        where TFileId : notnull
    {
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");
        var provider = serviceProvider.GetRequiredService<IGridFSBucketProvider>();

        var act = () => provider.GetBucket<TMetadata, TFileId>("mismatch");

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{typeof(GridFSFile<TMetadata, TFileId>).FullName}*").And.Message.Should().Match(messagePattern);
    }

    private static IGridFSBucket<TMetadata> ResolveBucket<TMetadata>(IServiceProvider serviceProvider)
        where TMetadata : class
        => serviceProvider.GetRequiredService<IGridFSBucket<TMetadata>>();

    private static void MapRemainingMembers<TMetadata, TFileId>(BsonClassMap<GridFSFile<TMetadata, TFileId>> cm)
        where TMetadata : class
        where TFileId : notnull
    {
        cm.MapMember(f => f.Filename).SetElementName("filename").SetIgnoreIfNull(true);
        cm.MapMember(f => f.Length).SetElementName("length").SetSerializer(new Int64Serializer());
        cm.MapMember(f => f.ChunkSizeBytes).SetElementName("chunkSize").SetSerializer(new Int32Serializer());
        cm.MapMember(f => f.UploadDateUtc).SetElementName("uploadDate").SetSerializer(new DateTimeSerializer(DateTimeKind.Utc));
        cm.MapMember(f => f.Metadata).SetElementName("metadata").SetIgnoreIfNull(true);
    }

    private static void RegisterFileClassMap<TMetadata>(Action<BsonClassMap<GridFSFile<TMetadata, ObjectId>>> change)
        where TMetadata : class
        => BsonClassMap.RegisterClassMap<GridFSFile<TMetadata, ObjectId>>(cm =>
        {
            cm.SetIgnoreExtraElements(true);
            cm.MapIdMember(f => f.Id).SetElementName("_id");
            MapRemainingMembers(cm);
            change.Invoke(cm);
        });
}

public sealed class ConflictingGuidIdMetadata;

public sealed class CustomIdSerializerMetadata;

public sealed class DateOnlyUploadDateMetadata;

public sealed class DefaultIdSerializerMetadata;

public sealed class ElementNameMetadata;

public sealed class ExtraElementsMetadata;

public sealed class FilenameDefaultValueMetadata;

public sealed class FilenameSerializerMetadata;

public sealed class IgnoreIfDefaultMetadata;

public sealed class InjectedMismatchMetadata;

public sealed class MatchingMetadata;

public sealed class MissingIdMetadata;

public sealed class NullFilenameMetadata;

public sealed class NullMetadataMetadata;

public sealed class RequiredFilenameMetadata;

public sealed class SerializerMetadata;

public sealed class ShouldSerializeMetadata;

public sealed class StringIdMetadata;

public sealed class UnspecifiedGuidIdMetadata;

/// <summary>
/// Renames every member to its upper-case name, so tests can tell the application's element names from GridFS's.
/// </summary>
public sealed class UpperCaseElementNameConvention : ConventionBase, IMemberMapConvention
{
    public void Apply(BsonMemberMap memberMap) => memberMap.SetElementName(memberMap.MemberName.ToUpperInvariant());
}
