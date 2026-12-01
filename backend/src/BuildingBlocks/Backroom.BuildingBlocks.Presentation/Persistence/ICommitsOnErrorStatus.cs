namespace Backroom.BuildingBlocks.Presentation.Persistence;

/// <summary>
/// Marks the rare result whose error status (4xx) is an answer, not a failure: the unit of work commits and after-commit live events are
/// published although the status is 400 or more. Every other error result rolls back. An architecture test lists the only implementations
/// allowed (Messaging's stale read state answer); add one only with a review of why its writes must stay.
/// </summary>
public interface ICommitsOnErrorStatus;
