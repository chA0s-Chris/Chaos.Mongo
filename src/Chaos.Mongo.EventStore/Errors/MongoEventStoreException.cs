// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Errors;

/// <summary>
/// Base exception for event store errors.
/// </summary>
/// <remarks>
/// When a stream causes an append or a rebuild of its derived data to fail, the event store sets
/// <see cref="AggregateType"/> and <see cref="AggregateId"/> on the exception before it reaches the caller. This
/// includes a <see cref="MongoEventValidationException"/> thrown by <see cref="Event{TAggregate}.Execute"/>, which must
/// therefore throw a new instance each time.
/// </remarks>
public class MongoEventStoreException : Exception
{
    private Guid? _aggregateId;
    private Type? _aggregateType;

    /// <summary>
    /// Initializes a new instance of the <see cref="MongoEventStoreException"/> class.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The optional inner exception.</param>
    public MongoEventStoreException(String message, Exception? innerException = null)
        : base(message, innerException) { }

    /// <summary>
    /// Gets the identifier of the aggregate whose stream caused the append or rebuild to fail.
    /// </summary>
    /// <value>
    /// <c>null</c> for a <see cref="MongoConcurrencyIndexMissingException"/>, which concerns a store rather than a
    /// stream, for errors raised outside an append or rebuild, for example while reading or verifying events, and for
    /// exceptions thrown by an <c>onBeforeCommit</c> callback that does not set it. The latter includes errors that
    /// occur while a personal data erasure changes the stored events.
    /// </value>
    public Guid? AggregateId
    {
        get => _aggregateId;
        init => _aggregateId = value;
    }

    /// <summary>
    /// Gets the type of the aggregate whose stream or store caused the append or rebuild to fail.
    /// </summary>
    /// <value>
    /// <c>null</c> for errors raised outside an append or rebuild, for example while reading or verifying events, and
    /// for exceptions thrown by an <c>onBeforeCommit</c> callback that does not set it. The latter includes errors that
    /// occur while a personal data erasure changes the stored events.
    /// </value>
    public Type? AggregateType
    {
        get => _aggregateType;
        init => _aggregateType = value;
    }

    /// <summary>
    /// Records the stream that caused the error on an exception that was already created.
    /// </summary>
    internal void SetStream(Type aggregateType, Guid? aggregateId)
    {
        _aggregateType = aggregateType;
        _aggregateId = aggregateId;
    }
}
