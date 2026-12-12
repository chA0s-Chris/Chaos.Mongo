# Getting Started with Chaos.Mongo

`Chaos.Mongo` registers a MongoDB client, database, and helper APIs with Microsoft dependency injection. It also provides the foundation used by the Event Store, Transactional Outbox and GridFS packages.

## Installation

```bash
dotnet add package Chaos.Mongo
```

## Basic setup

```csharp
using Chaos.Mongo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddMongo("mongodb://localhost:27017", "myDatabase");

var app = builder.Build();
app.Run();
```

`AddMongo` returns a `MongoBuilder`, which is used to register migrations, configurators, queues, event stores, the outbox, and [GridFS](gridfs.md) buckets.

## Connection setup

### Connection string

```csharp
using Chaos.Mongo;

services.AddMongo(
    connectionString: "mongodb://localhost:27017",
    databaseName: "myDatabase",
    configure: options =>
    {
        options.UseDefaultCollectionNames = true;
        options.ApplyMigrationsOnStartup = true;
    });
```

### Configuration

```json
{
  "MongoDB": {
    "Url": "mongodb://localhost:27017",
    "DefaultDatabase": "myDatabase",
    "ApplyMigrationsOnStartup": true,
    "RunConfiguratorsOnStartup": true
  }
}
```

```csharp
using Chaos.Mongo;

services.AddMongo(configuration, "MongoDB");
```

See [Configuration](configuration.md) for all available options.

### MongoUrl

```csharp
using Chaos.Mongo;
using MongoDB.Driver;

var mongoUrl = new MongoUrl("mongodb://localhost:27017/myDatabase");
services.AddMongo(mongoUrl);
```

### Using registered services

The parameterless, connection-string, and `MongoUrl` overloads each have a variant whose delegate also receives the `IServiceProvider`. `ConfigureOptions` adds such a delegate after any entry point, including configuration binding:

```csharp
using Chaos.Mongo;

services.AddMongo("mongodb://localhost:27017", null, (serviceProvider, options) =>
{
    var environment = serviceProvider.GetRequiredService<IHostEnvironment>();
    options.DefaultDatabase = $"myapp-{environment.EnvironmentName.ToLowerInvariant()}";
});

services.AddMongo(configuration, "MongoDB")
        .ConfigureOptions((serviceProvider, options) => { /* ... */ });
```

See [Configuring options with registered services](configuration.md#configuring-options-with-registered-services) for when the delegate runs and which services it can resolve.

## Collection type mapping

Map CLR types to collection names during registration:

```csharp
using Chaos.Mongo;
using MongoDB.Driver;

services.AddMongo(options =>
{
    options.Url = new MongoUrl("mongodb://localhost:27017/myDatabase");
    options.AddMapping<User>("users");
    options.AddMapping<Order>("orders");
    options.AddMapping<Product>("products");

    // Types without an explicit mapping use their type name.
    options.UseDefaultCollectionNames = true;
});
```

Resolve `IMongoHelper` to access a mapped collection:

```csharp
using Chaos.Mongo;

public sealed class UserRepository(IMongoHelper mongo)
{
    public async Task SaveAsync(User user, CancellationToken cancellationToken = default)
    {
        var collection = mongo.GetCollection<User>();
        await collection.InsertOneAsync(user, cancellationToken: cancellationToken);
    }
}
```

When `UseDefaultCollectionNames` is disabled, every requested type must have an explicit mapping.

Resolve `ICollectionTypeMap` directly when you need a type's mapped collection name without a collection handle, for
example to name a raw command's target or a log message:

```csharp
using Chaos.Mongo;

public sealed class DiagnosticsService(ICollectionTypeMap collectionTypeMap)
{
    public string GetUserCollectionName() => collectionTypeMap.GetCollectionName<User>();
}
```

## MongoDB helper

`IMongoHelper` exposes the configured client and database in addition to mapped collections:

```csharp
using Chaos.Mongo;
using MongoDB.Bson;

public sealed class DataService(IMongoHelper mongo)
{
    public async Task<BsonDocument> PingAsync(CancellationToken cancellationToken = default)
    {
        var command = new BsonDocument("ping", 1);
        return await mongo.Database.RunCommandAsync<BsonDocument>(
            command,
            cancellationToken: cancellationToken);
    }
}
```

Use `mongo.Client` when direct access to the underlying `IMongoClient` is required.

## Next steps

- [Configuration](configuration.md)
- [Database Migrations](migrations.md)
- [Database Configurators](configurators.md)
- [Distributed Locking](distributed-locking.md)
- [Message Queues](queues.md)
- [Transactions](transactions.md)
- [Index Management](index-management.md)
- [Event Store](event-store.md)
- [Tamper Evidence](tamper-evidence.md)
- [Transactional Outbox](transactional-outbox.md)
- [GridFS](gridfs.md)
- [Testing](testing.md)
- [Migrating from 0.x](migrating-from-0.x.md)
- [Compatibility Policy](compatibility-policy.md)
- [Requirements](requirements.md)
- [Production Checklist](production-checklist.md)
