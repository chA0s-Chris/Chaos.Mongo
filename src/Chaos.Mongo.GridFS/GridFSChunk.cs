// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using MongoDB.Bson;

/// <summary>
/// A chunks document of a GridFS bucket: one piece of a file's content.
/// </summary>
/// <typeparam name="TFileId">The type of the file's ID.</typeparam>
internal sealed class GridFSChunk<TFileId>
    where TFileId : notnull
{
    public Byte[] Data { get; init; } = [];

    public TFileId FilesId { get; init; } = default!;

    public ObjectId Id { get; init; }

    public Int32 N { get; init; }
}
