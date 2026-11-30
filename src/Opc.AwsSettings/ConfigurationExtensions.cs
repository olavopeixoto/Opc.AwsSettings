using Amazon.Extensions.Configuration.SystemsManager;
using Amazon.Extensions.NETCore.Setup;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Opc.AwsSettings;
using Opc.AwsSettings.SecretsManager;
using Opc.AwsSettings.Settings;
using Opc.AwsSettings.SystemsManager.AppConfig.AppConfigData;
using Opc.AwsSettings.SystemsManager.ParameterStore;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.Configuration;

public static class ConfigurationExtensions
{
    private static string GetEnvironmentName(string? environmentName)
    {
        return !string.IsNullOrWhiteSpace(environmentName)
            ? environmentName!
            : Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
              ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
              ?? Environments.Production;
    }

    /// <summary>
    ///     Attempts to bind the configuration instance to a new instance of type T using the configuration section with the
    ///     type name.
    /// </summary>
    /// <param name="configuration">The configuration instance to bind.</param>
    /// <typeparam name="T">The type of the new instance to bind.</typeparam>
    /// <returns>The new instance of T if successful, default(T) otherwise.</returns>
    public static T? GetSettings<T>(this IConfiguration configuration)
    {
        return configuration
            .GetSection(typeof(T).Name)
            .Get<T>();
    }

    public static IConfigurationBuilder AddAwsSettings(this IConfigurationBuilder configurationBuilder,
        ILogger? logger = null)
    {
        return AddAwsSettings(configurationBuilder, null, logger);
    }

    public static IConfigurationBuilder AddAwsSettings(this IConfigurationBuilder configurationBuilder,
        string? environmentName = null, ILogger? logger = null)
    {
        var (awsSettings, awsOptions) = ReadSettings(configurationBuilder);

        if (awsSettings is null) return configurationBuilder;

        environmentName = GetEnvironmentName(environmentName);

        AddAppConfig(configurationBuilder, awsSettings.AppConfig, awsSettings.ReloadAfter, environmentName, logger,
            awsOptions);

        // Allow loading secrets from AppConfig
        (awsSettings, awsOptions) = ReadSettings(configurationBuilder);

        if (awsSettings is null) return configurationBuilder;

        AddParameterStore(configurationBuilder, awsSettings.ParameterStore, awsSettings.ReloadAfter, logger,
            awsOptions);

        AddSecretsManager(configurationBuilder, awsSettings.SecretsManager, awsSettings.ReloadAfter, environmentName,
            logger, awsOptions);

        return configurationBuilder;
    }

    /// <summary>Reads <see cref="AwsSettings" /> and the AWS options from one build of the configuration</summary>
    private static (AwsSettings? AwsSettings, AWSOptions AwsOptions) ReadSettings(
        IConfigurationBuilder configurationBuilder) =>
        TemporaryConfiguration.Read(configurationBuilder,
            configuration => (configuration.GetSettings<AwsSettings>(), configuration.GetAWSOptions()));

    private static Action<SystemsManagerExceptionContext> HandleLoadException(ILogger? logger, bool optional)
    {
        return exceptionContext =>
        {
            logger?.ErrorLoadingFromProvider(exceptionContext.Exception, exceptionContext.Provider.GetType().Name);
            exceptionContext.Ignore = optional;
        };
    }

    public static IConfigurationBuilder AddParameterStore(this IConfigurationBuilder configurationBuilder,
        ParameterStoreSettings? settings, TimeSpan? reloadAfter, ILogger? logger = null)
    {
        return AddParameterStore(configurationBuilder, settings, reloadAfter, logger, null);
    }

    private static IConfigurationBuilder AddParameterStore(IConfigurationBuilder configurationBuilder,
        ParameterStoreSettings? settings, TimeSpan? reloadAfter, ILogger? logger, AWSOptions? awsOptions)
    {
        if (settings is null) return configurationBuilder;

        var keys = settings.Keys
            .Union(settings.Paths
                .Where(path => settings.Keys.All(k => k.Path != path))
                .Select(path =>
                    new ParameterStoreKeySettings
                    {
                        Path = path
                    }));

        foreach (var key in keys)
            AddParameterStore(configurationBuilder, key, reloadAfter, logger, awsOptions);

        return configurationBuilder;
    }

    public static IConfigurationBuilder AddParameterStore(this IConfigurationBuilder configurationBuilder, ParameterStoreKeySettings key,
        TimeSpan? reloadAfter, ILogger? logger)
    {
        return AddParameterStore(configurationBuilder, key, reloadAfter, logger, null);
    }

    private static IConfigurationBuilder AddParameterStore(IConfigurationBuilder configurationBuilder,
        ParameterStoreKeySettings key, TimeSpan? reloadAfter, ILogger? logger, AWSOptions? awsOptions)
    {
        configurationBuilder.AddSystemsManager(options =>
        {
            options.Optional = false;
            options.Path = key.Path;
            options.ReloadAfter = reloadAfter;
            options.OnLoadException = HandleLoadException(logger, key.Optional);

            // Null lets AddSystemsManager resolve the options from the builder itself
            if (awsOptions is not null) options.AwsOptions = awsOptions;

            options.ParameterProcessor = new AwsSettingsParameterProcessor(logger, key);

            logger?.AddedParameterStore(key.Path, reloadAfter);
        });

        return configurationBuilder;
    }

    public static IConfigurationBuilder AddAppConfig(this IConfigurationBuilder configurationBuilder, AppConfigSettings? settings,
        TimeSpan? reloadAfter, string environmentName, ILogger? logger = null)
    {
        return AddAppConfig(configurationBuilder, settings, reloadAfter, environmentName, logger, null);
    }

    private static IConfigurationBuilder AddAppConfig(IConfigurationBuilder configurationBuilder,
        AppConfigSettings? settings, TimeSpan? reloadAfter, string environmentName, ILogger? logger,
        AWSOptions? awsOptions)
    {
        if (settings is null) return configurationBuilder;

        foreach (var config in settings.ConfigurationProfiles)
        {
            var source = new AppConfigDataSource(logger, settings.UseLambdaCacheLayer)
            {
                ApplicationIdentifier = settings.ApplicationIdentifier,
                ConfigurationProfileIdentifier = config.Identifier,
                EnvironmentIdentifier = environmentName,
                ReloadAfter = reloadAfter,
                Optional = false,
                OnLoadException = HandleLoadException(logger, config.Optional),
                AwsOptions = awsOptions
            };

            configurationBuilder.AddAppConfig(source);

            logger?.AddedAppConfigDataConfiguration(settings.ApplicationIdentifier, environmentName, config.Identifier,
                reloadAfter);
        }

        return configurationBuilder;
    }

    public static IConfigurationBuilder AddSecretsManager(this IConfigurationBuilder configurationBuilder,
        SecretsManagerSettings? settings, TimeSpan? reloadAfter, string environmentName, ILogger? logger = null)
    {
        return AddSecretsManager(configurationBuilder, settings, reloadAfter, environmentName, logger, null);
    }

    private static IConfigurationBuilder AddSecretsManager(IConfigurationBuilder configurationBuilder,
        SecretsManagerSettings? settings, TimeSpan? reloadAfter, string environmentName, ILogger? logger,
        AWSOptions? awsOptions)
    {
        if (settings is null) return configurationBuilder;

        var secretsManagerPrefix = settings.Prefix?.Trim('/');
        var hasAcceptedSecretArns = settings.AcceptedSecretArns is { Count: > 0 };

        if (secretsManagerPrefix is null && !hasAcceptedSecretArns)
            return configurationBuilder;

        SecretsManagerExtensions.AddSecretsManager(configurationBuilder, options =>
        {
            if (hasAcceptedSecretArns)
            {
                options.AcceptedSecretArns = settings.AcceptedSecretArns!;

                logger?.AddedSecretsManager(options.AcceptedSecretArns, reloadAfter);
            }
            else
            {
                List<string> prefixes =
                [
                    $"{secretsManagerPrefix}/",
                    $"{environmentName}/"
                ];

                logger?.AddedSecretsManager(prefixes, reloadAfter);

                options.PollingInterval = reloadAfter;

                if (!settings.LoadAll)
                {
                    options.ListSecretsFilters = () =>
                    [
                        new Filter
                        {
                            Key = FilterNameStringType.Name,
                            Values = prefixes
                        }
                    ];

                    options.SecretFilter = secret => prefixes.Any(prefix => secret.Name.StartsWith(prefix));
                }

                options.KeyGenerator = (_, key) =>
                {
                    // Remove the first occurrence of each prefix
                    foreach (var prefix in prefixes)
                    {
                        var index = key.IndexOf(prefix, StringComparison.Ordinal);
                        if (index >= 0) key = key.Remove(index, prefix.Length);
                    }

                    return key.Replace('/', ':');
                };
            }
        }, logger, awsOptions);

        return configurationBuilder;
    }
}
