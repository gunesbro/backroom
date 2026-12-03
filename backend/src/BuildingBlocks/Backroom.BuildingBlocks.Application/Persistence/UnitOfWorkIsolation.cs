namespace Backroom.BuildingBlocks.Application.Persistence;

/// <summary>
/// The isolation level the current unit of work begins with, set by the pipeline before it begins (an endpoint that needs one consistent
/// snapshot of several reads, such as a full sync snapshot). Read Committed (the PostgreSQL default) unless <see cref="RepeatableRead"/>
/// is set; it cannot change once the unit of work has begun, because the first statement of a transaction fixes its snapshot.
/// </summary>
public sealed class UnitOfWorkIsolation
{
    /// <summary>Begin the unit of work with <c>REPEATABLE READ</c>: every statement sees the database as of the first one.</summary>
    public bool RepeatableRead { get; set; }
}
