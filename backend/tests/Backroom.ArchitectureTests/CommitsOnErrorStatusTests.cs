using AwesomeAssertions;
using Backroom.BuildingBlocks.Presentation.Persistence;

namespace Backroom.ArchitectureTests;

/// <summary>
/// An error answer that still commits its unit of work and publishes its live events is an exception that must stay rare and reviewed:
/// only the types listed here may implement <see cref="ICommitsOnErrorStatus"/>, so a new 4xx result cannot commit silently.
/// </summary>
public sealed class CommitsOnErrorStatusTests
{
    private static readonly string[] s_allowed =
    [
        // A stale automatic read still moves seen_seq (docs/contracts/phase-2.md, flow 3, step 11; owner decision 20).
        "Backroom.Modules.Messaging.Presentation.StaleReadStateResult",
    ];

    [Fact]
    public void Implementations_WhenListed_AreOnlyTheReviewedOnes()
    {
        var implementations = SolutionAssemblies.All
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type is { IsInterface: false } && typeof(ICommitsOnErrorStatus).IsAssignableFrom(type))
            .Select(type => type.FullName)
            .ToArray();

        implementations.Should().BeEquivalentTo(s_allowed);
    }
}
