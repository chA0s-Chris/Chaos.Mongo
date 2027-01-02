// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Outbox.Tests;

using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using NUnit.Framework;

public class OutboxFailedMessagesTests
{
    [Test]
    public async Task Constructor_NullArgument_ThrowsArgumentNullException()
    {
        // Arrange
        await using var serviceProvider = CreateServiceProvider(mongo => mongo.WithOutbox(Configure));
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var options = serviceProvider.GetRequiredService<OutboxOptions>();
        var logger = NullLogger<OutboxFailedMessages>.Instance;

        // Act
        var withoutHelper = () => new OutboxFailedMessages(null!, options, logger);
        var withoutOptions = () => new OutboxFailedMessages(helper, null!, logger);
        var withoutLogger = () => new OutboxFailedMessages(helper, options, null!);

        // Assert
        withoutHelper.Should().Throw<ArgumentNullException>().WithParameterName("mongoHelper");
        withoutOptions.Should().Throw<ArgumentNullException>().WithParameterName("options");
        withoutLogger.Should().Throw<ArgumentNullException>().WithParameterName("logger");
    }

    [TestCase(0)]
    [TestCase(-1)]
    public async Task ListAsync_LimitBelowOne_ThrowsArgumentOutOfRangeException(Int32 limit)
    {
        // Arrange
        await using var serviceProvider = CreateServiceProvider(mongo => mongo.WithOutbox(Configure));
        var failedMessages = serviceProvider.GetRequiredService<IOutboxFailedMessages>();

        // Act
        var act = () => failedMessages.ListAsync(limit: limit);

        // Assert
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("limit");
    }

    [Test]
    public async Task WithOutbox_DefaultAndTyped_RegistersOneSingletonPerOutbox()
    {
        // Arrange
        await using var serviceProvider = CreateServiceProvider(mongo => mongo
                                                                         .WithOutbox(Configure)
                                                                         .WithOutbox<FirstDestination>(o => Configure(o.WithCollectionName("First")))
                                                                         .WithOutbox<SecondDestination>(o => Configure(o.WithCollectionName("Second"))));

        // Act
        var original = serviceProvider.GetRequiredService<IOutboxFailedMessages>();
        var first = serviceProvider.GetRequiredService<IOutboxFailedMessages<FirstDestination>>();
        var second = serviceProvider.GetRequiredService<IOutboxFailedMessages<SecondDestination>>();

        // Assert
        first.Should().NotBeSameAs(second);
        first.Should().BeSameAs(serviceProvider.GetRequiredService<IOutboxFailedMessages<FirstDestination>>());
        serviceProvider.GetServices<IOutboxFailedMessages>().Should().ContainSingle().Which.Should().BeSameAs(original);
    }

    [Test]
    public async Task WithOutbox_OnlyTyped_DoesNotRegisterTheNonGenericService()
    {
        // Arrange
        await using var serviceProvider = CreateServiceProvider(mongo => mongo.WithOutbox<FirstDestination>(Configure));

        // Act
        var failedMessages = serviceProvider.GetService<IOutboxFailedMessages>();

        // Assert
        failedMessages.Should().BeNull();
    }

    private static void Configure(OutboxBuilder outbox) => outbox.WithPublisher<TestOutboxPublisher>().WithMessage<TestPayload>("TestPayload");

    private static ServiceProvider CreateServiceProvider(Action<MongoBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        configure.Invoke(services.AddMongo(MongoUrl.Create("mongodb://localhost"), "unused"));
        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true
        });
    }

    private sealed class FirstDestination;

    private sealed class SecondDestination;
}
