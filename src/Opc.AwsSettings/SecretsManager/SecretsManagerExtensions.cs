using Amazon.Extensions.NETCore.Setup;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Opc.AwsSettings.SecretsManager;

public static class SecretsManagerExtensions
{
    public static IConfigurationBuilder AddSecretsManager(this IConfigurationBuilder configurationBuilder,
        Action<SecretsManagerConfigurationProviderOptions>? configurator = null, ILogger? logger = null)
    {
        return AddSecretsManager(configurationBuilder, configurator, logger, null);
    }

    /// <param name="awsOptions">
    ///     Already resolved AWS options. When null, they are read from a temporary build of
    ///     <paramref name="configurationBuilder" />.
    /// </param>
    internal static IConfigurationBuilder AddSecretsManager(IConfigurationBuilder configurationBuilder,
        Action<SecretsManagerConfigurationProviderOptions>? configurator, ILogger? logger, AWSOptions? awsOptions)
    {
        var options = new SecretsManagerConfigurationProviderOptions
        {
            AwsOptions = awsOptions ?? TemporaryConfiguration.Read(configurationBuilder,
                configuration => configuration.GetAWSOptions())
        };

        configurator?.Invoke(options);

        configurationBuilder.Add(new SecretsManagerConfigurationSource(options, logger));

        return configurationBuilder;
    }
}
