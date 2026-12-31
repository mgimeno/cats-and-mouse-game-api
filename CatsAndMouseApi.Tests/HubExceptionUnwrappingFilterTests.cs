using System.Reflection;
using CatsAndMouseApi.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace CatsAndMouseApi.Tests;

public sealed class HubExceptionUnwrappingFilterTests
{
    private static readonly HubInvocationContext Invocation = new(
        new TestHubCallerContext("connection-1"), serviceProvider: null!, hub: null!, typeof(GameHub).GetMethod(nameof(GameHub.Move))!, []);

    private readonly RecordingLoggerProvider _logs = new();
    private readonly HubExceptionUnwrappingFilter _filter;

    public HubExceptionUnwrappingFilterTests()
    {
        _filter = new HubExceptionUnwrappingFilter(LoggerFactory.Create(logging => logging.AddProvider(_logs)).CreateLogger<HubExceptionUnwrappingFilter>());
    }

    [Fact]
    public async Task Rethrows_the_hub_exception_that_reflection_wrapped_synchronously()
    {
        var exception = await Assert.ThrowsAsync<HubException>(async () =>
            await _filter.InvokeMethodAsync(Invocation, _ => throw new TargetInvocationException(new HubException("It's not your turn"))));

        Assert.Equal("It's not your turn", exception.Message);
    }

    [Fact]
    public async Task Rethrows_the_hub_exception_from_a_faulted_invocation()
    {
        var exception = await Assert.ThrowsAsync<HubException>(async () =>
            await _filter.InvokeMethodAsync(Invocation, _ => ValueTask.FromException<object?>(new TargetInvocationException(new HubException("Game is over")))));

        Assert.Equal("Game is over", exception.Message);
    }

    [Fact]
    public async Task Passes_results_and_other_exceptions_through_untouched()
    {
        Assert.Equal("result", await _filter.InvokeMethodAsync(Invocation, _ => ValueTask.FromResult<object?>("result")));

        var original = new InvalidOperationException("boom");
        Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _filter.InvokeMethodAsync(Invocation, _ => throw original)));
    }

    [Fact]
    public async Task Logs_a_failure_of_the_server_but_not_a_rule_violation()
    {
        var failure = new InvalidOperationException("boom");
        Exception[] thrown = [new HubException("Game is over"), new TargetInvocationException(new HubException("Game is over")), new TargetInvocationException(failure)];

        foreach (var exception in thrown)
        {
            await Assert.ThrowsAnyAsync<Exception>(async () => await _filter.InvokeMethodAsync(Invocation, _ => throw exception));
        }

        // The failure itself, without the wrapper reflection puts around it.
        var entry = Assert.Single(_logs.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Equal("Hub method Move failed", entry.Message);
        Assert.Same(failure, entry.Exception);
    }
}
