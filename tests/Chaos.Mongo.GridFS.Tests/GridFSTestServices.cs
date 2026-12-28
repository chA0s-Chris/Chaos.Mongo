// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests;

using Chaos.Mongo.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

/// <summary>
/// Builds service providers with Chaos.Mongo and GridFS for tests.
/// </summary>
public static class GridFSTestServices
{
    /// <summary>
    /// The connection string of unit tests, which never send a command.
    /// </summary>
    public const String UnusedConnectionString = "mongodb://localhost:27017";

    /// <summary>
    /// Builds a service provider for <paramref name="databaseName"/> with GridFS registered by
    /// <paramref name="configure"/>.
    /// </summary>
    public static ServiceProvider Create(String connectionString,
                                         String databaseName,
                                         Action<GridFSBuilder>? configure = null,
                                         CommandRecorder? recorder = null,
                                         Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        configureServices?.Invoke(services);
        services.AddMongo(MongoUrl.Create(connectionString), databaseName, options =>
                {
                    options.RunConfiguratorsOnStartup = false;
                    if (recorder is not null)
                        options.ConfigureClientSettings = recorder.Attach;
                })
                .WithGridFS(configure);
        return services.BuildServiceProvider();
    }
}
