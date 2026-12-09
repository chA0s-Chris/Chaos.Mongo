// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using MongoDB.Driver;

/// <summary>
/// The settings of one GridFS bucket, registered or not.
/// </summary>
internal sealed class GridFSBucketOptions
{
    /// <summary>
    /// Gets the bucket's own automatic index creation setting, or <c>null</c> to follow the global setting.
    /// </summary>
    public Boolean? AutomaticIndexCreation { get; init; }

    public required String BucketName { get; init; }

    public Int32 ChunkSizeBytes { get; init; } = GridFSWireFormat.DefaultChunkSizeBytes;

    /// <summary>
    /// Gets whether the bucket was registered with <c>WithBucket</c>, which makes the lazy index check create missing
    /// indexes even when the bucket already holds files.
    /// </summary>
    public Boolean IsRegistered { get; init; }

    public ReadConcern? ReadConcern { get; init; }

    public ReadPreference? ReadPreference { get; init; }

    public WriteConcern? WriteConcern { get; init; }

    /// <summary>
    /// Creates the settings of both collections. Settings that are not configured are left unset, so they default to
    /// the database's.
    /// </summary>
    public MongoCollectionSettings CreateCollectionSettings()
    {
        var settings = new MongoCollectionSettings();
        if (ReadConcern is not null)
            settings.ReadConcern = ReadConcern;

        if (ReadPreference is not null)
            settings.ReadPreference = ReadPreference;

        if (WriteConcern is not null)
            settings.WriteConcern = WriteConcern;

        return settings;
    }
}
