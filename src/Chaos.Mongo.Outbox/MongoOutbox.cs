// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Outbox;

using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

/// <summary>
/// MongoDB-backed implementation of <see cref="IOutbox"/> that writes outbox messages
/// within the caller's transaction.
/// </summary>
internal sealed class MongoOutbox : IOutbox
{
    /// <summary>
    /// The maximum size of a document in MongoDB. The driver checks it only while it encodes a write command.
    /// </summary>
    private const Int32 MaxDocumentSize = 16 * 1024 * 1024;

    private readonly IMongoHelper _mongoHelper;
    private readonly OutboxOptions _options;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="MongoOutbox"/> class.
    /// </summary>
    /// <param name="mongoHelper">The MongoDB helper for database operations.</param>
    /// <param name="options">The outbox configuration options.</param>
    /// <param name="timeProvider">The time provider for timestamp operations.</param>
    public MongoOutbox(IMongoHelper mongoHelper, OutboxOptions options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(mongoHelper);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _mongoHelper = mongoHelper;
        _options = options;
        _timeProvider = timeProvider;
    }

    private static OutboxMessage CreateMessage(BsonDocument payload, String discriminator, String? correlationId, DateTime createdUtc)
        => new()
        {
            Type = discriminator,
            Payload = payload,
            CreatedUtc = createdUtc,
            CorrelationId = correlationId,
            State = OutboxMessageState.Pending
        };

    private static BsonDocument SerializePayload<TPayload>(TPayload payload)
        where TPayload : class
    {
        var payloadType = typeof(TPayload);
        return payload.ToBsonDocument(payloadType, BsonSerializer.LookupSerializer(payloadType));
    }

    /// <summary>
    /// Encodes the messages like the driver does for the insert and throws if that fails for one of them.
    /// </summary>
    /// <remarks>
    /// The driver splits a large insert into several commands and encodes each one just before it is sent. Without this
    /// check, a message that cannot be encoded, for example because of its size or an invalid string, could fail after
    /// earlier commands have already inserted messages into a transaction that the caller can still commit.
    /// </remarks>
    private static void ThrowIfNotEncodable(IMongoCollection<OutboxMessage> collection, IEnumerable<OutboxMessage> messages)
    {
        var writerSettings = new BsonBinaryWriterSettings
        {
            MaxDocumentSize = MaxDocumentSize
        };
        if (collection.Settings.WriteEncoding is { } writeEncoding)
        {
            writerSettings.Encoding = writeEncoding;
        }

        foreach (var message in messages)
        {
            _ = message.ToBson(collection.DocumentSerializer, writerSettings);
        }
    }

    private static void ThrowIfNotInTransaction(IClientSessionHandle session)
    {
        if (!session.IsInTransaction)
        {
            throw new InvalidOperationException(
                "The outbox requires an active MongoDB transaction. " +
                "The provided session does not have an active transaction.");
        }
    }

    private IMongoCollection<OutboxMessage> GetCollection() => _mongoHelper.Database.GetCollection<OutboxMessage>(_options.CollectionName);

    private String GetDiscriminator<TPayload>()
        where TPayload : class
    {
        var payloadType = typeof(TPayload);
        if (!_options.MessageTypeLookup.TryGetValue(payloadType, out var discriminator))
        {
            throw new InvalidOperationException(
                $"Payload type '{payloadType.Name}' is not registered. " +
                $"Use WithMessage<TPayload>() in outbox '{_options.Identity}' (collection '{_options.CollectionName}') to register it.");
        }

        return discriminator;
    }

    /// <inheritdoc/>
    public async Task AddMessageAsync<TPayload>(IClientSessionHandle session,
                                                TPayload payload,
                                                String? correlationId = null,
                                                CancellationToken cancellationToken = default)
        where TPayload : class
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(payload);

        ThrowIfNotInTransaction(session);

        var discriminator = GetDiscriminator<TPayload>();
        var bsonPayload = SerializePayload(payload);
        var message = CreateMessage(bsonPayload, discriminator, correlationId, _timeProvider.GetUtcNow().UtcDateTime);

        await GetCollection().InsertOneAsync(session, message, cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    public async Task AddMessagesAsync<TPayload>(IClientSessionHandle session,
                                                 IEnumerable<TPayload> payloads,
                                                 String? correlationId = null,
                                                 CancellationToken cancellationToken = default)
        where TPayload : class
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(payloads);

        ThrowIfNotInTransaction(session);

        var discriminator = GetDiscriminator<TPayload>();
        var validatedPayloads = OutboxPayloads.CopyValidated(payloads);

        // The driver rejects an empty list.
        if (validatedPayloads.Count == 0)
            return;

        var bsonPayloads = validatedPayloads.Select(SerializePayload).ToList();
        var createdUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var messages = bsonPayloads.Select(payload => CreateMessage(payload, discriminator, correlationId, createdUtc)).ToList();

        var collection = GetCollection();
        ThrowIfNotEncodable(collection, messages);

        await collection.InsertManyAsync(session, messages, cancellationToken: cancellationToken);
    }
}
