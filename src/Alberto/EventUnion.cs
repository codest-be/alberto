using System.Diagnostics.CodeAnalysis;
using System.Reflection;
#if NET11_0_OR_GREATER
using System.Runtime.CompilerServices;
#endif

namespace Alberto;

/// <summary>
/// The one place Alberto knows about C# union types. A union that implements <see cref="IEvent"/>
/// is never an event type of its own: a union <em>value</em> stands for the case it holds, and a
/// union <em>handler type</em> stands for all of its cases. Unions need .NET 11; on earlier
/// targets every method here treats every type as an ordinary event.
/// </summary>
internal static class EventUnion
{
    /// <summary>What a registration point has to keep under trimming: a union's cases are its constructors.</summary>
    /// <remarks>
    /// Nothing before .NET 11, so a consumer's own generic wrapper gets no trim warning for a feature
    /// that target does not have.
    /// </remarks>
    internal const DynamicallyAccessedMemberTypes Members =
#if NET11_0_OR_GREATER
        DynamicallyAccessedMemberTypes.PublicConstructors;
#else
        DynamicallyAccessedMemberTypes.None;
#endif

    internal static bool IsUnion(Type type)
#if NET11_0_OR_GREATER
        => typeof(IUnion).IsAssignableFrom(type);
#else
        => false;
#endif

    /// <summary>The case a union value holds; any other event unchanged.</summary>
    /// <exception cref="InvalidOperationException">The union holds nothing, or something that is not an event.</exception>
    [return: NotNullIfNotNull(nameof(@event))]
    internal static IEvent? Unwrap(IEvent? @event)
    {
#if NET11_0_OR_GREATER
        if (@event is IUnion union)
            return union.Value as IEvent ?? throw new InvalidOperationException(
                union.Value is null
                    ? $"Union '{@event.GetType().Name}' holds no value, so there is no event in it. " +
                      "This is what an uninitialized (default) union looks like."
                    : $"Union '{@event.GetType().Name}' holds a '{union.Value.GetType().Name}', " +
                      $"which does not implement {nameof(IEvent)}.");
#endif
        return @event;
    }

    internal static List<IEvent> UnwrapAll(IEnumerable<IEvent> events) => events.Select(e => Unwrap(e)).ToList();

    /// <summary>The event types <paramref name="type"/> stands for: its cases if it is a union, otherwise itself.</summary>
    /// <exception cref="InvalidOperationException">A case of the union is not an event.</exception>
    internal static IReadOnlyList<Type> CaseTypes([DynamicallyAccessedMembers(Members)] Type type)
    {
        if (!IsUnion(type))
            return [type];

        var cases = Constructors(type).Select(c => c.GetParameters()[0].ParameterType).ToArray();

        foreach (var @case in cases)
        {
            if (!typeof(IEvent).IsAssignableFrom(@case))
                throw new InvalidOperationException(
                    $"Union '{type.Name}' has a case '{@case.Name}' that does not implement {nameof(IEvent)}. " +
                    "Every case of a union used as an event type must be an event.");
        }

        return cases;
    }

    /// <summary>The <c>[EventType]</c> ids <paramref name="type"/> stands for.</summary>
    internal static IReadOnlyList<string> TypeIds([DynamicallyAccessedMembers(Members)] Type type)
        => CaseTypes(type).Select(EventTypeAttribute.GetEventTypeId).ToArray();

    /// <summary>
    /// <paramref name="event"/> as a <paramref name="type"/>: unchanged if it already is one,
    /// wrapped if <paramref name="type"/> is a union with it as a case, otherwise <see langword="null"/>.
    /// </summary>
    internal static object? TryConvert([DynamicallyAccessedMembers(Members)] Type type, object @event)
    {
        if (type.IsInstanceOfType(@event))
            return @event;

        if (!IsUnion(type))
            return null;

        // ponytail: reflection per wrapped event; cache a compiled delegate if a profile ever shows it.
        return Constructors(type)
            .FirstOrDefault(c => c.GetParameters()[0].ParameterType.IsInstanceOfType(@event))
            ?.Invoke([@event]);
    }

    /// <summary><see cref="TryConvert"/> for a caller that knows <paramref name="event"/> belongs to <typeparamref name="TEvent"/>.</summary>
    internal static TEvent As<[DynamicallyAccessedMembers(Members)] TEvent>(object @event)
        => @event is TEvent typed
            ? typed
            : (TEvent)(TryConvert(typeof(TEvent), @event)
                       ?? throw new InvalidCastException($"'{@event.GetType().Name}' is not a '{typeof(TEvent).Name}'."));

    private static IEnumerable<ConstructorInfo> Constructors([DynamicallyAccessedMembers(Members)] Type union)
#if NET11_0_OR_GREATER
        => union.GetConstructors().Where(c => c.GetParameters().Length == 1);
#else
        => [];
#endif
}
