namespace Opc.AwsSettings.Tests.Unit;

/// <summary>
///     Sets process environment variables and restores them on dispose. Tests using it belong to the
///     <see cref="ProcessEnvironmentCollection" /> so they do not run in parallel with each other.
/// </summary>
internal sealed class EnvironmentVariableScope : IDisposable
{
    private readonly Dictionary<string, string?> _previous = new();

    public EnvironmentVariableScope Set(string name, string? value)
    {
        if (!_previous.ContainsKey(name)) _previous[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
        return this;
    }

    public void Dispose()
    {
        foreach (var (name, value) in _previous) Environment.SetEnvironmentVariable(name, value);
    }
}

[CollectionDefinition(nameof(ProcessEnvironmentCollection), DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection;
