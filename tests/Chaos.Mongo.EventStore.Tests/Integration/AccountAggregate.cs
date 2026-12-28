// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Tests.Integration;

using Chaos.Mongo.EventStore.Errors;
using MongoDB.Bson.Serialization.Attributes;

/// <summary>
/// An account that rejects overdrafts, so tests can check that rules are enforced against the current state.
/// </summary>
public class AccountAggregate : Aggregate
{
    public Int64 Balance { get; set; }
}

/// <summary>
/// An account subtype no store is registered for. A read model stored as this type is loaded as this type.
/// </summary>
public class SavingsAccountAggregate : AccountAggregate { }

public class AccountChangedEvent : Event<AccountAggregate>
{
    public Int64 Amount { get; set; }

    /// <summary>
    /// A callback invoked whenever the event is executed, before it changes the aggregate.
    /// </summary>
    [BsonIgnore]
    public Action? OnExecute { get; set; }

    public static AccountChangedEvent Create(Guid aggregateId, Int64 amount, Int64 version = 0)
        => new()
        {
            Id = Guid.NewGuid(),
            AggregateId = aggregateId,
            Version = version,
            Amount = amount
        };

    public override void Execute(AccountAggregate aggregate)
    {
        OnExecute?.Invoke();
        if (aggregate.Balance + Amount < 0)
        {
            throw new MongoEventValidationException("The account must not be overdrawn.");
        }

        aggregate.Balance += Amount;
    }
}

public class AccountReferencedEvent : ObservationalEvent<AccountAggregate> { }
