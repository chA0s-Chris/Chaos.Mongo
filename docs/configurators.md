# Database Configurators

Configurators run database initialization logic such as creating collections or ensuring indexes. They can run automatically during application startup or be invoked through `IMongoConfiguratorRunner`.

## Creating a configurator

Implement `IMongoConfigurator` for each cohesive configuration task:

```csharp
using Chaos.Mongo;
using Chaos.Mongo.Configuration;
using MongoDB.Driver;

public sealed class UserCollectionConfigurator : IMongoConfigurator
{
    public async Task ConfigureAsync(
        IMongoHelper helper,
        CancellationToken cancellationToken = default)
    {
        var collection = helper.GetCollection<User>();
        var indexes = new[]
        {
            new CreateIndexModel<User>(
                Builders<User>.IndexKeys.Ascending(user => user.Email),
                new CreateIndexOptions { Unique = true, Name = "email_unique" }),
            new CreateIndexModel<User>(
                Builders<User>.IndexKeys.Ascending(user => user.CreatedAt),
                new CreateIndexOptions { Name = "created_at" })
        };

        foreach (var index in indexes)
        {
            await collection.Indexes.CreateOneOrUpdateAsync(
                index,
                cancellationToken: cancellationToken);
        }
    }
}
```

`CreateOneOrUpdateAsync` safely recreates an index when its specification has changed. See [Index Management](index-management.md) for details.

## Registration

Register configurators individually:

```csharp
using Chaos.Mongo;

services.AddMongo("mongodb://localhost:27017", "myDatabase")
    .WithConfigurator<UserCollectionConfigurator>()
    .WithConfigurator<OrderCollectionConfigurator>();
```

Or discover configurators from the calling assembly:

```csharp
using Chaos.Mongo;

services.AddMongo("mongodb://localhost:27017", "myDatabase")
    .WithConfiguratorAutoDiscovery();
```

`WithConfiguratorAutoDiscovery(assemblies)` scans other assemblies instead. It registers every public, non-abstract class that implements `IMongoConfigurator` in the given assemblies, and scans the calling assembly when the argument is `null` or empty:

```csharp
using Chaos.Mongo;

services.AddMongo("mongodb://localhost:27017", "myDatabase")
    .WithConfiguratorAutoDiscovery([typeof(UserCollectionConfigurator).Assembly]);
```

Discovery skips types already registered through the same `MongoBuilder`, with `WithConfigurator<T>()` or an earlier discovery call, so combining them does not register a configurator twice.

## Built-in configurators

Some registrations add configurators of their own, which run together with the application's configurators:

| Registration | Configurators |
|---|---|
| `WithEventStore<TAggregate>` | One per aggregate type, for the event store's [indexes](event-store.md#index-names). |
| `WithIntegrityAnchoring` | One for the anchoring collections; see [Storage and Deployment](tamper-evidence.md#storage-and-deployment). |
| `WithOutbox` | One per outbox, for its [managed indexes](transactional-outbox.md#managed-indexes). |
| GridFS buckets | One per registered bucket with automatic index creation on; see [GridFS indexes](gridfs.md#indexes). |

Queues and distributed locks add none: a queue's subscription creates the queue's indexes when it starts (see [Queue items, services and indexes](queues.md#queue-items-services-and-indexes)), and the lock collection has no managed index. Migrations add none either.

## Startup execution

Enable configurators during hosted application startup:

```csharp
using Chaos.Mongo;
using MongoDB.Driver;

services.AddMongo(options =>
{
    options.Url = new MongoUrl("mongodb://localhost:27017/myDatabase");
    options.RunConfiguratorsOnStartup = true;
});
```

Keep configurators idempotent so repeated startup execution is safe.

During hosted startup, configurators run after migrations (when `ApplyMigrationsOnStartup` is also enabled), so a
configurator cannot create an index before a migration that cleans up the data it depends on. See
[Database Migrations](migrations.md#locking-and-lock-wait) for the migration lock-wait and lease-renewal behavior, and for how a
timed-out migration lock wait fails hosted startup before configurators run.

## Running configurators manually

Without `RunConfiguratorsOnStartup`, run the registered configurators yourself through `IMongoConfiguratorRunner`, for example in a deployment step or a test setup. `RunConfiguratorsAsync` runs them in registration order and stops at the first exception. Resolve the runner from a scope, as the hosted startup does, so configurators with scoped dependencies can be resolved:

```csharp
using Chaos.Mongo.Configuration;
using Microsoft.Extensions.DependencyInjection;

await using (var scope = serviceProvider.CreateAsyncScope())
{
    var configuratorRunner = scope.ServiceProvider.GetRequiredService<IMongoConfiguratorRunner>();
    await configuratorRunner.RunConfiguratorsAsync(cancellationToken);
}
```

## Related documentation

- [Configuration](configuration.md)
- [Index Management](index-management.md)
- [Database Migrations](migrations.md)
- [Message Queues](queues.md)
- [Event Store](event-store.md)
- [Tamper Evidence](tamper-evidence.md)
- [Transactional Outbox](transactional-outbox.md)
- [GridFS](gridfs.md)
