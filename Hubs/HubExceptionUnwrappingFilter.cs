using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.SignalR;

namespace CatsAndMouseApi.Hubs;

/// <summary>
/// Restores, under Native AOT, what the hub does on the JIT when a method throws, and logs the
/// exceptions that are the server's fault.
/// </summary>
/// <remarks>
/// <para>
/// Without dynamic code SignalR invokes hub methods through reflection, and reflection wraps
/// anything a method throws synchronously in a <see cref="TargetInvocationException"/>. The
/// dispatcher only passes a <see cref="HubException"/>'s message on to the caller, so every rule
/// violation ("It's not your turn", "Game password is invalid") reached the client as "An
/// unexpected error occurred" and was logged as the wrapper. Found by scripts/smoke-test.sh against
/// the AOT build; the JIT build, and so every unit test, never sees the wrapper.
/// </para>
/// <para>
/// The dispatcher logs whatever a method throws as an error with its stack trace, and a rule
/// violation is an exception too, so any client could fill the journal by moving out of turn.
/// Program turns that log off, and this one takes over for everything but rule violations.
/// </para>
/// </remarks>
public sealed class HubExceptionUnwrappingFilter(ILogger<HubExceptionUnwrappingFilter> logger) : IHubFilter
{
    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext invocationContext,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        try
        {
            return await next(invocationContext);
        }
        catch (Exception exception)
        {
            var original = exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;
            if (original is not HubException)
            {
                logger.LogError(original, "Hub method {HubMethod} failed", invocationContext.HubMethodName);
            }

            // Rethrows the original with its own stack trace, as if nothing had wrapped it.
            ExceptionDispatchInfo.Throw(original);
            throw;
        }
    }
}
