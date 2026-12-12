using AwesomeAssertions;
using Backroom.Modules.Files.Infrastructure.Thumbnails;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>The budget that bounds the memory of the decodes that run together (docs/contracts/phase-2.md, "Server details (step 25, thumbnails)").</summary>
public sealed class MemoryBudgetTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Acquire_WhenItFits_IsGrantedAtOnceAndGivenBackOnDisposeAsync()
    {
        var budget = new MemoryBudget(100);

        var first = await budget.AcquireAsync(60, CancellationToken);
        var second = await budget.AcquireAsync(40, CancellationToken);

        budget.Used.Should().Be(100);
        first.Dispose();
        first.Dispose(); // harmless
        budget.Used.Should().Be(40);
        second.Dispose();
        budget.Used.Should().Be(0);
    }

    [Fact]
    public async Task Acquire_WhenItDoesNotFit_WaitsInOrderUntilRoomIsFreedAsync()
    {
        var budget = new MemoryBudget(100);
        var held = await budget.AcquireAsync(80, CancellationToken);

        var big = budget.AcquireAsync(50, CancellationToken);
        var small = budget.AcquireAsync(10, CancellationToken); // would fit, but the earlier request goes first
        await Task.Delay(100, CancellationToken);

        big.IsCompleted.Should().BeFalse();
        small.IsCompleted.Should().BeFalse("requests are served in order, so a stream of small ones cannot starve a large one");
        held.Dispose();
        using var bigLease = await big;
        using var smallLease = await small;
        budget.Used.Should().Be(60);
    }

    [Fact]
    public async Task Acquire_ForMoreThanTheWholeBudget_RunsAloneAsync()
    {
        var budget = new MemoryBudget(100);
        var small = await budget.AcquireAsync(10, CancellationToken);

        var huge = budget.AcquireAsync(5_000, CancellationToken);
        await Task.Delay(50, CancellationToken);
        huge.IsCompleted.Should().BeFalse();
        small.Dispose();
        using var lease = await huge;

        budget.Used.Should().Be(100, "it is capped at the budget, so it holds all of it");
    }

    [Fact]
    public async Task Acquire_WhenTheWaiterGivesUp_LeavesNothingHeldAsync()
    {
        var budget = new MemoryBudget(100);
        var held = await budget.AcquireAsync(100, CancellationToken);
        using var cancel = new CancellationTokenSource();
        var waiting = budget.AcquireAsync(30, cancel.Token);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);
        held.Dispose();

        budget.Used.Should().Be(0, "the cancelled request was dropped when it reached the front");
        using var next = await budget.AcquireAsync(100, CancellationToken);
    }
}
