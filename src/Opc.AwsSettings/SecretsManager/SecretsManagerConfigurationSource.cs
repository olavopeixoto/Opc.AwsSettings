using Amazon.SecretsManager;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Opc.AwsSettings.SecretsManager;

internal sealed class SecretsManagerConfigurationSource(
    SecretsManagerConfigurationProviderOptions options,
    ILogger? logger)
    : IConfigurationSource
{
    internal SecretsManagerConfigurationProviderOptions Options { get; } = options;

    public IConfigurationProvider Build(IConfigurationBuilder builder)
    {
        var client = CreateClient();

        return new SecretsManagerConfigurationProvider(client, Options, logger);
    }

    private IAmazonSecretsManager CreateClient()
    {
        if (Options.AwsOptions is null) throw new ArgumentNullException(nameof(Options.AwsOptions));

        var client = Options.AwsOptions.CreateServiceClient<IAmazonSecretsManager>();

        if (client.Config is AmazonSecretsManagerConfig config)
            Options.ConfigureSecretsManagerConfig(config);

        return client;
    }
}
