using Alberto.Commands;

namespace Alberto.Bitemporal;

/// <summary>Loads a command's boundary as a <see cref="Timeline{TState}"/>.</summary>
public static class BitemporalPipelineExtensions
{
    /// <summary>
    /// Reads the boundary as a timeline and captures the position it was read at, exactly as
    /// <c>Load</c> does, so <c>Commit</c> is checked against the same DCB condition.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The load always sees the whole log, never a <see cref="KnownAt"/> cut: a decision committed
    /// under a boundary must have seen every fact in it, or the consistency check would bless a
    /// decision that ignored newer ones. Valid time is the decider's choice instead: decide on
    /// <c>timeline.At(command.EffectiveFrom)</c> for a retroactive command, or on
    /// <see cref="Timeline{TState}.Final"/> for everything known.
    /// </para>
    /// <para>
    /// The consistency check is unchanged and positional. A correction dated last year, appended
    /// today, is a new fact to it like any other.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// store.Handle(new RaiseSalary(employeeId, 10_300m, effective: jan1))
    ///     .LoadAsOf(timelines, cmd => Employee.Boundary(cmd.EmployeeId), new EmployeeEvolver())
    ///     .Decide((cmd, timeline) => Employee.Decide(cmd, timeline.At(cmd.Effective)))
    ///     .Commit(ct);
    /// </code>
    /// </example>
    public static BoundPipeline<TCommand, Timeline<TState>> LoadAsOf<TCommand, TState>(
        this CommandPipeline<TCommand> pipeline,
        Timelines timelines,
        Func<TCommand, DcbQuery> boundary,
        Evolver<TState> evolver)
        where TState : new()
    {
        ArgumentNullException.ThrowIfNull(timelines);
        ArgumentNullException.ThrowIfNull(boundary);
        ArgumentNullException.ThrowIfNull(evolver);

        return pipeline.LoadUnder(async (command, cancellationToken) =>
        {
            var query = boundary(command);
            var (timeline, position) = await timelines.ReadWithPositionAsync(
                query, evolver, KnownAt.Everything, cancellationToken);
            return (timeline, query, position);
        });
    }

    /// <inheritdoc cref="LoadAsOf{TCommand, TState}(CommandPipeline{TCommand}, Timelines, Func{TCommand, DcbQuery}, Evolver{TState})"/>
    public static BoundPipeline<TCommand, Timeline<TState>> LoadAsOf<TCommand, TState>(
        this CommandPipeline<TCommand> pipeline,
        Timelines timelines,
        DcbQuery boundary,
        Evolver<TState> evolver)
        where TState : new() =>
        pipeline.LoadAsOf(timelines, _ => boundary, evolver);
}
