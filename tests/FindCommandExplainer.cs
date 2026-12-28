// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.TestSupport;

using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using System.Collections.Concurrent;

/// <summary>
/// Records the <c>find</c> commands a client sends and explains them, so an index test checks the query the library
/// really runs instead of a copy of it.
/// </summary>
public sealed class FindCommandExplainer
{
    /// <summary>
    /// The options of a recorded command that determine its query plan. The rest, such as the session, belongs to the
    /// recorded execution and cannot be sent again.
    /// </summary>
    private static readonly String[] PlanRelevantElements = ["find", "filter", "sort", "projection", "limit", "singleBatch", "hint", "collation"];

    private readonly ConcurrentQueue<BsonDocument> _commands = new();

    /// <summary>
    /// Starts recording the commands of every client created from <paramref name="settings"/>.
    /// </summary>
    public void Attach(MongoClientSettings settings)
        => settings.ClusterConfigurator = cluster => cluster.Subscribe<CommandStartedEvent>(started =>
        {
            if (started.CommandName == "find")
            {
                _commands.Enqueue(started.Command.DeepClone().AsBsonDocument);
            }
        });

    /// <summary>
    /// Forgets the commands recorded so far.
    /// </summary>
    public void Clear() => _commands.Clear();

    /// <summary>
    /// Explains the only <c>find</c> command recorded since the last <see cref="Clear"/>.
    /// </summary>
    public async Task<FindCommandPlan> ExplainSingleAsync(IMongoDatabase database)
    {
        var command = _commands.Single();
        var explain = new BsonDocument
        {
            { "explain", new BsonDocument(command.Elements.Where(element => PlanRelevantElements.Contains(element.Name))) },
            { "verbosity", "executionStats" }
        };
        var explanation = await database.RunCommandAsync<BsonDocument>(explain);
        var winningPlan = explanation["queryPlanner"]["winningPlan"];
        return new FindCommandPlan(Collect(winningPlan, "stage"),
                                   Collect(winningPlan, "indexName"),
                                   explanation["executionStats"]["totalKeysExamined"].ToInt64(),
                                   command.GetValue("projection", null)?.AsBsonDocument);
    }

    private static IReadOnlyList<String> Collect(BsonValue value, String name)
        => value switch
        {
            BsonDocument document => document.Elements
                                             .SelectMany(element => element.Name == name && element.Value.IsString
                                                             ? [element.Value.AsString]
                                                             : Collect(element.Value, name))
                                             .ToList(),
            BsonArray array => array.SelectMany(item => Collect(item, name)).ToList(),
            _ => []
        };
}

/// <summary>
/// The parts of a query and its plan that index tests check.
/// </summary>
/// <param name="Stages">The names of all stages of the winning plan.</param>
/// <param name="Indexes">The names of the indexes the winning plan scans.</param>
/// <param name="KeysExamined">The number of index keys the execution read.</param>
/// <param name="Projection">The projection the client sent, or <c>null</c> if the server returns whole documents.</param>
public sealed record FindCommandPlan(IReadOnlyList<String> Stages, IReadOnlyList<String> Indexes, Int64 KeysExamined, BsonDocument? Projection);
