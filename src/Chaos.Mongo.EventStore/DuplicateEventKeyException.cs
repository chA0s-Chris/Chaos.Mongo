// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using MongoDB.Driver;

/// <summary>
/// Signals a duplicate-key error raised specifically by the events-collection insert of one stream, from inside the
/// transaction delegate to the <see cref="EventStreamAppendEngine"/>. Never exposed to callers: the read-model upsert,
/// checkpoint insert, and <c>onBeforeCommit</c> callback never throw this type, so their own duplicate-key errors are
/// never caught by the engine.
/// </summary>
internal sealed class DuplicateEventKeyException : MongoException
{
    public DuplicateEventKeyException(EventStreamAppend stream, Boolean isConcurrencyIndex, MongoException innerException)
        : base(innerException.Message, innerException)
    {
        Stream = stream;
        IsConcurrencyIndex = isConcurrencyIndex;
    }

    public Boolean IsConcurrencyIndex { get; }

    public EventStreamAppend Stream { get; }
}
