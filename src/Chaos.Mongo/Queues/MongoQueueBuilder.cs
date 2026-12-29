// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Queues;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>
/// Provides a fluent builder for configuring and registering MongoDB queues.
/// </summary>
/// <typeparam name="TPayload">The type of payload stored in the queue.</typeparam>
public sealed class MongoQueueBuilder<TPayload>
    where TPayload : class
{
    private readonly Type _payloadType = typeof(TPayload);
    private readonly IServiceCollection _services;
    private Boolean? _autoStartSubscription;
    private Int32? _batchSize;
    private String? _collectionName;
    private Boolean _isRegistered;
    private TimeSpan? _lockLeaseTime;
    private Int32? _maxRetries = MongoDefaults.QueueMaxRetries;
    private Func<IServiceProvider, IMongoQueuePayloadHandler<TPayload>>? _payloadHandlerFactory;
    private Type? _payloadHandlerType;
    private TimeSpan? _retentionPeriod = MongoDefaults.QueueRetentionPeriod;
    private TimeSpan? _retryBackoffInitialDelay;
    private TimeSpan? _retryBackoffMaxDelay;

    /// <summary>
    /// Initializes a new instance of the <see cref="MongoQueueBuilder{TPayload}"/> class.
    /// </summary>
    /// <param name="services">The service collection to register the queue with.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> is null.</exception>
    internal MongoQueueBuilder(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    /// <summary>
    /// Configures the queue to automatically start its subscription during application startup.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public MongoQueueBuilder<TPayload> WithAutoStartSubscription()
    {
        _autoStartSubscription = true;
        return this;
    }

    /// <summary>
    /// Configures the queue to use a specific maximum number of queue items to fetch and process in a single query.
    /// </summary>
    /// <remarks>
    /// The default batch size is <see cref="MongoDefaults.QueueBatchSize"/>.
    /// </remarks>
    /// <param name="batchSize">The maximum number of queue items to fetch and process in a single query.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="batchSize"/> is less than or equal to 0.</exception>
    public MongoQueueBuilder<TPayload> WithBatchSize(Int32 batchSize)
    {
        if (batchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be greater than 0.");
        }

        _batchSize = batchSize;
        return this;
    }

    /// <summary>
    /// Configures the queue to use a specific collection name.
    /// </summary>
    /// <remarks>
    /// If no collection name is specified, a default name is generated based on the payload type using
    /// <see cref="IMongoQueueCollectionNameGenerator"/>.
    /// </remarks>
    /// <param name="collectionName">The name of the MongoDB collection to use for the queue.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="collectionName"/> is null or whitespace.</exception>
    public MongoQueueBuilder<TPayload> WithCollectionName(String collectionName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionName);
        _collectionName = collectionName;
        return this;
    }

    /// <summary>
    /// Configures the queue to delete successfully processed items immediately.
    /// Terminal failed items remain queryable for dead-letter handling.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public MongoQueueBuilder<TPayload> WithImmediateDelete()
    {
        _retentionPeriod = null;
        return this;
    }

    /// <summary>
    /// Configures the amount of time a queue item lock stays valid before it can be recovered.
    /// </summary>
    /// <remarks>
    /// The default lease time is <see cref="MongoDefaults.QueueLockLeaseTime"/>.
    /// Expired locks are eligible for reprocessing to preserve at-least-once delivery semantics.
    /// Without <see cref="WithRetryBackoff"/>, a failed item also waits for its lease to expire before it is retried.
    /// </remarks>
    /// <param name="leaseTime">The lock lease time.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="leaseTime"/> is less than or equal to zero.</exception>
    public MongoQueueBuilder<TPayload> WithLockLeaseTime(TimeSpan leaseTime)
    {
        if (leaseTime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(leaseTime), "Lock lease time must be greater than 0.");
        }

        _lockLeaseTime = leaseTime;
        return this;
    }

    /// <summary>
    /// Configures the number of retries allowed after the first delivery attempt before a queue item becomes
    /// terminal. A configured value of <c>N</c> allows <c>N + 1</c> total delivery attempts; every lock
    /// acquisition counts as a delivery attempt, not only a thrown handler exception. This is the same meaning
    /// as the transactional outbox's <c>OutboxBuilder.WithMaxRetries</c>.
    /// </summary>
    /// <param name="maxRetries">The number of retries allowed after the first delivery attempt.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="maxRetries"/> is less than or equal to zero.</exception>
    public MongoQueueBuilder<TPayload> WithMaxRetries(Int32 maxRetries)
    {
        if (maxRetries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRetries), "Max retries must be greater than 0. Use WithNoRetry() to disable retries.");
        }

        _maxRetries = maxRetries;
        return this;
    }

    /// <summary>
    /// Configures the queue to stop retrying failed items after the first failed attempt.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public MongoQueueBuilder<TPayload> WithNoRetry()
    {
        _maxRetries = 0;
        return this;
    }

    /// <summary>
    /// Configures the queue to use a specific payload handler type.
    /// </summary>
    /// <remarks>
    /// A queue must configure either a payload handler type or a payload handler factory, but not both; otherwise
    /// <see cref="MongoBuilder.WithQueue{TPayload}"/> throws <see cref="InvalidOperationException"/> when registering
    /// the queue.
    /// </remarks>
    /// <typeparam name="TPayloadHandler">The type of payload handler to use.</typeparam>
    /// <returns>This builder instance for method chaining.</returns>
    public MongoQueueBuilder<TPayload> WithPayloadHandler<TPayloadHandler>()
        where TPayloadHandler : class, IMongoQueuePayloadHandler<TPayload>
    {
        _payloadHandlerType = typeof(TPayloadHandler);
        return this;
    }

    /// <summary>
    /// Configures the queue to use a specific payload handler type.
    /// </summary>
    /// <remarks>
    /// A queue must configure either a payload handler type or a payload handler factory, but not both; otherwise
    /// <see cref="MongoBuilder.WithQueue{TPayload}"/> throws <see cref="InvalidOperationException"/> when registering
    /// the queue.
    /// </remarks>
    /// <param name="payloadHandlerType">The type of payload handler to use.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="payloadHandlerType"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <paramref name="payloadHandlerType"/> is not a non-abstract
    /// class implementing <see cref="IMongoQueuePayloadHandler{TPayload}"/>.
    /// </exception>
    public MongoQueueBuilder<TPayload> WithPayloadHandler(Type payloadHandlerType)
    {
        ArgumentNullException.ThrowIfNull(payloadHandlerType);

        if (!payloadHandlerType.IsClass ||
            payloadHandlerType.IsAbstract ||
            !typeof(IMongoQueuePayloadHandler<TPayload>).IsAssignableFrom(payloadHandlerType))
        {
            throw new InvalidOperationException(
                $"Payload handler type must be a non-abstract class implementing {nameof(IMongoQueuePayloadHandler<>)}.");
        }

        _payloadHandlerType = payloadHandlerType;
        return this;
    }

    /// <summary>
    /// Configures the queue to use a specific payload handler factory.
    /// </summary>
    /// <remarks>
    /// A queue must configure either a payload handler type or a payload handler factory, but not both; otherwise
    /// <see cref="MongoBuilder.WithQueue{TPayload}"/> throws <see cref="InvalidOperationException"/> when registering
    /// the queue.
    /// </remarks>
    /// <param name="payloadHandlerFactory">The factory for creating payload handlers.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="payloadHandlerFactory"/> is null.</exception>
    public MongoQueueBuilder<TPayload> WithPayloadHandler(
        Func<IServiceProvider, IMongoQueuePayloadHandler<TPayload>> payloadHandlerFactory)
    {
        ArgumentNullException.ThrowIfNull(payloadHandlerFactory);
        _payloadHandlerFactory = payloadHandlerFactory;
        return this;
    }

    /// <summary>
    /// Configures how long successfully processed queue items are retained before MongoDB TTL cleanup removes them.
    /// Terminal failed items remain queryable for dead-letter handling.
    /// </summary>
    /// <param name="retentionPeriod">The retention duration for closed items.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="retentionPeriod"/> is less than or equal to
    /// zero.
    /// </exception>
    public MongoQueueBuilder<TPayload> WithRetentionPeriod(TimeSpan retentionPeriod)
    {
        if (retentionPeriod <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(retentionPeriod), "Retention period must be greater than 0.");
        }

        _retentionPeriod = retentionPeriod;
        return this;
    }

    /// <summary>
    /// Configures an exponential backoff for retries. An item whose attempt failed is unlocked and retried after
    /// <c>initialDelay × 2^(AttemptCount − 1)</c>, capped at <paramref name="maxDelay"/>, instead of waiting for its lock
    /// lease to expire.
    /// </summary>
    /// <remarks>
    /// By default, no backoff is configured. The backoff doesn't change how many retries are allowed. The lock lease still
    /// decides when an abandoned attempt is recovered, for example after a crash. An <paramref name="initialDelay"/> above
    /// <paramref name="maxDelay"/> results in a constant delay of <paramref name="maxDelay"/>.
    /// <para>
    /// Enable the backoff only once every instance that processes the queue runs a version that supports it. Version 1.0
    /// ignores the time of the next attempt and retries a waiting item immediately.
    /// </para>
    /// </remarks>
    /// <param name="initialDelay">The delay before the first retry.</param>
    /// <param name="maxDelay">The maximum delay before a retry.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="initialDelay"/> or <paramref name="maxDelay"/> is less than or equal to zero.
    /// </exception>
    public MongoQueueBuilder<TPayload> WithRetryBackoff(TimeSpan initialDelay, TimeSpan maxDelay)
    {
        if (initialDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(initialDelay), "Initial delay must be greater than 0.");
        }

        if (maxDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDelay), "Max delay must be greater than 0.");
        }

        _retryBackoffInitialDelay = initialDelay;
        _retryBackoffMaxDelay = maxDelay;
        return this;
    }

    /// <summary>
    /// Configures the queue to not automatically start its subscription during application startup.
    /// </summary>
    /// <remarks>
    /// The subscription can be started manually using <see cref="IMongoQueue.StartSubscriptionAsync"/>.
    /// This is the default behavior.
    /// </remarks>
    /// <returns>This builder instance for method chaining.</returns>
    public MongoQueueBuilder<TPayload> WithoutAutoStartSubscription()
    {
        _autoStartSubscription = false;
        return this;
    }

    /// <summary>
    /// Registers a MongoDB queue with the given payload type and configuration.
    /// </summary>
    /// <remarks>
    /// The queue is registered as a singleton service and uses the provided handler factory to create a payload handler.
    /// If no collection name is specified, a default name is generated.
    /// <see cref="RegisterQueue"/> is automatically called when <see cref="MongoBuilder.WithQueue"/> is used.
    /// </remarks>
    internal void RegisterQueue()
    {
        if (_isRegistered)
        {
            return;
        }

        Validate();

        // Ensure the non-generic MongoQueueItem base class map, with its element names pinned, is registered
        // before MongoQueueItem<TPayload>'s own class map below: AutoMap() on the derived type would otherwise
        // auto-register an unpinned base class map on first use. Each registration below is independently
        // guarded, so calling this is safe whether or not AddMongo's own funnel already registered it.
        MongoSerializationSetup.RegisterClassMaps();
        MongoSerializationSetup.RegisterQueueItemClassMap<TPayload>();

        // Register the payload handler
        if (_payloadHandlerType is not null)
        {
            _services.AddTransient(typeof(IMongoQueuePayloadHandler<TPayload>), _payloadHandlerType);
        }
        else if (_payloadHandlerFactory is not null)
        {
            _services.AddTransient(_payloadHandlerFactory);
        }
        else
        {
            // This should never happen due to Validate(), but adding for safety
            throw new InvalidOperationException("Payload handler type or factory must be specified.");
        }

        var queueDefinition = new MongoQueueDefinition
        {
            CollectionName = _collectionName ?? String.Empty,
            RetentionPeriod = _retentionPeriod,
            LockLeaseTime = _lockLeaseTime ?? MongoDefaults.QueueLockLeaseTime,
            MaxRetries = _maxRetries,
            RetryBackoffInitialDelay = _retryBackoffInitialDelay,
            RetryBackoffMaxDelay = _retryBackoffMaxDelay,
            PayloadType = _payloadType,
            BatchSize = _batchSize ?? MongoDefaults.QueueBatchSize,
            AutoStartSubscription = _autoStartSubscription ?? MongoDefaults.QueueAutoStartSubscription
        };

        _services.AddSingleton<IMongoQueue<TPayload>>(serviceProvider =>
        {
            var finalQueueDefinition = queueDefinition;
            if (String.IsNullOrEmpty(queueDefinition.CollectionName))
            {
                var collectionNameGenerator = serviceProvider.GetRequiredService<IMongoQueueCollectionNameGenerator>();
                var collectionName = collectionNameGenerator.GenerateQueueCollectionName(queueDefinition.PayloadType);
                finalQueueDefinition = queueDefinition with
                {
                    CollectionName = collectionName
                };
            }

            var subscriptionFactory = serviceProvider.GetRequiredService<IMongoQueueSubscriptionFactory>();
            var publisher = serviceProvider.GetRequiredService<IMongoQueuePublisher>();
            return new MongoQueue<TPayload>(finalQueueDefinition, subscriptionFactory, publisher);
        });

        _services.AddSingleton<IMongoQueue>(serviceProvider =>
                                                serviceProvider.GetRequiredService<IMongoQueue<TPayload>>());

        // The queue resolves its collection name itself, so take the final definition from it.
        _services.AddSingleton<IMongoQueueDeadLetters<TPayload>>(serviceProvider => new MongoQueueDeadLetters<TPayload>(
                                                                     serviceProvider.GetRequiredService<IMongoHelper>(),
                                                                     serviceProvider.GetRequiredService<IMongoQueue<TPayload>>().QueueDefinition,
                                                                     serviceProvider.GetRequiredService<ILogger<MongoQueueDeadLetters<TPayload>>>()));
        _services.AddSingleton<IMongoQueueDeadLetters>(serviceProvider =>
                                                           serviceProvider.GetRequiredService<IMongoQueueDeadLetters<TPayload>>());

        _isRegistered = true;
    }

    internal void Validate()
    {
        if (_services.Any(s => s.ServiceType == typeof(IMongoQueue<TPayload>)))
        {
            throw new InvalidOperationException(
                $"A registration for a MongoDB queue with payload {typeof(TPayload).Name} already exists.");
        }

        if (_payloadHandlerType is null && _payloadHandlerFactory is null)
        {
            throw new InvalidOperationException("Payload handler type or factory must be specified.");
        }

        if (_payloadHandlerType is not null && _payloadHandlerFactory is not null)
        {
            throw new InvalidOperationException("Payload handler type and factory cannot be specified together.");
        }
    }
}
