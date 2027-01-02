// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using MongoDB.Driver;

/// <summary>
/// Appends to several event streams in one transaction. It resolves the options of each event store itself and does not
/// call <see cref="IEventStore{TAggregate}"/>.
/// </summary>
internal sealed class MultiEventStreamAppender : IMultiEventStreamAppender
{
    private readonly EventStreamAppendEngine _engine;
    private readonly IMongoHelper _mongoHelper;
    private readonly IServiceProvider _serviceProvider;

    public MultiEventStreamAppender(IMongoHelper mongoHelper, IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(mongoHelper);
        ArgumentNullException.ThrowIfNull(serviceProvider);
        _mongoHelper = mongoHelper;
        _serviceProvider = serviceProvider;
        _engine = new EventStreamAppendEngine(mongoHelper);
    }

    /// <summary>
    /// Gets or sets a callback invoked for every stream between reading its head and reading the read models, which
    /// lets tests commit a competing event deterministically at that point.
    /// </summary>
    internal Func<EventStreamAppend, CancellationToken, Task>? AfterStreamHeadRead { get; set; }

    private List<EventStreamAppend> CreateStreams(MultiEventStreamAppendBatch batch)
    {
        if (batch.Entries.Count == 0)
        {
            throw new ArgumentException("The batch must contain at least one event stream.", nameof(batch));
        }

        var identities = new HashSet<(Type AggregateType, Guid AggregateId)>();
        var streams = new List<EventStreamAppend>(batch.Entries.Count);
        foreach (var entry in batch.Entries)
        {
            if (!identities.Add((entry.AggregateType, entry.AggregateId)))
            {
                throw new ArgumentException(
                    $"The stream of aggregate '{entry.AggregateId}' of type '{entry.AggregateType}' was added more than once. " +
                    "Add all of its events together.",
                    nameof(batch));
            }

            var stream = entry.CreateAppend(_mongoHelper, _serviceProvider);
            stream.EventsParameterName = nameof(batch);

            // Read on every attempt, so a test can replace or remove the callback between attempts.
            stream.AfterStreamHeadRead = ct => AfterStreamHeadRead?.Invoke(stream, ct) ?? Task.CompletedTask;
            streams.Add(stream);
        }

        return streams;
    }

    /// <inheritdoc/>
    public async Task<MultiEventStreamAppendResult> AppendAsync(
        MultiEventStreamAppendBatch batch,
        Func<IClientSessionHandle, MultiEventStreamAppendResult, IMongoHelper, CancellationToken, Task>? onBeforeCommit = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var streams = CreateStreams(batch);

        await _engine.AppendAsync(
            streams,
            onBeforeCommit is null ? null : (session, helper, ct) => onBeforeCommit.Invoke(session, MultiEventStreamAppendResult.Create(streams), helper, ct),
            cancellationToken);

        return MultiEventStreamAppendResult.Create(streams);
    }
}
