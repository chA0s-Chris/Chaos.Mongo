// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using Chaos.Mongo.EventStore.Errors;
using MongoDB.Driver;

/// <summary>
/// Appends to a list of streams in one transaction. A conflict in one stream rolls back and retries all of them, so
/// every attempt executes the events of all streams against fresh state.
/// </summary>
internal sealed class EventStreamAppendEngine
{
    private readonly IMongoHelper _mongoHelper;

    public EventStreamAppendEngine(IMongoHelper mongoHelper)
    {
        ArgumentNullException.ThrowIfNull(mongoHelper);
        _mongoHelper = mongoHelper;
    }

    /// <summary>
    /// Appends the events of all streams, or of none.
    /// </summary>
    /// <param name="streams">The streams to append to; at least one, and each stream only once.</param>
    /// <param name="onBeforeCommit">
    /// An optional callback invoked within the transaction after the writes of all streams, once per attempt.
    /// </param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public async Task AppendAsync(
        IReadOnlyList<EventStreamAppend> streams,
        Func<IClientSessionHandle, IMongoHelper, CancellationToken, Task>? onBeforeCommit,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        foreach (var stream in streams)
        {
            stream.Validate(now);
        }

        // Only store-assigned positions can be retried: explicit positions were chosen by the caller
        // against state that a concurrent commit has superseded.
        var canRetry = streams.All(s => s.StoreAssigned);
        var maxRetries = streams.Min(s => s.MaxAppendRetries);

        try
        {
            for (var retry = 0;; retry++)
            {
                var conflict = await AppendOnceAsync(streams, onBeforeCommit, cancellationToken);
                if (conflict is null)
                {
                    return;
                }

                if (!canRetry)
                {
                    throw conflict.Exception;
                }

                if (retry >= maxRetries)
                {
                    throw WithStream(conflict.Stream, new MongoConcurrencyException(
                                         $"A concurrency conflict occurred — the append to aggregate '{conflict.Stream.AggregateId}' still conflicted with concurrent " +
                                         $"writers after {maxRetries} retries (MaxAppendRetries).",
                                         conflict.Exception));
                }
            }
        }
        catch
        {
            foreach (var stream in streams)
            {
                stream.ResetVersions();
            }

            throw;
        }
    }

    /// <summary>
    /// Runs one step of a stream and attributes the event store errors it throws to that stream.
    /// </summary>
    private static async Task RunStepAsync(EventStreamAppend stream, Func<Task> step)
    {
        try
        {
            await step.Invoke();
        }
        catch (MongoEventStoreException ex)
        {
            WithStream(stream, ex);
            throw;
        }
    }

    /// <summary>
    /// Records on the exception which stream caused it. A missing concurrency index concerns the whole store, so
    /// that exception names only the aggregate type.
    /// </summary>
    private static TException WithStream<TException>(EventStreamAppend stream, TException exception)
        where TException : MongoEventStoreException
    {
        exception.SetStream(stream.AggregateType, exception is MongoConcurrencyIndexMissingException ? null : stream.AggregateId);
        return exception;
    }

    /// <summary>
    /// Makes one attempt to append to all streams. Returns a conflict instead of throwing it when another writer
    /// committed to a stream after it was read, so store-assigned appends can retry against fresh state.
    /// </summary>
    private async Task<Conflict?> AppendOnceAsync(
        IReadOnlyList<EventStreamAppend> streams,
        Func<IClientSessionHandle, IMongoHelper, CancellationToken, Task>? onBeforeCommit,
        CancellationToken cancellationToken)
    {
        // 1. Read the stream heads and check the event IDs of every stream before the revision of any stream is
        // checked, so a retried batch is reported as a duplicate even when an earlier stream has moved on.
        foreach (var stream in streams)
        {
            await RunStepAsync(stream, () => stream.AssignPositionsAsync(cancellationToken));
        }

        // 2. Apply the events in memory (may throw MongoEventValidationException)
        foreach (var stream in streams)
        {
            MongoConcurrencyException? conflict = null;
            await RunStepAsync(stream, async () => conflict = await stream.ExecuteAsync(cancellationToken));
            if (conflict is not null)
            {
                return new Conflict(stream, WithStream(stream, conflict));
            }
        }

        // 3. Everything that cannot run inside the transaction, or need not
        foreach (var stream in streams)
        {
            await RunStepAsync(stream, () => stream.PrepareWritesAsync(cancellationToken));
        }

        // 4. Persist the changes of all streams inside one transaction
        try
        {
            await _mongoHelper.ExecuteInTransactionAsync(
                async (helper, session, ct) =>
                {
                    foreach (var stream in streams)
                    {
                        await RunStepAsync(stream, () => stream.PersistAsync(session, ct));
                    }

                    // Invoke the user callback for additional transactional operations
                    if (onBeforeCommit is not null)
                    {
                        await onBeforeCommit.Invoke(session, helper, ct);
                    }
                },
                cancellationToken: cancellationToken);

            return null;
        }
        catch (ReadModelReplacedException ex)
        {
            return new Conflict(ex.Stream,
                                WithStream(ex.Stream, new MongoConcurrencyException(
                                               "A concurrency conflict occurred — the read model of this aggregate was rebuilt or removed after it was loaded.",
                                               ex)));
        }
        catch (DuplicateEventKeyException ex)
        {
            if (ex.IsConcurrencyIndex)
            {
                return new Conflict(ex.Stream,
                                    WithStream(ex.Stream, new MongoConcurrencyException(
                                                   "A concurrency conflict occurred — another process inserted an event for this aggregate version.",
                                                   ex.InnerException)));
            }

            throw WithStream(ex.Stream, new MongoDuplicateEventException(
                                 "An event with the same ID already exists (idempotency conflict).", ex.InnerException));
        }
    }

    /// <summary>
    /// The conflict that prevented an attempt from committing, and the stream it occurred in.
    /// </summary>
    private sealed record Conflict(EventStreamAppend Stream, MongoConcurrencyException Exception);
}
