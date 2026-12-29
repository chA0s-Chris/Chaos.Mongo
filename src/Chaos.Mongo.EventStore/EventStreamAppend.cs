// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using Chaos.Mongo.EventStore.Errors;
using MongoDB.Driver;

/// <summary>
/// The append of one batch of events to one stream, split into the steps that the
/// <see cref="EventStreamAppendEngine"/> coordinates across streams. The steps run in the order
/// <see cref="Validate"/> once, then <see cref="AssignPositionsAsync"/>, <see cref="ExecuteAsync"/>,
/// <see cref="PrepareWritesAsync"/> and <see cref="PersistAsync"/> once per attempt.
/// </summary>
internal abstract class EventStreamAppend
{
    /// <summary>
    /// Gets or sets a callback invoked after the read model was read and before the transaction starts, which lets
    /// tests commit a rebuild deterministically at that point.
    /// </summary>
    public Func<CancellationToken, Task>? AfterReadModelRead { get; set; }

    /// <summary>
    /// Gets or sets a callback invoked between reading the stream head and reading the read model, which
    /// lets tests commit a competing event deterministically at that point.
    /// </summary>
    public Func<CancellationToken, Task>? AfterStreamHeadRead { get; set; }

    /// <summary>
    /// Gets the aggregate with the events of the current attempt applied.
    /// </summary>
    public abstract IAggregate Aggregate { get; }

    /// <summary>
    /// Gets the identifier of the aggregate the stream belongs to.
    /// </summary>
    public abstract Guid AggregateId { get; }

    /// <summary>
    /// Gets the type of the aggregate the stream belongs to.
    /// </summary>
    public abstract Type AggregateType { get; }

    /// <summary>
    /// Gets or sets the name of the caller's parameter that supplied the events, for argument exceptions.
    /// </summary>
    public String EventsParameterName { get; set; } = "events";

    /// <summary>
    /// Gets how often the store allows an append to be retried after a conflict.
    /// </summary>
    public abstract Int32 MaxAppendRetries { get; }

    /// <summary>
    /// Gets a value indicating whether the event store assigns the versions of the batch. Known after
    /// <see cref="Validate"/>.
    /// </summary>
    public Boolean StoreAssigned { get; protected set; }

    /// <summary>
    /// Reads the stream head, assigns or validates the versions of the batch, and checks its event IDs against the
    /// stored events where a retry cannot be detected by position.
    /// </summary>
    public abstract Task AssignPositionsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Loads the read model, checks the expected revision and applies the events in memory.
    /// </summary>
    /// <returns>
    /// The conflict when another writer committed to the stream after its head was read; otherwise <c>null</c>.
    /// </returns>
    public abstract Task<MongoConcurrencyException?> ExecuteAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Writes the prepared changes through the session. Repeatable when the driver retries the transaction.
    /// </summary>
    /// <exception cref="DuplicateEventKeyException">
    /// Thrown when an event insert violates the unique index on the event ID or the stream position.
    /// </exception>
    /// <exception cref="ReadModelReplacedException">
    /// Thrown when the read model was rebuilt or removed after this attempt loaded it.
    /// </exception>
    public abstract Task PersistAsync(IClientSessionHandle session, CancellationToken cancellationToken);

    /// <summary>
    /// Verifies what the store requires of the server and serializes the events, before the transaction starts.
    /// </summary>
    public abstract Task PrepareWritesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Leaves failed store-assigned events reusable: a retry with the same instances must assign versions again.
    /// Explicit versions stay as the caller set them.
    /// </summary>
    public abstract void ResetVersions();

    /// <summary>
    /// Checks the batch without accessing the database, and fills in the event members the store owns.
    /// </summary>
    /// <param name="now">The creation time of events that carry none, and of a new aggregate.</param>
    public abstract void Validate(DateTime now);
}
