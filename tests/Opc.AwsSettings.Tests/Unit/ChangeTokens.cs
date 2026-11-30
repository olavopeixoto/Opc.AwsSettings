using Microsoft.Extensions.Primitives;

namespace Opc.AwsSettings.Tests.Unit;

internal static class ChangeTokens
{
    /// <summary>
    ///     Completes when <paramref name="token" /> changes. Async continuations: the change callback runs on the
    ///     provider's polling task, which Dispose waits for.
    /// </summary>
    public static Task NextChange(IChangeToken token)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        token.RegisterChangeCallback(static state => ((TaskCompletionSource)state!).TrySetResult(), changed);
        return changed.Task;
    }
}
