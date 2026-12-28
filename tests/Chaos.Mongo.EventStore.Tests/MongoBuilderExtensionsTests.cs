// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Tests;

using Chaos.Mongo.Configuration;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using NUnit.Framework;

public class MongoBuilderExtensionsTests
{
    [Test]
    public void WithEventStore_CollidingCollectionNames_ThrowsInvalidOperationException()
    {
        var services = new ServiceCollection();
        var builder = new MongoBuilder(services);

        builder.WithEventStore<TestAggregate>(es => es.WithEvent<TestCreatedEvent>());

        var act = () => builder.WithEventStore<OtherAggregate>(es => es.WithEvent<OtherCreatedEvent>()
                                                                       .WithCollectionPrefix(nameof(TestAggregate)));

        act.Should().Throw<InvalidOperationException>()
           .WithMessage($"*{nameof(TestAggregate)}*{nameof(OtherAggregate)}*both resolve to the collection '{nameof(TestAggregate)}'*");
    }

    [Test]
    public void WithEventStore_CollidingSameSimpleNameAggregates_ThrowsWithDistinguishableTypeIdentities()
    {
        var services = new ServiceCollection();
        var builder = new MongoBuilder(services);

        builder.WithEventStore<Billing.Order>(es => es.WithEvent<Billing.OrderCreatedEvent>());

        var act = () => builder.WithEventStore<Shipping.Order>(es => es.WithEvent<Shipping.OrderCreatedEvent>());

        act.Should().Throw<InvalidOperationException>()
           .WithMessage($"*{typeof(Billing.Order).FullName}*{typeof(Shipping.Order).FullName}*both resolve to the collection " +
                        $"'{nameof(Billing.Order)}'*");
    }

    [Test]
    public void WithEventStore_DuplicateRegistration_ThrowsInvalidOperationException()
    {
        var services = new ServiceCollection();
        var builder = new MongoBuilder(services);

        builder.WithEventStore<TestAggregate>(es => es.WithEvent<TestCreatedEvent>());

        var act = () => builder.WithEventStore<TestAggregate>(es => es.WithEvent<TestCreatedEvent>());

        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*TestAggregate*already registered*");
    }

    [Test]
    public void WithEventStore_EventStoreAndRepository_AreScopedServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMongoHelper>(new FakeMongoHelper());
        var builder = new MongoBuilder(services);

        builder.WithEventStore<TestAggregate>(es => es.WithEvent<TestCreatedEvent>());

        using var sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true
        });
        using var firstScope = sp.CreateScope();
        using var secondScope = sp.CreateScope();

        sp.Invoking(provider => provider.GetRequiredService<IEventStore<TestAggregate>>())
          .Should().Throw<InvalidOperationException>().WithMessage("*scoped*");
        sp.Invoking(provider => provider.GetRequiredService<IAggregateRepository<TestAggregate>>())
          .Should().Throw<InvalidOperationException>().WithMessage("*scoped*");
        firstScope.ServiceProvider.GetRequiredService<IEventStore<TestAggregate>>()
                  .Should().BeSameAs(firstScope.ServiceProvider.GetRequiredService<IEventStore<TestAggregate>>())
                  .And.NotBeSameAs(secondScope.ServiceProvider.GetRequiredService<IEventStore<TestAggregate>>());
        firstScope.ServiceProvider.GetRequiredService<IAggregateRepository<TestAggregate>>()
                  .Should().BeSameAs(firstScope.ServiceProvider.GetRequiredService<IAggregateRepository<TestAggregate>>())
                  .And.NotBeSameAs(secondScope.ServiceProvider.GetRequiredService<IAggregateRepository<TestAggregate>>());
    }

    [Test]
    public void WithEventStore_NegativeMaxAppendRetries_ThrowsInvalidOperationException()
    {
        var services = new ServiceCollection();
        var builder = new MongoBuilder(services);

        var act = () => builder.WithEventStore<TestAggregate>(es =>
        {
            es.WithEvent<TestCreatedEvent>();
            es.Options.MaxAppendRetries = -1;
        });

        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*append retries*TestAggregate*must not be negative*");
    }

    [Test]
    public void WithEventStore_NoEventTypesRegistered_ThrowsInvalidOperationException()
    {
        var services = new ServiceCollection();
        var builder = new MongoBuilder(services);

        var act = () => builder.WithEventStore<TestAggregate>(_ => { });

        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*at least one event type*TestAggregate*");
    }

    [Test]
    public void WithEventStore_NonCollidingAggregates_RegistersBothEventStores()
    {
        var services = new ServiceCollection();
        var builder = new MongoBuilder(services);

        builder.WithEventStore<TestAggregate>(es => es.WithEvent<TestCreatedEvent>());
        builder.WithEventStore<OtherAggregate>(es => es.WithEvent<OtherCreatedEvent>());

        services.Any(s => s.ServiceType == typeof(IEventStore<TestAggregate>)).Should().BeTrue();
        services.Any(s => s.ServiceType == typeof(IEventStore<OtherAggregate>)).Should().BeTrue();
    }

    [Test]
    public void WithEventStore_NullBuilder_ThrowsArgumentNullException()
    {
        MongoBuilder builder = null!;

        var act = () => builder.WithEventStore<TestAggregate>(_ => { });

        act.Should().Throw<ArgumentNullException>().WithParameterName("builder");
    }

    [Test]
    public void WithEventStore_NullConfigure_ThrowsArgumentNullException()
    {
        var services = new ServiceCollection();
        var builder = new MongoBuilder(services);

        var act = () => builder.WithEventStore<TestAggregate>(null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("configure");
    }

    [Test]
    public void WithEventStore_RegistersAggregateRepository()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMongoHelper>(new FakeMongoHelper());
        var builder = new MongoBuilder(services);

        builder.WithEventStore<TestAggregate>(es => es.WithEvent<TestCreatedEvent>());

        var sp = services.BuildServiceProvider();
        var repository = sp.GetService<IAggregateRepository<TestAggregate>>();

        repository.Should().NotBeNull();
        repository.Should().BeOfType<MongoAggregateRepository<TestAggregate>>();
    }

    [Test]
    public void WithEventStore_RegistersConfigurator()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMongoHelper>(new FakeMongoHelper());
        var builder = new MongoBuilder(services);

        builder.WithEventStore<TestAggregate>(es => es.WithEvent<TestCreatedEvent>());

        var sp = services.BuildServiceProvider();
        var configurators = sp.GetServices<IMongoConfigurator>().ToList();

        configurators.Should().ContainSingle(c => c is MongoEventStoreConfigurator<TestAggregate>);
    }

    [Test]
    public void WithEventStore_RegistersEventStore()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMongoHelper>(new FakeMongoHelper());
        var builder = new MongoBuilder(services);

        builder.WithEventStore<TestAggregate>(es => es.WithEvent<TestCreatedEvent>());

        var sp = services.BuildServiceProvider();
        var eventStore = sp.GetService<IEventStore<TestAggregate>>();

        eventStore.Should().NotBeNull();
        eventStore.Should().BeOfType<MongoEventStore<TestAggregate>>();
    }

    [Test]
    public void WithEventStore_RegistersOptions()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMongoHelper>(new FakeMongoHelper());
        var builder = new MongoBuilder(services);

        builder.WithEventStore<TestAggregate>(es => es
                                                    .WithBulkWriteOptimization()
                                                    .WithCollectionPrefix("MyPrefix")
                                                    .WithEvent<TestCreatedEvent>("Created"));

        var sp = services.BuildServiceProvider();
        var options = sp.GetService<MongoEventStoreOptions<TestAggregate>>();

        options.Should().NotBeNull();
        options.BulkWriteOptimizationEnabled.Should().BeTrue();
        options.CollectionPrefix.Should().Be("MyPrefix");
        options.EventTypes.Should().ContainKey(typeof(TestCreatedEvent));
    }

    [Test]
    public void WithEventStore_SeveralStores_RegisterOneScopedMultiEventStreamAppender()
    {
        var services = new ServiceCollection();
        var builder = new MongoBuilder(services);

        builder.WithEventStore<TestAggregate>(es => es.WithEvent<TestCreatedEvent>())
               .WithEventStore<OtherAggregate>(es => es.WithEvent<OtherCreatedEvent>());

        services.Where(s => s.ServiceType == typeof(IMultiEventStreamAppender))
                .Should().ContainSingle().Which.Lifetime.Should().Be(ServiceLifetime.Scoped);
    }

    [Test]
    public void WithEventStore_ReturnsSameBuilder()
    {
        var services = new ServiceCollection();
        var builder = new MongoBuilder(services);

        var result = builder.WithEventStore<TestAggregate>(es => es.WithEvent<TestCreatedEvent>());

        result.Should().BeSameAs(builder);
    }

    private static class Billing
    {
        public sealed class Order : IAggregate
        {
            public DateTime CreatedUtc { get; set; }
            public Guid Id { get; set; }
            public Int64 Revision { get; set; }
            public Int64 Version { get; set; }
        }

        public sealed class OrderCreatedEvent : Event<Order>
        {
            public override void Execute(Order aggregate) { }
        }
    }

    private static class Shipping
    {
        public sealed class Order : IAggregate
        {
            public DateTime CreatedUtc { get; set; }
            public Guid Id { get; set; }
            public Int64 Revision { get; set; }
            public Int64 Version { get; set; }
        }

        public sealed class OrderCreatedEvent : Event<Order>
        {
            public override void Execute(Order aggregate) { }
        }
    }

    private sealed class FakeMongoHelper : IMongoHelper
    {
        public IMongoClient Client => throw new NotImplementedException();
        public IMongoDatabase Database => throw new NotImplementedException();

        public IMongoCollection<TDocument> GetCollection<TDocument>(MongoCollectionSettings? settings = null)
            => throw new NotImplementedException();

        public Task<IMongoLock?> TryAcquireLockAsync(String lockName, TimeSpan? leaseTime = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }

    private sealed class OtherAggregate : IAggregate
    {
        public DateTime CreatedUtc { get; set; }
        public Guid Id { get; set; }
        public Int64 Revision { get; set; }
        public Int64 Version { get; set; }
    }

    private sealed class OtherCreatedEvent : Event<OtherAggregate>
    {
        public override void Execute(OtherAggregate aggregate) { }
    }

    private sealed class TestAggregate : IAggregate
    {
        public DateTime CreatedUtc { get; set; }
        public Guid Id { get; set; }
        public Int64 Revision { get; set; }
        public Int64 Version { get; set; }
    }

    private sealed class TestCreatedEvent : Event<TestAggregate>
    {
        public override void Execute(TestAggregate aggregate) { }
    }
}
