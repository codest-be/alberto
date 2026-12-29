using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Alberto.Bitemporal;
using Alberto.Results;
using Alberto.Testing;
using Xunit;

namespace Alberto.Tests.Bitemporal;

/// <summary>How a bi-temporal slice is specified with the ordinary Spec DSL.</summary>
public sealed class BitemporalSpecTests
{
    [EventType("bitemporal-spec-salary-set")]
    private sealed record SalarySet(Guid EmployeeId, decimal Amount, DateTimeOffset ValidFrom) : IEvent, IValidTime;

    private sealed record SalaryState
    {
        public decimal Amount { get; init; }
    }

    private sealed class SalaryEvolver : Evolver<SalaryState>, IEvolve<SalaryState, SalarySet>
    {
        public SalaryState Apply(SalaryState state, SalarySet e) => state with { Amount = e.Amount };
    }

    private static readonly Guid Employee = Guid.NewGuid();
    private static readonly DateTimeOffset Jan1 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Feb1 = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Mar1 = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    // A raise may not lower pay at the date it takes effect, whatever was recorded since.
    private static Decision Raise(Timeline<SalaryState> timeline, decimal amount, DateTimeOffset from) =>
        amount <= timeline.At(from).Amount
            ? Decision.Fail("not-a-raise", "The new salary is not higher than the salary in force then.")
            : Decision.Succeed(new SalarySet(Employee, amount, from));

    [Fact]
    public void A_decider_over_a_timeline_is_specified_with_Timeline_Of_and_a_stateless_spec()
    {
        var history = Timeline.Of(new SalaryEvolver(), Mar1,
            new SalarySet(Employee, 5000m, Jan1),
            new SalarySet(Employee, 4000m, Feb1));

        Spec.Stateless()
            .When(() => Raise(history, 4500m, Mar1))
            .ThenEvents(events => Assert.Equal(new SalarySet(Employee, 4500m, Mar1), Assert.Single(events)));

        Spec.Stateless()
            .When(() => Raise(history, 4500m, Jan1.AddDays(3)))
            .ThenFails("not-a-raise");
    }

    [Fact]
    public void Timeline_Of_folds_in_valid_time_order_however_the_events_are_listed()
    {
        var timeline = Timeline.Of(new SalaryEvolver(), Mar1,
            new SalarySet(Employee, 6000m, Feb1),
            new SalarySet(Employee, 5000m, Jan1));

        Assert.Equal(5000m, timeline.At(Jan1).Amount);
        Assert.Equal(6000m, timeline.At(Mar1).Amount);
    }

    [Fact]
    public void A_timeline_projection_is_specified_with_ProjectionSpec()
    {
        var projection = DeclareTimelineProjection.For<SalaryState>("salary-timelines")
            .Evolver(new SalaryEvolver())
            .On<SalarySet>(e => e.EmployeeId.ToString())
            .Build()
            .ToProjection(EventSerializer.FromRegistry(Registry()));

        ProjectionSpec.For(projection)
            .Given(new SalarySet(Employee, 6000m, Feb1))
            .When(new SalarySet(Employee, 5000m, Jan1)) // recorded late
            .ThenDocument(Employee.ToString(), document =>
            {
                Assert.Equal(5000m, document.ToTimeline().At(Jan1).Amount);
                Assert.Equal(6000m, document.ToTimeline().At(Mar1).Amount);
            });
    }

    private static IEventTypeRegistry Registry() =>
        EventTypeRegistry.CreateBuilder()
            .Add((JsonTypeInfo<SalarySet>)JsonSerializerOptions.Default.GetTypeInfo(typeof(SalarySet)),
                e => [new("employee", e.EmployeeId)])
            .Build();
}
