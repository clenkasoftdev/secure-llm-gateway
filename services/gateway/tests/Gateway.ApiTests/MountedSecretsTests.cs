using Gateway.Api.Configuration;
using Microsoft.Extensions.Configuration;

namespace Gateway.ApiTests;

/// <summary>Secret files as written by compose-key.sh and mounted from Key Vault in Azure.</summary>
public sealed class MountedSecretsTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("slg-secrets-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private void Write(string fileName, string content) =>
        File.WriteAllText(Path.Combine(_directory, fileName), content);

    private IConfigurationRoot Build() => new ConfigurationBuilder().AddMountedSecrets(_directory).Build();

    [Fact]
    public void Double_dashes_separate_sections_and_names_are_case_insensitive()
    {
        Write("authentication--apikeys--pepper", "pepper-value");
        Write("authentication--apikeys--keys--0--keyid", "0123456789abcdef");

        var configuration = Build();

        Assert.Equal("pepper-value", configuration["Authentication:ApiKeys:Pepper"]);
        Assert.Equal("0123456789abcdef", configuration["Authentication:ApiKeys:Keys:0:KeyId"]);
    }

    [Fact]
    public void A_trailing_newline_is_not_part_of_the_value()
    {
        // Editors and `echo` add one; a pepper with a newline would silently break every key hash.
        Write("authentication--apikeys--pepper", "pepper-value\n");

        Assert.Equal("pepper-value", Build()["Authentication:ApiKeys:Pepper"]);
    }

    [Fact]
    public void Double_underscores_are_no_separator()
    {
        // One convention only: a file named the old way must not half-work.
        Write("Authentication__ApiKeys__Pepper", "pepper-value");

        Assert.Null(Build()["Authentication:ApiKeys:Pepper"]);
    }

    [Fact]
    public void Dot_files_are_not_configuration()
    {
        // Secret volumes keep bookkeeping entries such as "..data" next to the secrets.
        Write("..data", "not-a-secret");

        Assert.Empty(Build().AsEnumerable());
    }

    [Fact]
    public void A_missing_directory_is_no_error()
    {
        // Outside containers there is no /run/secrets; user secrets are used instead.
        var configuration = new ConfigurationBuilder()
            .AddMountedSecrets(Path.Combine(_directory, "does-not-exist"))
            .Build();

        Assert.Empty(configuration.AsEnumerable());
    }
}
