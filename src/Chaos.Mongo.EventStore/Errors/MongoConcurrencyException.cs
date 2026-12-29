// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Errors;

/// <summary>
/// Thrown when an event-store operation encounters an optimistic-concurrency conflict, including a duplicate key on the
/// <c>AggregateId_with_Version_Unique</c> compound index on <c>(AggregateId, Version)</c>, an <c>expectedRevision</c>
/// mismatch, a stale explicit event version, a concurrent state change between reading the stream and read model, a
/// read model that was rebuilt or removed during an append, exhausted store-assigned append retries, or concurrent
/// retroactive integrity sealing or personal-data erasure.
/// </summary>
public sealed class MongoConcurrencyException : MongoEventStoreException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MongoConcurrencyException"/> class.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The optional inner exception.</param>
    public MongoConcurrencyException(String message, Exception? innerException = null)
        : base(message, innerException) { }
}
