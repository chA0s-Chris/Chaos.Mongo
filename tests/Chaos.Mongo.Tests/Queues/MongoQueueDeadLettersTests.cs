// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Tests.Queues;

using Chaos.Mongo.Queues;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using NUnit.Framework;

public class MongoQueueDeadLettersTests
{
    [Test]
    public async Task Constructor_NullArgument_ThrowsArgumentNullException()
    {
        // Arrange
        await using var serviceProvider = CreateServiceProvider();
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var definition = serviceProvider.GetRequiredService<IMongoQueue<FirstPayload>>().QueueDefinition;
        var logger = NullLogger<MongoQueueDeadLetters<FirstPayload>>.Instance;

        // Act
        var withoutHelper = () => new MongoQueueDeadLetters<FirstPayload>(null!, definition, logger);
        var withoutDefinition = () => new MongoQueueDeadLetters<FirstPayload>(helper, null!, logger);
        var withoutLogger = () => new MongoQueueDeadLetters<FirstPayload>(helper, definition, null!);

        // Assert
        withoutHelper.Should().Throw<ArgumentNullException>().WithParameterName("mongoHelper");
        withoutDefinition.Should().Throw<ArgumentNullException>().WithParameterName("queueDefinition");
        withoutLogger.Should().Throw<ArgumentNullException>().WithParameterName("logger");
    }

    [TestCase(0)]
    [TestCase(-1)]
    public async Task ListAsync_LimitBelowOne_ThrowsArgumentOutOfRangeException(Int32 limit)
    {
        // Arrange
        await using var serviceProvider = CreateServiceProvider();
        var deadLetters = serviceProvider.GetRequiredService<IMongoQueueDeadLetters<FirstPayload>>();

        // Act
        var act = () => deadLetters.ListAsync(limit: limit);

        // Assert
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("limit");
    }

    [Test]
    public async Task WithQueue_GeneratedCollectionName_DeadLettersUseTheDefinitionOfTheQueue()
    {
        // Arrange
        await using var serviceProvider = CreateServiceProvider();

        // Act
        var queue = serviceProvider.GetRequiredService<IMongoQueue<FirstPayload>>();
        var deadLetters = serviceProvider.GetRequiredService<IMongoQueueDeadLetters<FirstPayload>>();

        // Assert
        deadLetters.QueueDefinition.Should().BeSameAs(queue.QueueDefinition);
        deadLetters.QueueDefinition.CollectionName.Should().NotBeEmpty();
    }

    [Test]
    public async Task WithQueue_SeveralQueues_RegistersOneDeadLetterServicePerQueue()
    {
        // Arrange
        await using var serviceProvider = CreateServiceProvider();

        // Act
        var all = serviceProvider.GetServices<IMongoQueueDeadLetters>().ToList();

        // Assert
        all.Should().HaveCount(2);
        all.Should().Contain(serviceProvider.GetRequiredService<IMongoQueueDeadLetters<FirstPayload>>());
        all.Should().Contain(serviceProvider.GetRequiredService<IMongoQueueDeadLetters<SecondPayload>>());
        all.Select(x => x.QueueDefinition.PayloadType).Should().BeEquivalentTo([typeof(FirstPayload), typeof(SecondPayload)]);
    }

    private static ServiceProvider CreateServiceProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMongo(MongoUrl.Create("mongodb://localhost"), "unused")
                .WithQueue<FirstPayload>(queue => queue.WithPayloadHandler<PassivePayloadHandler>())
                .WithQueue<SecondPayload>(queue => queue.WithPayloadHandler<PassivePayloadHandler>().WithCollectionName("second-queue"));
        return services.BuildServiceProvider();
    }

    public sealed class FirstPayload;

    public sealed class SecondPayload;

    private sealed class PassivePayloadHandler : IMongoQueuePayloadHandler<FirstPayload>, IMongoQueuePayloadHandler<SecondPayload>
    {
        public Task HandlePayloadAsync(FirstPayload payload, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task HandlePayloadAsync(SecondPayload payload, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
