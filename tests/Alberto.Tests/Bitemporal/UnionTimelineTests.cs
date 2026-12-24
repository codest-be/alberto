#if NET11_0_OR_GREATER
using Alberto.Bitemporal;
using Xunit;

namespace Alberto.Tests.Bitemporal;

[EventType("bitemporal-union-rate-set")]
public sealed record UnionRateSet(decimal Rate, DateTimeOffset ValidFrom) : IEvent, IValidTime;

[EventType("bitemporal-union-rate-cleared")]
public sealed record UnionRateCleared(DateTimeOffset ValidFrom) : IEvent, IValidTime;

public union UnionRateEvent(UnionRateSet, UnionRateCleared) : IEvent;

public sealed record UnionRate
{
    public decimal Rate { get; init; }
}

public class UnionRateEvolver : Evolver<UnionRate>, IEvolve<UnionRate, UnionRateEvent>
{
    public UnionRate Apply(UnionRate state, UnionRateEvent @event) => @event switch
    {
        UnionRateSet set => state with { Rate = set.Rate },
        UnionRateCleared => state with { Rate = 0m },
    };
}

public class UnionTimelineTests
{
    private static readonly DateTimeOffset Jan1 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Feb1 = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Mar1 = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Timeline_Of_reads_the_valid_time_of_the_case_a_union_holds()
    {
        UnionRateEvent set = new UnionRateSet(10m, Jan1);
        UnionRateEvent cleared = new UnionRateCleared(Feb1);

        var timeline = Timeline.Of(new UnionRateEvolver(), Mar1, set, cleared);

        Assert.Equal(10m, timeline.At(Jan1).Rate);
        Assert.Equal(0m, timeline.At(Feb1).Rate);
        Assert.Equal(2, timeline.Phases.Count);
    }
}
#endif
