using System.Text.Json.Serialization;
using Alberto.Bitemporal;
using Alberto.Messaging;

namespace Alberto.AotSmoke;

// ---- events -------------------------------------------------------------------------------

[EventType(Id)]
public sealed record AccountOpened(
    [property: Tag("account")] string AccountId,
    string Owner) : IEvent
{
    public const string Id = "smoke-account-opened";
}

/// <summary>Current shape. Version 1 had no <see cref="Currency"/>; see <see cref="FundsDepositedV1"/>.</summary>
[EventType(Id, Version = 2)]
public sealed record FundsDeposited(
    [property: Tag("account")] string AccountId,
    decimal Amount,
    string Currency) : IEvent
{
    public const string Id = "smoke-funds-deposited";
}

/// <summary>Valid-time event: takes effect at <see cref="ValidFrom"/>, which may be before it is recorded.</summary>
[EventType(Id)]
public sealed record OverdraftLimitSet(
    [property: Tag("account")] string AccountId,
    decimal Limit,
    DateTimeOffset ValidFrom) : IEvent, IValidTime
{
    public const string Id = "smoke-overdraft-limit-set";
}

/// <summary>The v1 payload, only ever read as the input of the upcaster.</summary>
public sealed record FundsDepositedV1(string AccountId, decimal Amount);

[Message(Type, 1)]
public sealed record AccountOpenedMessage(string AccountId, string Owner)
{
    public const string Type = "smoke.account-opened";
}

// ---- commands and state -------------------------------------------------------------------

public sealed record OpenAccount(string AccountId, string Owner);

public sealed record Deposit(string AccountId, decimal Amount);

public sealed record SetOverdraftLimit(string AccountId, decimal Limit, DateTimeOffset ValidFrom);

public static class Projections
{
    public static readonly TimelineProjectionDeclaration<AccountState> AccountTimelines =
        DeclareTimelineProjection.For<AccountState>("account-timelines")
            .Evolver(new AccountEvolver())
            .On<AccountOpened>(e => e.AccountId)
            .On<FundsDeposited>(e => e.AccountId)
            .On<OverdraftLimitSet>(e => e.AccountId)
            .Build();
}

public sealed record AccountState
{
    public bool Opened { get; init; }
    public string? Owner { get; init; }
    public decimal Balance { get; init; }
    public string? Currency { get; init; }
    public decimal OverdraftLimit { get; init; }
}

// Partial, so its dispatch table is generated: no GetInterfaces, no Expression.Compile.
public sealed partial class AccountEvolver : Evolver<AccountState>,
    IEvolve<AccountState, AccountOpened>,
    IEvolve<AccountState, FundsDeposited>,
    IEvolve<AccountState, OverdraftLimitSet>
{
    public AccountState Apply(AccountState state, OverdraftLimitSet e)
        => state with { OverdraftLimit = e.Limit };

    public AccountState Apply(AccountState state, AccountOpened e)
        => state with { Opened = true, Owner = e.Owner };

    public AccountState Apply(AccountState state, FundsDeposited e)
        => state with { Balance = state.Balance + e.Amount, Currency = e.Currency };
}

// ---- the AOT wiring: a JSON context and a generated registry -------------------------------

// Case-insensitive to match the options EventSerializer uses on the reflection path.
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AccountOpened))]
[JsonSerializable(typeof(FundsDeposited))]
[JsonSerializable(typeof(FundsDepositedV1))]
[JsonSerializable(typeof(AccountOpenedMessage))]
[JsonSerializable(typeof(OverdraftLimitSet))]
// A timeline projection's stored document, so its store needs no reflection either.
[JsonSerializable(typeof(TimelineDocument<AccountState>))]
internal sealed partial class SmokeJsonContext : JsonSerializerContext;

// Registry is emitted by Alberto's source generator: every [EventType] above, tags read by code.
[AlbertoEventRegistry(typeof(SmokeJsonContext))]
internal static partial class SmokeEvents;
