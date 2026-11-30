using System.Text;
using Microsoft.Extensions.Configuration;

namespace Opc.AwsSettings.Tests.Unit;

internal static class TestJson
{
    /// <summary>
    ///     JSON as an in-memory source: AddAwsSettings builds the configuration more than once and a JSON stream source
    ///     can only be read once
    /// </summary>
    public static IConfigurationBuilder Builder(string json) =>
        new ConfigurationBuilder().AddInMemoryCollection(Flatten(json));

    public static IEnumerable<KeyValuePair<string, string?>> Flatten(string json) =>
        new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build()
            .AsEnumerable().Where(x => x.Value is not null).ToList();

    /// <summary>Builds the configuration that AddAwsSettings produces for the given "AwsSettings" section</summary>
    public static IConfigurationRoot BuildAwsSettings(string awsSettingsJson, string environment = "Production") =>
        Builder($$"""{ "AwsSettings": {{awsSettingsJson}} }""").AddAwsSettings(environment).Build();
}
