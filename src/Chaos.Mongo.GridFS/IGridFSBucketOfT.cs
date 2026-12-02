// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using MongoDB.Bson;

/// <summary>
/// A GridFS bucket whose files have <see cref="ObjectId"/> IDs.
/// </summary>
/// <typeparam name="TMetadata">The type of the files' metadata.</typeparam>
public interface IGridFSBucket<TMetadata> : IGridFSBucket<TMetadata, ObjectId>
    where TMetadata : class;
