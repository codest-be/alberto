using Microsoft.Extensions.DependencyInjection;

namespace Alberto.Bitemporal;

/// <summary>Opts one Alberto module in to bi-temporal reads.</summary>
public static class BitemporalModuleBuilderExtensions
{
    /// <summary>
    /// Registers a <see cref="Timelines"/> reader under this module's key, so its boundaries can be
    /// read over valid time and its commands loaded with <c>LoadAsOf</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Nothing about storage changes: no migration, no store imprint. An event without
    /// <see cref="IValidTime"/> is valid from when it was recorded, so a module with existing history
    /// can opt in, and opt out again, at any time.
    /// </para>
    /// <para>
    /// Requires the module's events to be declared (<c>WithEventsFrom</c> or <c>WithEvents</c>),
    /// which registers the serializer the reader deserializes through. A module that did not opt in
    /// has no <see cref="Timelines"/> to resolve, so temporal reads against it fail at resolution.
    /// </para>
    /// </remarks>
    /// <param name="builder">The module.</param>
    /// <param name="configure">Optional settings, such as <see cref="BitemporalOptions.TieBreakByDecisionTime"/>.</param>
    public static AlbertoModuleBuilder WithBitemporal(
        this AlbertoModuleBuilder builder,
        Action<BitemporalOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new BitemporalOptions();
        configure?.Invoke(options);

        return builder.Register(context =>
        {
            var key = context.ModuleKey;
            context.Services.AddKeyedSingleton(key, options);
            context.Services.AddKeyedScoped(key, (sp, _) => new Timelines(
                sp.GetRequiredKeyedService<IEventStore>(key),
                sp.GetKeyedService<EventSerializer>(key)
                    ?? throw new InvalidOperationException(
                        $"Alberto module '{key}' enables bi-temporal reads but declares no events. " +
                        "Call .WithEventsFrom(...) or .WithEvents(registry) on the module."),
                options));
        });
    }
}
