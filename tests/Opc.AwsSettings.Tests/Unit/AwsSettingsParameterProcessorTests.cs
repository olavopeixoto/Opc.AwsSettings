using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Opc.AwsSettings.Settings;
using Opc.AwsSettings.SystemsManager.ParameterStore;

namespace Opc.AwsSettings.Tests.Unit;

public class AwsSettingsParameterProcessorTests
{
    private static IDictionary<string, string> Process(ParameterStoreKeySettings settings, params Parameter[] parameters)
    {
        return new AwsSettingsParameterProcessor(null, settings).ProcessParameters(parameters, settings.Path);
    }

    private static Parameter String(string name, string value) =>
        new() { Name = name, Value = value, Type = ParameterType.String };

    [Fact]
    public void Path_prefix_is_removed_and_remaining_segments_become_sections()
    {
        var result = Process(new ParameterStoreKeySettings { Path = "/myservice" },
            String("/myservice/Database/ConnectionString", "Server=db"),
            String("/myservice/Database/MaxPoolSize", "100"),
            String("/myservice/Api/Endpoint", "https://api.example.com"));

        Assert.Equal(3, result.Count);
        Assert.Equal("Server=db", result["Database:ConnectionString"]);
        Assert.Equal("100", result["Database:MaxPoolSize"]);
        Assert.Equal("https://api.example.com", result["Api:Endpoint"]);
    }

    [Fact]
    public void Path_prefix_match_ignores_case()
    {
        var result = Process(new ParameterStoreKeySettings { Path = "/MyService" },
            String("/myservice/Key", "value"));

        Assert.Equal("value", result["Key"]);
    }

    [Fact]
    public void Path_with_trailing_slash_maps_the_same_keys()
    {
        var result = Process(new ParameterStoreKeySettings { Path = "/myservice/" },
            String("/myservice/Section/Key", "value"));

        Assert.Equal("value", result["Section:Key"]);
    }

    [Fact]
    public void Parameter_outside_the_path_maps_by_its_full_name()
    {
        var result = Process(new ParameterStoreKeySettings { Path = "/other" },
            String("/myservice/ApiKey", "secret"));

        Assert.Equal("secret", result["myservice:ApiKey"]);
    }

    [Fact]
    public void Alias_replaces_the_parameter_name()
    {
        var result = Process(
            new ParameterStoreKeySettings
                { Path = "/aws/reference/secretsmanager/Awe@ful.Key+Name", Alias = "Database:ConnectionString" },
            String("/aws/reference/secretsmanager/Awe@ful.Key+Name", "Server=db"));

        Assert.Equal("Server=db", Assert.Single(result).Value);
        Assert.Equal("Server=db", result["Database:ConnectionString"]);
    }

    [Fact]
    public void Keys_are_case_insensitive()
    {
        var result = Process(new ParameterStoreKeySettings { Path = "/svc" }, String("/svc/Section/Key", "v"));

        Assert.Equal("v", result["section:key"]);
    }

    [Fact]
    public void String_parameter_containing_json_is_kept_as_a_single_value()
    {
        var result = Process(new ParameterStoreKeySettings { Path = "/svc" },
            String("/svc/Raw", """{"a":1}"""));

        Assert.Equal("""{"a":1}""", Assert.Single(result).Value);
    }

    [Fact]
    public void StringList_parameter_is_split_into_indexed_keys()
    {
        var result = Process(new ParameterStoreKeySettings { Path = "/svc" },
            new Parameter { Name = "/svc/Hosts", Value = "a.example.com,b.example.com", Type = ParameterType.StringList });

        Assert.Equal("a.example.com", result["Hosts:0"]);
        Assert.Equal("b.example.com", result["Hosts:1"]);
    }

    [Fact]
    public void SecureString_json_object_is_flattened_into_sections()
    {
        var result = Process(new ParameterStoreKeySettings { Path = "/svc" },
            new Parameter
            {
                Name = "/svc/Database",
                Value = """{"User":"app","Port":5432,"Hosts":["h1","h2"],"Pool":{"Max":10}}""",
                Type = ParameterType.SecureString
            });

        Assert.Equal("app", result["Database:User"]);
        Assert.Equal("5432", result["Database:Port"]);
        Assert.Equal("h1", result["Database:Hosts:0"]);
        Assert.Equal("h2", result["Database:Hosts:1"]);
        Assert.Equal("10", result["Database:Pool:Max"]);
    }

    [Fact]
    public void Slashes_in_json_property_names_become_section_delimiters()
    {
        var result = Process(new ParameterStoreKeySettings { Path = "/svc", Alias = "Settings" },
            new Parameter
            {
                Name = "/svc/Settings",
                Value = """{"Logging/LogLevel/Default":"Warning","Url":"https://x/y"}""",
                Type = ParameterType.SecureString
            });

        Assert.Equal("Warning", result["Settings:Logging:LogLevel:Default"]);
        // Slashes in values are untouched
        Assert.Equal("https://x/y", result["Settings:Url"]);
    }

    [Fact]
    public void SecureString_secret_reference_with_json_maps_under_the_alias()
    {
        // What SSM returns for /aws/reference/secretsmanager/{secret} when the secret is a JSON document
        var result = Process(
            new ParameterStoreKeySettings { Path = "/aws/reference/secretsmanager/prod/db", Alias = "Database" },
            new Parameter
            {
                Name = "/aws/reference/secretsmanager/prod/db",
                Value = """{"username":"app","password":"p@ss"}""",
                Type = ParameterType.SecureString
            });

        Assert.Equal("app", result["Database:username"]);
        Assert.Equal("p@ss", result["Database:password"]);
    }

    [Fact]
    public void SecureString_that_is_not_json_falls_back_to_a_plain_value()
    {
        var result = Process(new ParameterStoreKeySettings { Path = "/svc" },
            new Parameter { Name = "/svc/ApiKey", Value = "not-json", Type = ParameterType.SecureString });

        Assert.Equal("not-json", result["ApiKey"]);
    }

    [Fact]
    public void SecureString_secret_reference_with_plain_text_maps_to_the_alias()
    {
        var result = Process(
            new ParameterStoreKeySettings { Path = "/aws/reference/secretsmanager/api-key", Alias = "ApiSettings:Key" },
            new Parameter
            {
                Name = "/aws/reference/secretsmanager/api-key",
                Value = "abc123",
                Type = ParameterType.SecureString
            });

        Assert.Equal("abc123", result["ApiSettings:Key"]);
    }

    [Fact]
    public void No_parameters_yield_an_empty_result()
    {
        Assert.Empty(Process(new ParameterStoreKeySettings { Path = "/svc" }));
    }
}
