// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Errors;

/// <summary>
/// Thrown when MongoDB rejects an append's request to verify or create the unique <c>(AggregateId, Version)</c>
/// index because the connection lacks <c>createIndex</c> permission or the server reports
/// <c>IndexOptionsConflict</c> or <c>IndexKeySpecsConflict</c>. An equivalent index under another name can cause
/// a conflict. Appends rely on the unique index to protect concurrent writes.
/// </summary>
public sealed class MongoConcurrencyIndexMissingException : MongoEventStoreException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MongoConcurrencyIndexMissingException"/> class.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The optional inner exception.</param>
    public MongoConcurrencyIndexMissingException(String message, Exception? innerException = null)
        : base(message, innerException) { }
}
