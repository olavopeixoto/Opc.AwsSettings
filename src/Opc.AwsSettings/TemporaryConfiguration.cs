using Microsoft.Extensions.Configuration;

namespace Opc.AwsSettings;

internal static class TemporaryConfiguration
{
    /// <summary>
    ///     Builds the configuration, reads from it, then disposes the temporary root so its providers do not keep
    ///     polling or watching files.
    /// </summary>
    public static T Read<T>(IConfigurationBuilder configurationBuilder, Func<IConfiguration, T> read)
    {
        var configuration = configurationBuilder.Build();

        try
        {
            return read(configuration);
        }
        finally
        {
            // A ConfigurationManager (WebApplicationBuilder / HostApplicationBuilder) builds into itself:
            // that is the application's live configuration, not a temporary root
            if (!ReferenceEquals(configuration, configurationBuilder))
                (configuration as IDisposable)?.Dispose();
        }
    }
}
