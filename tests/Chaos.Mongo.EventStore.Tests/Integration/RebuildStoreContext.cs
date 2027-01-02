// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Tests.Integration;

using Chaos.Mongo.Configuration;
using Chaos.Mongo.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;
using Testcontainers.MongoDb;

/// <summary>
/// An event store of any aggregate type wired against the shared test container, plus raw access to its collections.
/// </summary>
internal sealed class RebuildStoreContext<TAggregate> : IAsyncDisposable
    where TAggregate : class, IAggregate, new()
{
    private readonly ServiceProvider _serviceProvider;

    private RebuildStoreContext(ServiceProvider serviceProvider, CapturingLogger<DerivedDataRebuilder<TAggregate>> logger)
    {
        Logger = logger;
        _serviceProvider = serviceProvider;
        Database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        Options = serviceProvider.GetRequiredService<MongoEventStoreOptions<TAggregate>>();
    }

    public IMongoCollection<BsonDocument> Checkpoints => Database.GetCollection<BsonDocument>(Options.CheckpointCollectionName);

    public IMongoDatabase Database { get; }

    public IMongoCollection<BsonDocument> Events => Database.GetCollection<BsonDocument>(Options.EventsCollectionName);

    public CapturingLogger<DerivedDataRebuilder<TAggregate>> Logger { get; }

    public MongoEventStoreOptions<TAggregate> Options { get; }

    public IMongoCollection<BsonDocument> ReadModels => Database.GetCollection<BsonDocument>(Options.ReadModelCollectionName);

    public DerivedDataRebuilder<TAggregate> Rebuilder
        => (DerivedDataRebuilder<TAggregate>)_serviceProvider.GetRequiredService<IDerivedDataRebuilder<TAggregate>>();

    public IAggregateRepository<TAggregate> Repository => _serviceProvider.GetRequiredService<IAggregateRepository<TAggregate>>();

    public MongoEventStore<TAggregate> Store => (MongoEventStore<TAggregate>)_serviceProvider.GetRequiredService<IEventStore<TAggregate>>();

    public static async Task<RebuildStoreContext<TAggregate>> CreateAsync(MongoDbContainer container,
                                                                          Action<MongoEventStoreBuilder<TAggregate>> configure,
                                                                          String? databaseName = null,
                                                                          Boolean bulkWrite = false,
                                                                          ReadPreference? readPreference = null)
    {
        if (bulkWrite && !MongoDbTestImages.SupportsBulkWriteOptimization)
        {
            Assert.Ignore(
                "Bulk-write optimization requires MongoDB 8.0 or later; the connected test server does not support it.");
        }

        var url = new MongoUrlBuilder(container.GetConnectionString())
        {
            ReadPreference = readPreference
        }.ToMongoUrl();
        var logger = new CapturingLogger<DerivedDataRebuilder<TAggregate>>();
        var serviceProvider = new ServiceCollection()
                              .AddSingleton<ILogger<DerivedDataRebuilder<TAggregate>>>(logger)
                              .AddMongo(url, configure: options =>
                              {
                                  options.DefaultDatabase = databaseName ?? TestDatabases.NewName("RebuildTestDb");
                                  options.RunConfiguratorsOnStartup = false;
                              })
                              .WithEventStore<TAggregate>(es =>
                              {
                                  configure.Invoke(es);
                                  if (bulkWrite)
                                  {
                                      es.WithBulkWriteOptimization();
                                  }
                              })
                              .Services
                              .BuildServiceProvider();

        var context = new RebuildStoreContext<TAggregate>(serviceProvider, logger);
        foreach (var configurator in serviceProvider.GetServices<IMongoConfigurator>())
        {
            await configurator.ConfigureAsync(serviceProvider.GetRequiredService<IMongoHelper>());
        }

        return context;
    }

    public TService GetRequiredService<TService>()
        where TService : notnull
        => _serviceProvider.GetRequiredService<TService>();

    /// <summary>
    /// Reads every document of the store in a stable order, so tests can check that nothing was changed.
    /// </summary>
    public async Task<List<BsonDocument>> ReadAllAsync()
        => [.. await ReadAllAsync(Events), .. await ReadDerivedDataAsync()];

    /// <summary>
    /// Reads all read models and checkpoints in a stable order.
    /// </summary>
    public async Task<List<BsonDocument>> ReadDerivedDataAsync()
        => [.. await ReadAllAsync(ReadModels), .. await ReadAllAsync(Checkpoints)];

    private static Task<List<BsonDocument>> ReadAllAsync(IMongoCollection<BsonDocument> collection)
        => collection.Find(FilterDefinition<BsonDocument>.Empty).Sort(new BsonDocument("_id", 1)).ToListAsync();

    public ValueTask DisposeAsync() => _serviceProvider.DisposeAsync();
}
