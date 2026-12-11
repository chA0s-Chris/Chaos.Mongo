// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo;

using Chaos.Mongo.Configuration;
using Chaos.Mongo.Migrations;
using Chaos.Mongo.Queues;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

/// <summary>
/// Extension methods for configuring MongoDB services in an <see cref="IServiceCollection"/>.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds MongoDB services to the service collection with optional configuration.
    /// </summary>
    /// <param name="services">The service collection to add MongoDB services to.</param>
    /// <param name="configure">Optional action to configure <see cref="MongoOptions"/>.</param>
    /// <returns>A <see cref="MongoBuilder"/> for configuring MongoDB services.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> is null.</exception>
    public static MongoBuilder AddMongo(this IServiceCollection services, Action<MongoOptions>? configure = null)
    {
        var builder = services.AddOptions<MongoOptions>();

        if (configure is not null)
        {
            services.Configure(configure);
        }

        return services.AddMongoInternal(builder);
    }

    /// <summary>
    /// Adds MongoDB services to the service collection and configures <see cref="MongoOptions"/> using services from
    /// the dependency-injection container.
    /// </summary>
    /// <remarks>
    /// The action is invoked when the options are first resolved and receives the root service provider.
    /// See <see cref="MongoBuilder.ConfigureOptions"/> for details.
    /// </remarks>
    /// <param name="services">The service collection to add MongoDB services to.</param>
    /// <param name="configure">The action that configures <see cref="MongoOptions"/> using the service provider.</param>
    /// <returns>A <see cref="MongoBuilder"/> for configuring MongoDB services.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> or <paramref name="configure"/> is null.</exception>
    public static MongoBuilder AddMongo(this IServiceCollection services, Action<IServiceProvider, MongoOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        return services.AddMongo().ConfigureOptions(configure);
    }

    /// <summary>
    /// Adds MongoDB services to the service collection using configuration from an <see cref="IConfiguration"/> section.
    /// </summary>
    /// <param name="services">The service collection to add MongoDB services to.</param>
    /// <param name="configuration">The configuration instance containing MongoDB settings.</param>
    /// <param name="sectionName">The name of the configuration section containing MongoDB options.</param>
    /// <returns>A <see cref="MongoBuilder"/> for configuring MongoDB services.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/>, <paramref name="configuration"/>, or <paramref name="sectionName"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="sectionName"/> is empty or whitespace.</exception>
    public static MongoBuilder AddMongo(this IServiceCollection services, IConfiguration configuration, String sectionName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        var builder = services.AddOptions<MongoOptions>();
        builder.Bind(configuration.GetSection(sectionName));

        return services.AddMongoInternal(builder);
    }


    /// <summary>
    /// Adds MongoDB services to the service collection using a connection string.
    /// </summary>
    /// <param name="services">The service collection to add MongoDB services to.</param>
    /// <param name="connectionString">The MongoDB connection string.</param>
    /// <param name="databaseName">
    /// Optional database name to use. If not specified, the database name from the connection
    /// string is used.
    /// </param>
    /// <param name="configure">Optional action to configure additional <see cref="MongoOptions"/>.</param>
    /// <returns>A <see cref="MongoBuilder"/> for configuring MongoDB services.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> or <paramref name="connectionString"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="connectionString"/> is empty or whitespace.</exception>
    public static MongoBuilder AddMongo(this IServiceCollection services, String connectionString, String? databaseName = null, Action<MongoOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        return services.AddMongo(options =>
        {
            options.Url = new MongoUrl(connectionString);
            options.DefaultDatabase = databaseName;
            configure?.Invoke(options);
        });
    }

    /// <summary>
    /// Adds MongoDB services to the service collection using a connection string and configures
    /// <see cref="MongoOptions"/> using services from the dependency-injection container.
    /// </summary>
    /// <remarks>
    /// <see cref="MongoOptions.Url"/> and <see cref="MongoOptions.DefaultDatabase"/> are set before
    /// <paramref name="configure"/> is invoked. The action is invoked when the options are first resolved and receives
    /// the root service provider. See <see cref="MongoBuilder.ConfigureOptions"/> for details.
    /// </remarks>
    /// <param name="services">The service collection to add MongoDB services to.</param>
    /// <param name="connectionString">The MongoDB connection string.</param>
    /// <param name="databaseName">
    /// The database name to use, or <c>null</c> to use the database name from the connection string.
    /// </param>
    /// <param name="configure">The action that configures <see cref="MongoOptions"/> using the service provider.</param>
    /// <returns>A <see cref="MongoBuilder"/> for configuring MongoDB services.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/>, <paramref name="connectionString"/>, or <paramref name="configure"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="connectionString"/> is empty or whitespace.</exception>
    public static MongoBuilder AddMongo(this IServiceCollection services,
                                        String connectionString,
                                        String? databaseName,
                                        Action<IServiceProvider, MongoOptions> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(configure);

        return services.AddMongo(connectionString, databaseName).ConfigureOptions(configure);
    }

    /// <summary>
    /// Adds MongoDB services to the service collection using a MongoDB URL.
    /// </summary>
    /// <param name="services">The service collection to add MongoDB services to.</param>
    /// <param name="url">The MongoDB URL.</param>
    /// <param name="databaseName">Optional database name to use. If not specified, the database name from the URL is used.</param>
    /// <param name="configure">Optional action to configure additional <see cref="MongoOptions"/>.</param>
    /// <returns>A <see cref="MongoBuilder"/> for configuring MongoDB services.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> or <paramref name="url"/> is null.</exception>
    public static MongoBuilder AddMongo(this IServiceCollection services, MongoUrl url, String? databaseName = null, Action<MongoOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(url);

        return services.AddMongo(options =>
        {
            options.Url = url;
            options.DefaultDatabase = databaseName;
            configure?.Invoke(options);
        });
    }

    /// <summary>
    /// Adds MongoDB services to the service collection using a MongoDB URL and configures <see cref="MongoOptions"/>
    /// using services from the dependency-injection container.
    /// </summary>
    /// <remarks>
    /// <see cref="MongoOptions.Url"/> and <see cref="MongoOptions.DefaultDatabase"/> are set before
    /// <paramref name="configure"/> is invoked. The action is invoked when the options are first resolved and receives
    /// the root service provider. See <see cref="MongoBuilder.ConfigureOptions"/> for details.
    /// </remarks>
    /// <param name="services">The service collection to add MongoDB services to.</param>
    /// <param name="url">The MongoDB URL.</param>
    /// <param name="databaseName">The database name to use, or <c>null</c> to use the database name from the URL.</param>
    /// <param name="configure">The action that configures <see cref="MongoOptions"/> using the service provider.</param>
    /// <returns>A <see cref="MongoBuilder"/> for configuring MongoDB services.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/>, <paramref name="url"/>, or <paramref name="configure"/> is null.</exception>
    public static MongoBuilder AddMongo(this IServiceCollection services,
                                        MongoUrl url,
                                        String? databaseName,
                                        Action<IServiceProvider, MongoOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(configure);

        return services.AddMongo(url, databaseName).ConfigureOptions(configure);
    }

    internal static IServiceCollection AddMongoQueue(this IServiceCollection services)
    {
        services.TryAddSingleton<IMongoQueueCollectionNameGenerator, MongoQueueCollectionNameGenerator>();
        services.TryAddSingleton<IMongoQueuePayloadHandlerFactory, MongoQueuePayloadHandlerFactory>();
        services.TryAddSingleton<IMongoQueuePayloadPrioritizer, MongoQueuePayloadPrioritizer>();
        services.TryAddSingleton<IMongoQueueSubscriptionFactory, MongoQueueSubscriptionFactory>();
        services.TryAddSingleton<IMongoQueuePublisher, MongoQueuePublisher>();
        return services;
    }

    private static MongoBuilder AddMongoInternal(this IServiceCollection services, OptionsBuilder<MongoOptions> builder)
    {
        MongoSerializationSetup.RegisterClassMaps();

        services.AddSingleton<IValidateOptions<MongoOptions>, MongoOptionsValidation>();
        builder.ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IMongoClientSettingsFactory, MongoClientSettingsFactory>();
        services.TryAddSingleton<IMongoConnectionFactory, MongoConnectionFactory>();
        services.AddSingleton<IMongoConnection>(serviceProvider =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<MongoOptions>>().Value;
            var url = options.Url ?? throw new InvalidOperationException("MongoOptions.Url is not configured");

            var factory = serviceProvider.GetRequiredService<IMongoConnectionFactory>();
            return factory.CreateConnection(url, options.DefaultDatabase);
        });

        services.AddSingleton<ICollectionTypeMap, CollectionTypeMap>();
        services.AddSingleton<IMongoHelper, MongoHelper>();

        services.AddTransient<IMongoConfiguratorRunner, MongoConfiguratorRunner>();
        services.AddTransient<IMongoMigrationRunner, MongoMigrationRunner>();

        services.AddHostedService<MongoHostedService>(); // only registered once even if called for multiple queues

        return new MongoBuilder(services);
    }
}
