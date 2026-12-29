// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using MongoDB.Bson;

/// <summary>
/// The identity of a stored checkpoint document, read without its state.
/// </summary>
/// <param name="Id">
/// The identifier exactly as stored. Several documents can record the same version when the fields of their identifiers
/// are in different orders, and only the stored identifier selects one of them.
/// </param>
/// <param name="Version">The version the checkpoint was created at.</param>
/// <param name="CreatedUtc">The creation time in its state, or <c>null</c> when it cannot be read.</param>
internal sealed record StoredCheckpoint(BsonDocument Id, Int64 Version, DateTime? CreatedUtc);
