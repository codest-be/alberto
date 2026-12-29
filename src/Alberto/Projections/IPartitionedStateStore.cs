namespace Alberto.Projections;

/// <summary>
/// A state store that can say which documents it writes, so a batch spanning several tenants can be
/// applied one tenant at a time instead of one tenant change at a time. Internal and optional: a
/// batch with any store that does not implement it keeps its global order.
/// </summary>
internal interface IPartitionedStateStore
{
    /// <summary>
    /// Two stores of one projection with the same table and different tenants can never touch the
    /// same document, and with both equal they are interchangeable. Different tables promise
    /// nothing: two data sources can point at one database.
    /// </summary>
    (object Table, string? TenantId) Partition { get; }
}
