// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using Chaos.Mongo.EventStore.Errors;
using Chaos.Mongo.EventStore.Integrity;
using MongoDB.Bson;
using MongoDB.Driver;

/// <summary>
/// The append of one batch of events to one stream of <typeparamref name="TAggregate"/>.
/// </summary>
/// <typeparam name="TAggregate">The aggregate type.</typeparam>
internal sealed class EventStreamAppend<TAggregate> : EventStreamAppend
    where TAggregate : class, IAggregate, new()
{
    private readonly List<Event<TAggregate>> _events;
    private readonly Int64? _expectedRevision;
    private readonly IMongoHelper _mongoHelper;
    private readonly MongoEventStoreOptions<TAggregate> _options;
    private readonly EventStreamSealer<TAggregate> _sealer;
    private TAggregate? _aggregate;
    private CheckpointDocument<TAggregate>? _checkpoint;
    private List<BsonDocument>? _eventDocuments;
    private StreamHead _head;
    private DateTime _now;
    private BsonValue _rebuildId = BsonNull.Value;
    private Boolean _stateChanged;

    public EventStreamAppend(
        IMongoHelper mongoHelper,
        MongoEventStoreOptions<TAggregate> options,
        EventStreamSealer<TAggregate> sealer,
        Guid aggregateId,
        List<Event<TAggregate>> events,
        Int64? expectedRevision)
    {
        _mongoHelper = mongoHelper;
        _options = options;
        _sealer = sealer;
        AggregateId = aggregateId;
        _events = events;
        _expectedRevision = expectedRevision;
    }

    /// <inheritdoc/>
    public override TAggregate Aggregate
        => _aggregate ?? throw new InvalidOperationException("The events of this append have not been executed yet.");

    public override Guid AggregateId { get; }

    public override Type AggregateType => typeof(TAggregate);

    public override Int32 MaxAppendRetries => _options.MaxAppendRetries;

    /// <summary>
    /// Gets a value indicating whether a rebuild can replace the read model while this attempt runs. The first append
    /// to a stream creates the read model, and there is nothing to rebuild before it commits.
    /// </summary>
    private Boolean DetectsRebuild => _head.Version > 0 && RebuildMarker<TAggregate>.IsSupported;

    /// <inheritdoc/>
    public override async Task AssignPositionsAsync(CancellationToken cancellationToken)
    {
        // Reading the head before the read model guarantees that the read model is never older than the head
        // it is checked against.
        _head = await StreamHead.ReadAsync(GetEventsCollection(), AggregateId, cancellationToken);
        if (StoreAssigned)
        {
            for (var index = 0; index < _events.Count; index++)
            {
                _events[index].Version = _head.Version + 1 + index;
            }
        }
        else
        {
            await ValidatePositionsAsync(cancellationToken);
        }

        if (AfterStreamHeadRead is not null)
        {
            await AfterStreamHeadRead.Invoke(cancellationToken);
        }

        // A store-assigned append always gets a fresh position, so a retry can never be detected by position
        // alone the way a stale explicit version is. Its IDs must be checked directly, on every attempt.
        if (StoreAssigned && await AnyEventAlreadyStoredAsync(cancellationToken))
        {
            throw new MongoDuplicateEventException(
                "An event with the same ID already exists (idempotency conflict).");
        }
    }

    /// <inheritdoc/>
    public override async Task<MongoConcurrencyException?> ExecuteAsync(CancellationToken cancellationToken)
    {
        var aggregate = await LoadAggregateAsync(cancellationToken);
        if (AfterReadModelRead is not null)
        {
            await AfterReadModelRead.Invoke(cancellationToken);
        }

        if (aggregate.Revision != _head.Revision)
        {
            return new MongoConcurrencyException(
                $"A concurrency conflict occurred — the read model of aggregate '{AggregateId}' is at revision " +
                $"{aggregate.Revision}, but its stream was read at revision {_head.Revision}.");
        }

        if (_expectedRevision is { } expected && expected != aggregate.Revision)
        {
            throw new MongoConcurrencyException(
                $"A concurrency conflict occurred — expected aggregate '{AggregateId}' at revision {expected}, " +
                $"but it is at revision {aggregate.Revision}.");
        }

        // Integrity data of an earlier attempt must not enter the hashed document of this one.
        foreach (var @event in _events)
        {
            @event.Integrity = null;
        }

        var previousRevision = aggregate.Revision;
        ApplyEvents(_events, aggregate);
        _aggregate = aggregate;
        _stateChanged = aggregate.Revision > previousRevision;

        // A checkpoint is due whenever the batch crosses a multiple of the interval, even when it
        // skips over the exact multiple. Batches without state-changing events never cross one.
        _checkpoint = _options.CheckpointsEnabled &&
                      (aggregate.Revision / _options.CheckpointInterval) > (previousRevision / _options.CheckpointInterval)
            ? new CheckpointDocument<TAggregate>
            {
                Id = new CheckpointId(AggregateId, aggregate.Version),
                Revision = aggregate.Revision,
                State = aggregate
            }
            : null;

        return null;
    }

    /// <inheritdoc/>
    public override async Task PersistAsync(IClientSessionHandle session, CancellationToken cancellationToken)
    {
        var eventsCollection = GetEventsCollection();
        var readModelCollection = GetReadModelCollection();
        var documents = _options.IntegrityProtectionEnabled && _eventDocuments is not null
            ? await SealEventDocumentsAsync(session, _eventDocuments, cancellationToken)
            : _eventDocuments;

        // The checkpoint records the chain hash of the event at its version, a state-changing event of this
        // batch, so it can be validated against the stream later.
        if (_checkpoint is not null && _options.IntegrityProtectionEnabled)
        {
            _checkpoint.ChainHash = _events.First(e => e.Version == _checkpoint.Id.Version).Integrity?.Hash;
        }

        // Documents always exist when the bulk write is enabled; the null check only proves it.
        if (_options.BulkWriteOptimizationEnabled && documents is not null)
        {
            var models = new List<BulkWriteModel>(documents.Count + (_stateChanged ? 1 : 0) + (_checkpoint is null ? 0 : 1));

            foreach (var document in documents)
            {
                models.Add(new BulkWriteInsertOneModel<BsonDocument>(
                               eventsCollection.CollectionNamespace,
                               document));
            }

            if (_stateChanged)
            {
                models.Add(new BulkWriteReplaceOneModel<BsonDocument>(
                               readModelCollection.CollectionNamespace,
                               RenderFilter(readModelCollection, CreateReadModelFilter()),
                               Aggregate.ToBsonDocument(),
                               null,
                               null,
                               !DetectsRebuild));
            }

            if (_checkpoint is not null)
            {
                models.Add(new BulkWriteInsertOneModel<BsonDocument>(
                               GetCheckpointCollection().CollectionNamespace,
                               _checkpoint.ToBsonDocument()));
            }

            // The event documents occupy the first entries of models (added above, before the read-model
            // and checkpoint entries), so a write error at one of those indexes is the only one that can
            // be an events-collection conflict; a read-model or checkpoint duplicate key is never one.
            ClientBulkWriteResult result;
            try
            {
                result = await _mongoHelper.Client.BulkWriteAsync(
                    session,
                    models,
                    new ClientBulkWriteOptions
                    {
                        IsOrdered = true
                    },
                    cancellationToken);
            }
            catch (ClientBulkWriteException ex) when (IsDuplicateKeyException(ex))
            {
                var writeError = GetIndexedWriteErrors(ex)
                                 .Where(e => e.Index < documents.Count)
                                 .Select(e => e.Error)
                                 .FirstOrDefault();
                if (writeError is not null && ClassifyDuplicateKey(writeError, ex) is { } conflict)
                {
                    throw conflict;
                }

                throw;
            }

            // The replacement of the read model is the only write of the batch that matches a document.
            if (_stateChanged && DetectsRebuild && result.MatchedCount == 0)
            {
                throw new ReadModelReplacedException(this);
            }
        }
        else
        {
            // Insert events. Only this call can ever report an events-collection duplicate key;
            // the read-model upsert, checkpoint insert, and onBeforeCommit callback are never
            // classified, so their own duplicate-key errors always propagate unchanged.
            try
            {
                if (documents is null)
                {
                    await eventsCollection.InsertManyAsync(session, _events, cancellationToken: cancellationToken);
                }
                else
                {
                    await GetEventDocumentsCollection().InsertManyAsync(session, documents, cancellationToken: cancellationToken);
                }
            }
            catch (MongoException ex) when (IsDuplicateKeyException(ex))
            {
                var writeError = GetIndexedWriteErrors(ex).Select(e => e.Error).FirstOrDefault();
                if (writeError is not null && ClassifyDuplicateKey(writeError, ex) is { } conflict)
                {
                    throw conflict;
                }

                throw;
            }

            // Write read model; observational events leave it untouched
            if (_stateChanged)
            {
                var result = await readModelCollection.ReplaceOneAsync(
                    session,
                    CreateReadModelFilter(),
                    Aggregate,
                    new ReplaceOptions
                    {
                        IsUpsert = !DetectsRebuild
                    },
                    cancellationToken);
                if (DetectsRebuild && result.MatchedCount == 0)
                {
                    throw new ReadModelReplacedException(this);
                }
            }

            // Create checkpoint if needed
            if (_checkpoint is not null)
            {
                var checkpointCollection = GetCheckpointCollection();
                await checkpointCollection.InsertOneAsync(session, _checkpoint, cancellationToken: cancellationToken);
            }
        }
    }

    /// <inheritdoc/>
    public override async Task PrepareWritesAsync(CancellationToken cancellationToken)
    {
        await EnsureConcurrencyIndexAsync(cancellationToken);
        await EnsureBulkWriteOptimizationSupportedAsync(cancellationToken);

        // Serialized documents are only needed to seal events or to feed the client bulk write. Without
        // either, events are inserted typed, which avoids an intermediate document per event. The server
        // stores _id first in every case, so all paths persist identical bytes.
        _eventDocuments = _options.IntegrityProtectionEnabled || _options.BulkWriteOptimizationEnabled
            ? _events.Select(SerializeEvent).ToList()
            : null;
    }

    /// <inheritdoc/>
    public override void ResetVersions()
    {
        if (!StoreAssigned)
        {
            return;
        }

        foreach (var @event in _events)
        {
            @event.Version = 0;
        }
    }

    /// <inheritdoc/>
    public override void Validate(DateTime now)
    {
        // A forged erasure event would document erasures that never happened; only the eraser appends one.
        if (_events.Any(e => e is PersonalDataErased<TAggregate> { CreatedByEraser: false }))
        {
            throw CreateInvalidEventsException(
                $"{nameof(PersonalDataErased<TAggregate>)} events are appended only by {nameof(IPersonalDataEraser<TAggregate>)}." +
                $"{nameof(IPersonalDataEraser<TAggregate>.ErasePersonalDataAsync)}.");
        }

        // Callers without nullable annotations can still supply null.
        IReadOnlyList<Event<TAggregate>?> uncheckedEvents = _events;
        if (uncheckedEvents.Contains(null))
        {
            throw CreateInvalidEventsException("Events must not be null.");
        }

        // An unregistered type would append without error, then fail to deserialize on every later read:
        // GetEventStreamAsync relies on a class map registered only by WithEvent<TEvent>(). PersonalDataErased
        // is exempt because the store registers its class map itself and never requires it to be passed there.
        var unregisteredEvent = _events.FirstOrDefault(e => e is not PersonalDataErased<TAggregate> && !_options.EventTypes.ContainsKey(e.GetType()));
        if (unregisteredEvent is not null)
        {
            throw CreateInvalidEventsException(
                $"The event type '{unregisteredEvent.GetType()}' was not registered with " +
                $"{nameof(MongoEventStoreBuilder<TAggregate>)}.{nameof(MongoEventStoreBuilder<TAggregate>.WithEvent)}<TEvent>().");
        }

        _now = now;
        PrepareEvents(now);
        StoreAssigned = ValidateBatch();
    }

    /// <summary>
    /// Applies the events to the aggregate in order. A state-changing event increments the revision and moves
    /// the aggregate's version to its position; an observational event records the revision it observed and
    /// changes neither. Each event's revision is assigned before its <c>Execute</c> runs, so the value is the
    /// same on every attempt of a retried append. The event store owns the aggregate's version and revision:
    /// they are assigned after each event, so whatever an <c>Execute</c> implementation writes to them, for
    /// example an object mapper copying same-named event members, is overwritten.
    /// </summary>
    private static void ApplyEvents(List<Event<TAggregate>> eventList, TAggregate aggregate)
    {
        foreach (var @event in eventList)
        {
            var revision = aggregate.Revision;
            var version = aggregate.Version;

            if (@event is ObservationalEvent<TAggregate>)
            {
                // Without a preceding state-changing event there is no aggregate to observe, and a non-empty
                // stream would have no read model.
                if (revision == 0)
                {
                    throw new MongoEventValidationException(
                        $"The observational event at version {@event.Version} of aggregate '{@event.AggregateId}' " +
                        "requires a preceding state-changing event.");
                }
            }
            else
            {
                revision++;
                version = @event.Version;
            }

            @event.Revision = revision;
            @event.Execute(aggregate);

            aggregate.Revision = revision;
            aggregate.Version = version;
        }
    }

    /// <summary>
    /// Creates an identifier for an event that was appended without one. Version 7 GUIDs are
    /// time-ordered and reduce fragmentation of the unique <c>_id</c> index on the events
    /// collection.
    /// </summary>
    private static Guid CreateEventId()
        => Guid.CreateVersion7();

    /// <summary>
    /// Normalizes the write errors of a duplicate-key exception to their index in the write, regardless of
    /// which insert API reported it.
    /// </summary>
    private static IEnumerable<(Int32 Index, WriteError Error)> GetIndexedWriteErrors(MongoException ex)
        => ex switch
        {
            MongoWriteException { WriteError: { } error } => [(0, error)],
            MongoBulkWriteException bulkWriteException => bulkWriteException.WriteErrors.Select(error => (error.Index, (WriteError)error)),
            ClientBulkWriteException clientBulkWriteException => clientBulkWriteException.WriteErrors.Select(pair => (pair.Key, pair.Value)),
            _ => []
        };

    private static Boolean IsDuplicateKeyException(MongoException ex)
        => ex switch
        {
            MongoCommandException { Code: 11000 } => true,
            MongoWriteException { WriteError.Category: ServerErrorCategory.DuplicateKey } => true,
            MongoBulkWriteException bulkWriteException => bulkWriteException.WriteErrors.Any(error => error.Category == ServerErrorCategory.DuplicateKey),
            ClientBulkWriteException clientBulkWriteException => clientBulkWriteException.WriteErrors.Values.Any(error => error.Category ==
                                                                                                                     ServerErrorCategory.DuplicateKey),
            _ => false
        };

    private static FilterDefinition<BsonDocument> RenderFilter<TDocument>(
        IMongoCollection<TDocument> collection,
        FilterDefinition<TDocument> filter)
    {
        var renderedFilter = filter.Render(
            new RenderArgs<TDocument>(collection.DocumentSerializer, collection.Settings.SerializerRegistry));
        return new BsonDocumentFilterDefinition<BsonDocument>(renderedFilter);
    }

    /// <summary>
    /// Serializes an event in the element order MongoDB stores it. The class-map serializer writes the
    /// discriminator before <c>_id</c>, but the server always moves <c>_id</c> to the front. Doing so
    /// before insertion keeps the bytes that are hashed identical to the bytes that are stored.
    /// </summary>
    private static BsonDocument SerializeEvent(Event<TAggregate> @event)
    {
        var document = @event.ToBsonDocument();
        var idIndex = document.IndexOfName("_id");
        if (idIndex > 0)
        {
            var idElement = document.GetElement(idIndex);
            document.RemoveAt(idIndex);
            document.InsertAt(0, idElement);
        }

        return document;
    }

    /// <summary>
    /// Checks whether any of the batch's event IDs are already stored, the same lookup
    /// <see cref="CreateStaleVersionExceptionAsync"/> uses to tell an idempotent retry from a genuine conflict.
    /// </summary>
    private async Task<Boolean> AnyEventAlreadyStoredAsync(CancellationToken cancellationToken)
    {
        var eventIds = _events.Select(e => e.Id).ToList();
        return await GetEventsCollection()
                     .Find(Builders<Event<TAggregate>>.Filter.In(e => e.Id, eventIds))
                     .AnyAsync(cancellationToken);
    }

    /// <summary>
    /// Classifies a duplicate-key write error from the events collection by its exact failed index name,
    /// matched in full rather than as a substring, so a caller-defined index whose name merely contains
    /// <c>"_id_"</c> or <see cref="IndexNames.AggregateIdWithVersionUnique"/> is never misclassified.
    /// Returns <c>null</c> for an index this store does not recognize, which the caller rethrows unchanged.
    /// </summary>
    private DuplicateEventKeyException? ClassifyDuplicateKey(WriteError writeError, MongoException ex)
    {
        var message = writeError.Message;
        var indexStart = message.IndexOf("index: ", StringComparison.Ordinal);
        if (indexStart < 0)
        {
            return null;
        }

        indexStart += "index: ".Length;
        var indexEnd = message.IndexOf(" dup key:", indexStart, StringComparison.Ordinal);
        if (indexEnd < 0)
        {
            return null;
        }

        return message[indexStart..indexEnd] switch
        {
            "_id_" => new DuplicateEventKeyException(this, false, ex),
            IndexNames.AggregateIdWithVersionUnique => new DuplicateEventKeyException(this, true, ex),
            _ => null
        };
    }

    /// <summary>
    /// Creates the exception for events the caller must correct. It names the stream, because a batch can contain
    /// several of them.
    /// </summary>
    private ArgumentException CreateInvalidEventsException(String message)
        => new($"{message} The events were supplied for aggregate '{AggregateId}' of type '{typeof(TAggregate)}'.", EventsParameterName);

    /// <summary>
    /// Creates the filter for replacing the read model. It matches only the read model this attempt loaded: a rebuild
    /// that committed since then has stored another marker.
    /// </summary>
    private FilterDefinition<TAggregate> CreateReadModelFilter()
    {
        var filter = Builders<TAggregate>.Filter.Eq(a => a.Id, AggregateId);
        return DetectsRebuild
            ? filter & new BsonDocument(RebuildMarker<TAggregate>.ElementName, new BsonDocument("$eq", _rebuildId))
            : filter;
    }

    /// <summary>
    /// Creates the exception describing an append whose first event version was already committed.
    /// Resubmitting an event that is already stored is an idempotent retry rather than a conflict,
    /// so the stored event IDs decide which exception the caller sees.
    /// </summary>
    private async Task<MongoEventStoreException> CreateStaleVersionExceptionAsync(CancellationToken cancellationToken)
    {
        if (await AnyEventAlreadyStoredAsync(cancellationToken))
        {
            return new MongoDuplicateEventException(
                "An event with the same ID already exists (idempotency conflict).");
        }

        return new MongoConcurrencyException(
            $"A concurrency conflict occurred — version {_events[0].Version} of this aggregate was already committed. " +
            $"The stream is at version {_head.Version}.");
    }

    private async Task EnsureBulkWriteOptimizationSupportedAsync(CancellationToken cancellationToken)
    {
        if (!_options.BulkWriteOptimizationEnabled)
        {
            return;
        }

        await MongoEventStoreBulkWriteSupport.EnsureSupportedAsync(
            _mongoHelper.Client,
            _mongoHelper.Database,
            cancellationToken);
    }

    private Task EnsureConcurrencyIndexAsync(CancellationToken cancellationToken)
    {
        if (!_options.VerifyConcurrencyIndexOnAppend)
        {
            return Task.CompletedTask;
        }

        return MongoEventStoreConcurrencyIndexSupport.EnsureIndexAsync(_mongoHelper.Client, GetEventsCollection(), cancellationToken);
    }

    private IMongoCollection<CheckpointDocument<TAggregate>> GetCheckpointCollection()
        => _mongoHelper.Database.GetCollection<CheckpointDocument<TAggregate>>(_options.CheckpointCollectionName);

    private IMongoCollection<BsonDocument> GetEventDocumentsCollection()
        => _mongoHelper.Database.GetCollection<BsonDocument>(_options.EventsCollectionName);

    private IMongoCollection<Event<TAggregate>> GetEventsCollection()
        => _mongoHelper.Database.GetCollection<Event<TAggregate>>(_options.EventsCollectionName);

    private IMongoCollection<TAggregate> GetReadModelCollection()
        => _mongoHelper.Database.GetCollection<TAggregate>(_options.ReadModelCollectionName);

    /// <summary>
    /// Loads the read model the batch executes against. A non-empty stream always has a read model.
    /// </summary>
    private async Task<TAggregate> LoadAggregateAsync(CancellationToken cancellationToken)
    {
        var collection = GetReadModelCollection();
        var query = collection.Find(Builders<TAggregate>.Filter.Eq(a => a.Id, AggregateId));
        TAggregate? aggregate;
        if (DetectsRebuild)
        {
            var readModel = await query.As(new MarkedReadModelSerializer<TAggregate>(collection.DocumentSerializer))
                                       .FirstOrDefaultAsync(cancellationToken);
            aggregate = readModel?.Aggregate;
            _rebuildId = readModel?.RebuildId ?? BsonNull.Value;
        }
        else
        {
            aggregate = await query.FirstOrDefaultAsync(cancellationToken);
        }

        if (aggregate is null)
        {
            if (_head.Version > 0)
            {
                throw new MongoEventStoreException(
                    $"The stream of aggregate '{AggregateId}' is at version {_head.Version}, but its read model is missing.");
            }

            return new TAggregate
            {
                Id = AggregateId,
                CreatedUtc = _now
            };
        }

        LegacyRevision.Normalize(aggregate);
        return aggregate;
    }

    private void PrepareEvents(DateTime now)
    {
        foreach (var @event in _events)
        {
            @event.AggregateType = typeof(TAggregate).Name;

            // Integrity data is owned by the event store and must never enter the hashed document.
            @event.Integrity = null;

            if (@event.CreatedUtc == default)
            {
                @event.CreatedUtc = now;
            }

            // The bulk-write path serializes events directly and bypasses the driver's
            // id generation, so assign the id here to keep both append paths identical.
            if (@event.Id == Guid.Empty)
            {
                @event.Id = CreateEventId();
            }
        }
    }

    private async Task<Byte[]> ReadPredecessorHashAsync(
        IClientSessionHandle session,
        Int64 version,
        CancellationToken cancellationToken)
    {
        var predecessor = await GetEventDocumentsCollection()
                                .Find(session, EventDocumentFields<TAggregate>.ForVersion<BsonDocument>(AggregateId, version))
                                .Project(Builders<BsonDocument>.Projection.Include(EventIntegrityChain.ElementName))
                                .FirstOrDefaultAsync(cancellationToken);

        if (predecessor is null)
        {
            throw new MongoEventStoreException(
                $"Version {version} of aggregate '{AggregateId}' is missing, so its integrity chain cannot be continued.");
        }

        if (!predecessor.TryGetValue(EventIntegrityChain.ElementName, out var integrityValue))
        {
            // Safety net: seal the unsealed prefix in this transaction, bounded by one sealing chunk.
            return await _sealer.SealForAppendAsync(session, AggregateId, version, cancellationToken);
        }

        if (!EventIntegrityChain.TryRead(integrityValue, out var integrity))
        {
            throw new MongoEventStoreException(
                $"The integrity data of version {version} of aggregate '{AggregateId}' is malformed, so its integrity chain cannot be continued.");
        }

        return integrity.Hash;
    }

    /// <summary>
    /// Seals the serialized events into the stream's hash chain. Runs inside the append transaction,
    /// so the predecessor is read with the same snapshot that the unique version index protects.
    /// Returns new documents and leaves <paramref name="eventDocuments"/> unchanged, keeping the
    /// callback repeatable when the driver retries the transaction.
    /// </summary>
    private async Task<List<BsonDocument>> SealEventDocumentsAsync(
        IClientSessionHandle session,
        List<BsonDocument> eventDocuments,
        CancellationToken cancellationToken)
    {
        var firstVersion = _events[0].Version;
        var previousHash = firstVersion == 1
            ? EventDocumentFields<TAggregate>.ComputeGenesis(eventDocuments[0], AggregateId)
            : await ReadPredecessorHashAsync(session, firstVersion - 1, cancellationToken);

        var sealedDocuments = new List<BsonDocument>(eventDocuments.Count);
        for (var index = 0; index < eventDocuments.Count; index++)
        {
            // The marks of the event's runtime type decide which values are committed to instead of hashed.
            var personalDataPaths = _options.PersonalDataPaths.GetValueOrDefault(_events[index].GetType()) ?? [];
            var integrity = EventIntegrityChain.Seal(eventDocuments[index].ToBson(), personalDataPaths, previousHash, IntegritySealMode.Append);
            sealedDocuments.Add(new BsonDocument(eventDocuments[index].Elements)
            {
                { EventIntegrityChain.ElementName, integrity.ToBsonDocument() }
            });

            _events[index].Integrity = integrity;
            previousHash = integrity.Hash;
        }

        return sealedDocuments;
    }

    /// <summary>
    /// Checks the batch against itself: one aggregate, and either only unset versions or sequential versions
    /// starting at one or above. A malformed batch is a caller error no reload can fix, so it must never surface
    /// as a retryable conflict.
    /// </summary>
    /// <returns><c>true</c> when the event store assigns the versions; <c>false</c> for explicit versions.</returns>
    private Boolean ValidateBatch()
    {
        foreach (var @event in _events)
        {
            if (@event.AggregateId != AggregateId)
            {
                throw CreateInvalidEventsException(
                    $"All events must target the same aggregate. Expected '{AggregateId}', but found '{@event.AggregateId}'.");
            }
        }

        var unsetVersions = _events.Count(e => e.Version == 0);
        if (unsetVersions == _events.Count)
        {
            return true;
        }

        if (unsetVersions > 0)
        {
            throw CreateInvalidEventsException(
                "Events must either all leave their version unset (0) to have it assigned by the event store, or all set it explicitly.");
        }

        var firstVersion = _events[0].Version;
        for (var index = 1; index < _events.Count; index++)
        {
            var expectedBatchVersion = firstVersion + index;
            if (_events[index].Version != expectedBatchVersion)
            {
                throw CreateInvalidEventsException(
                    "Events must have sequential versions. " +
                    $"Expected version {expectedBatchVersion}, but found {_events[index].Version}.");
            }
        }

        if (firstVersion < 1)
        {
            throw CreateInvalidEventsException(
                $"Event versions must start at 1, but found {firstVersion}.");
        }

        return false;
    }

    /// <summary>
    /// Validates the batch's positions against the stream head. A position that is already committed is an
    /// optimistic-concurrency conflict, not invalid input: the caller prepared the event against state another
    /// writer has since superseded. A position above the head + 1 is a gap in the caller's own numbering.
    /// </summary>
    private async Task ValidatePositionsAsync(CancellationToken cancellationToken)
    {
        var firstVersion = _events[0].Version;
        if (firstVersion <= _head.Version)
        {
            throw await CreateStaleVersionExceptionAsync(cancellationToken);
        }

        var expectedVersion = _head.Version + 1;
        if (firstVersion != expectedVersion)
        {
            throw CreateInvalidEventsException(
                $"Events must have sequential versions starting from {expectedVersion}. " +
                $"Expected version {expectedVersion}, but found {firstVersion}.");
        }
    }
}
