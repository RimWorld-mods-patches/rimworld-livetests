using System.Text.Json.Nodes;
using LiveTests.Runner;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class LeavingTests
{
    private static Task Fails(Exception e) => Task.FromException(e);

    [Test]
    public async Task WhatFollowsTheWorkGivesTheResult() =>
        Assert.That(await MultiplayerSuite.WorkThenAsync(() => Task.CompletedTask, () => Task.FromResult(7), default), Is.EqualTo(7));

    [Test]
    public void AFailureOfTheWorkIsKeptAndTheRestStillRuns()
    {
        var finished = false;
        var first = new TimeoutException("No fresh main_menu event from client");
        var thrown = Assert.ThrowsAsync<TimeoutException>(() => MultiplayerSuite.WorkThenAsync(() => Fails(first), () =>
        {
            finished = true;
            return Task.FromResult(7);
        }, default));
        Assert.That(thrown, Is.SameAs(first));
        Assert.That(finished, Is.True);
    }

    [Test]
    public void ASecondFailureIsOnlyAddedToTheFirst()
    {
        var first = new CaseFailure("The client did not rejoin", new JsonObject { ["seen"] = 1 });
        var thrown = Assert.ThrowsAsync<CaseFailure>(() => MultiplayerSuite.WorkThenAsync(() => Fails(first),
            () => Task.FromException<int>(new HttpRequestException("Connection refused")), default));
        Assert.That(thrown!.Message, Is.EqualTo("The client did not rejoin (and then: Connection refused)"));
        Assert.That((int?)thrown.Evidence?["seen"], Is.EqualTo(1));
    }

    [Test]
    public void ACancelledRunStaysCancelled()
    {
        using var run = new CancellationTokenSource();
        run.Cancel();
        Assert.ThrowsAsync<OperationCanceledException>(() => MultiplayerSuite.WorkThenAsync(
            () => Fails(new OperationCanceledException()), () => Task.FromException<int>(new OperationCanceledException()), run.Token));
    }
}
