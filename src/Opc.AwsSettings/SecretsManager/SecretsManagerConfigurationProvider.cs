using System.Text.Json;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Opc.AwsSettings.SecretsManager;

internal sealed class SecretsManagerConfigurationProvider(
    IAmazonSecretsManager client,
    SecretsManagerConfigurationProviderOptions options,
    ILogger? logger = null)
    : ConfigurationProvider, IDisposable
{
    private CancellationTokenSource? _cancellationToken;

    private HashSet<(string, string)> _loadedValues = [];
    private Task? _pollingTask;

    private SecretsManagerConfigurationProviderOptions Options { get; } = options ?? throw new ArgumentNullException(nameof(options));

    private IAmazonSecretsManager Client { get; } = client ?? throw new ArgumentNullException(nameof(client));

    public void Dispose()
    {
        _cancellationToken?.Cancel();
        _cancellationToken?.Dispose();
        _cancellationToken = null;

        try
        {
            _pollingTask?.GetAwaiter().GetResult();
        }
        catch (TaskCanceledException)
        {
            // Ignore
        }

        _pollingTask = null;

        logger?.SecretsManagerConfigurationProviderDisposed();
    }

    public override void Load()
    {
        _cancellationToken ??= new CancellationTokenSource();

        LoadAsync(_cancellationToken.Token).ConfigureAwait(false).GetAwaiter().GetResult();
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        _loadedValues = await FetchConfigurationAsync(cancellationToken).ConfigureAwait(false);
        SetData(_loadedValues, false);

        if (Options.PollingInterval.HasValue)
        {
            _cancellationToken?.Cancel();
            _cancellationToken?.Dispose();
            _cancellationToken = new CancellationTokenSource();
            _pollingTask = PollForChangesAsync(Options.PollingInterval.Value, _cancellationToken.Token);
        }
    }

    private async Task PollForChangesAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            try
            {
                await ReloadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger?.ErrorPollingForChanges(ex);
            }
        }
    }

    private async Task ReloadAsync(CancellationToken cancellationToken)
    {
        var oldValues = _loadedValues;
        var newValues = await FetchConfigurationAsync(cancellationToken).ConfigureAwait(false);

        if (!oldValues.SetEquals(newValues))
        {
            _loadedValues = newValues;
            SetData(_loadedValues, true);
        }
    }

    private static bool TryParseJson(string data, out JsonElement jsonElement)
    {
        jsonElement = default;

        data = data.TrimStart();
        var firstChar = data.FirstOrDefault();

        if (firstChar != '[' && firstChar != '{')
        {
            return false;
        }

        try
        {
            using var jsonDocument = JsonDocument.Parse(data);
            //  https://docs.microsoft.com/en-us/dotnet/standard/serialization/system-text-json-use-dom-utf8jsonreader-utf8jsonwriter?pivots=dotnet-6-0#jsondocument-is-idisposable
            //  Its recommended to return the clone of the root element as the json document will be disposed
            jsonElement = jsonDocument.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static IEnumerable<(string key, string value)> ExtractValues(JsonElement element, string prefix)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                {
                    var currentIndex = 0;
                    foreach (var el in element.EnumerateArray())
                    {
                        var secretKey = $"{prefix}{ConfigurationPath.KeyDelimiter}{currentIndex}";
                        foreach (var (key, value) in ExtractValues(el, secretKey))
                        {
                            yield return (key, value);
                        }
                        currentIndex++;
                    }
                    break;
                }
            case JsonValueKind.Number:
                {
                    var value = element.GetRawText();
                    yield return (prefix, value);
                    break;
                }
            case JsonValueKind.String:
                {
                    var value = element.GetString() ?? "";
                    yield return (prefix, value);
                    break;
                }
            case JsonValueKind.True:
            case JsonValueKind.False:
                {
                    yield return (prefix, element.GetBoolean().ToString());
                    break;
                }
            case JsonValueKind.Object:
                {
                    foreach (var property in element.EnumerateObject())
                    {
                        var secretKey = $"{prefix}{ConfigurationPath.KeyDelimiter}{property.Name}";
                        foreach (var (key, value) in ExtractValues(property.Value, secretKey))
                        {
                            yield return (key, value);
                        }
                    }
                    break;
                }
            default:
                {
                    throw new FormatException("unsupported json token");
                }
        }
    }

    private void SetData(IEnumerable<(string, string)> values, bool triggerReload)
    {
        Data = values.ToDictionary(x => x.Item1, x => x.Item2, StringComparer.InvariantCultureIgnoreCase)!;

        if (triggerReload) OnReload();
    }

    private async Task<IReadOnlyList<SecretListEntry>> FetchAllSecretsAsync(CancellationToken cancellationToken)
    {
        if (Options.AcceptedSecretArns.Count > 0)
            return Options.AcceptedSecretArns.Select(x => new SecretListEntry {ARN = x, Name = x}).ToList();

        var result = new List<SecretListEntry>();
        string? nextToken = null;

        do
        {
            var request = new ListSecretsRequest {NextToken = nextToken, Filters = Options.ListSecretsFilters()};

            var response = await Client.ListSecretsAsync(request, cancellationToken).ConfigureAwait(false);

            result.AddRange(response.SecretList);
            nextToken = response.NextToken;
        } while (nextToken != null);

        return result;
    }

    private async Task<HashSet<(string, string)>> FetchConfigurationAsync(CancellationToken cancellationToken)
    {
        var secrets = await FetchAllSecretsAsync(cancellationToken).ConfigureAwait(false);

        var configuration = new HashSet<(string, string)>();
        foreach (var secret in secrets)
            try
            {
                if (!Options.SecretFilter(secret)) continue;

                var secretValue = await Client
                    .GetSecretValueAsync(new GetSecretValueRequest {SecretId = secret.ARN}, cancellationToken)
                    .ConfigureAwait(false);

                var secretEntry = Options.AcceptedSecretArns.Count > 0
                    ? new SecretListEntry
                    {
                        ARN = secret.ARN,
                        Name = secretValue.Name,
                        CreatedDate = secretValue.CreatedDate
                    }
                    : secret;

                var secretName = secretEntry.Name;
                var secretString = secretValue.SecretString;

                if (secretString is null)
                    continue;

                if (TryParseJson(secretString, out var jToken))
                {
                    var values = ExtractValues(jToken, secretName);

                    foreach (var (key, value) in values)
                    {
                        var configurationKey = Options.KeyGenerator(secretEntry, key);
                        configuration.Add((configurationKey, value));
                    }
                }
                else
                {
                    var configurationKey = Options.KeyGenerator(secretEntry, secretName);
                    configuration.Add((configurationKey, secretString));
                }

                logger?.SecretLoaded(secret.ARN);
            }
            catch (ResourceNotFoundException e)
            {
                logger?.ErrorLoadingSecret(secret.Name, secret.ARN, e);
            }

        logger?.SecretsLoaded(secrets.Count);

        return configuration;
    }
}
