// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo;

/// <summary>
/// Provides default configuration values for MongoDB operations.
/// </summary>
public static class MongoDefaults
{
    /// <summary>
    /// The default name of the collection used to store distributed locks.
    /// </summary>
    public const String LockCollectionName = "_locks";

    /// <summary>
    /// The default name of the collection used to store migration history.
    /// </summary>
    public const String MigrationHistoryCollectionName = "_migrations";

    /// <summary>
    /// The default name of the distributed lock used for migration coordination.
    /// </summary>
    public const String MigrationLockName = "ChaosMongoMigrations";

    /// <summary>
    /// Gets the default value indicating whether migrations should run automatically on application startup
    /// (<c>false</c>).
    /// </summary>
    public static Boolean ApplyMigrationsOnStartup => false;

    /// <summary>
    /// Gets the default lease time for distributed locks (5 minutes).
    /// </summary>
    public static TimeSpan LockLeaseTime => TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets the default delay between lock acquisition retry attempts (500 milliseconds).
    /// </summary>
    public static TimeSpan LockRetryDelay => TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Gets the default lease time for the migration distributed lock (10 minutes).
    /// </summary>
    public static TimeSpan MigrationLockLeaseTime => TimeSpan.FromMinutes(10);

    /// <summary>
    /// Gets the default duration to wait for the migration lock before reporting a skipped run (30 minutes).
    /// </summary>
    public static TimeSpan MigrationLockWaitTimeout => TimeSpan.FromMinutes(30);

    /// <summary>
    /// Gets the default value indicating whether queue subscriptions should start automatically on application startup
    /// (<c>false</c>).
    /// </summary>
    public static Boolean QueueAutoStartSubscription => false;

    /// <summary>
    /// Gets the default maximum number of queue items to fetch and process in a single query (<c>1</c>).
    /// </summary>
    public static Int32 QueueBatchSize => 1;

    /// <summary>
    /// Gets the default lease time for queue item locks (5 minutes).
    /// </summary>
    public static TimeSpan QueueLockLeaseTime => TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets the default maximum number of retries for failed queue items before they become terminal
    /// (<c>null</c>, meaning unlimited retries).
    /// </summary>
    public static Int32? QueueMaxRetries => null;

    /// <summary>
    /// Gets the default retention time for successfully processed queue items before TTL cleanup removes them
    /// (1 hour).
    /// </summary>
    public static TimeSpan? QueueRetentionPeriod => TimeSpan.FromHours(1);

    /// <summary>
    /// Gets the default value indicating whether configurators should run automatically on application startup
    /// (<c>false</c>).
    /// </summary>
    public static Boolean RunConfiguratorsOnStartup => false;

    /// <summary>
    /// Gets the default value indicating whether to use CLR type names as collection names when no mapping is found
    /// (<c>true</c>).
    /// </summary>
    public static Boolean UseDefaultCollectionNames => true;

    /// <summary>
    /// Gets the default value indicating whether to use transactions for migrations when available (<c>true</c>).
    /// </summary>
    public static Boolean UseTransactionsForMigrationsIfAvailable => true;
}
