namespace Meshmakers.Octo.Services.Methods.Authorization;

/// <summary>
///     Hands the not yet recorded parent-tenant grant of an in-process call from the caller-tenant filter to the in-process
///     transport, which passes it to the handler invoker. The invoker records it right before the handler runs, after every
///     filter (authorization, idempotency) and its own evaluator allowed the call, so no host records a grant for a call that a
///     later filter, the evaluator, the parameter validation or the entry guard refused.
/// </summary>
/// <remarks>
///     The scope flows with the async call chain of one invocation (like <see cref="CkMethodPrincipalScope" />); the
///     transport reads it in the caller's flow, before the handler is detached from it. It is never part of the request
///     and never travels over the bus.
/// </remarks>
internal static class CkMethodParentTenantGrantScope
{
    private static readonly AsyncLocal<CkMethodParentTenantGrant?> Current = new();

    /// <summary>The grant of the current async flow, or <c>null</c>.</summary>
    public static CkMethodParentTenantGrant? CurrentGrant => Current.Value;

    /// <summary>Makes <paramref name="grant" /> the grant of the current flow; dispose to restore the previous one.</summary>
    public static IDisposable Begin(CkMethodParentTenantGrant? grant)
    {
        var previous = Current.Value;
        Current.Value = grant;
        return new Restore(previous);
    }

    private sealed class Restore(CkMethodParentTenantGrant? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Current.Value = previous;
        }
    }
}
