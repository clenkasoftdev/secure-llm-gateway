using Gateway.Infrastructure.Providers.AzureOpenAI;

namespace Gateway.UnitTests.Providers.AzureOpenAI;

public sealed class AzureOpenAIOptionsValidatorTests
{
    private readonly AzureOpenAIOptionsValidator _sut = new();

    private static AzureOpenAIOptions Valid() => new()
    {
        Endpoint = new Uri("https://oai-test.openai.azure.com/"),
        ManagedIdentityClientId = "00000000-0000-0000-0000-000000000001",
    };

    private string[] Failures(Action<AzureOpenAIOptions> change)
    {
        var options = Valid();
        change(options);
        return _sut.Validate(null, options).Failures?.ToArray() ?? [];
    }

    [Fact]
    public void Accepts_the_defaults_with_an_endpoint_and_an_identity()
    {
        Assert.True(_sut.Validate(null, Valid()).Succeeded);
    }

    [Fact]
    public void Accepts_the_newer_ai_azure_scope()
    {
        Assert.Empty(Failures(o => o.TokenScope = "https://ai.azure.com/.default"));
    }

    public static TheoryData<string?> InvalidEndpoints => new()
    {
        (string?)null,
        "http://oai-test.openai.azure.com/",  // the token would travel in clear text
        "/relative/path",
    };

    [Theory]
    [MemberData(nameof(InvalidEndpoints))]
    public void Rejects_an_endpoint_that_is_not_absolute_https(string? endpoint)
    {
        var failures = Failures(o => o.Endpoint = endpoint is null ? null : new Uri(endpoint, UriKind.RelativeOrAbsolute));

        Assert.Contains(failures, f => f.Contains("Endpoint", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("id-slg-runtime")]
    public void Rejects_a_client_id_that_is_not_a_guid(string? clientId)
    {
        Assert.Contains(Failures(o => o.ManagedIdentityClientId = clientId), f => f.Contains("ManagedIdentityClientId", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://cognitiveservices.azure.com")]
    [InlineData("http://cognitiveservices.azure.com/.default")]
    [InlineData("cognitiveservices/.default")]
    public void Rejects_a_scope_that_is_not_an_https_default_scope(string scope)
    {
        Assert.Contains(Failures(o => o.TokenScope = scope), f => f.Contains("TokenScope", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(301)]
    public void Rejects_an_attempt_timeout_out_of_range(int seconds)
    {
        Assert.Contains(Failures(o => o.AttemptTimeout = TimeSpan.FromSeconds(seconds)), f => f.Contains("AttemptTimeout", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(60)]   // equal to the attempt timeout: no room for a retry
    [InlineData(601)]
    public void Rejects_a_total_timeout_out_of_range(int seconds)
    {
        Assert.Contains(Failures(o => o.TotalTimeout = TimeSpan.FromSeconds(seconds)), f => f.Contains("TotalTimeout", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]   // the resilience library would reject it on the first call
    [InlineData(6)]
    public void Rejects_a_retry_count_out_of_range(int retries)
    {
        Assert.Contains(Failures(o => o.MaxRetries = retries), f => f.Contains("MaxRetries", StringComparison.Ordinal));
    }

    [Fact]
    public void Reports_every_problem_at_once()
    {
        var failures = _sut.Validate(null, new AzureOpenAIOptions { TokenScope = "", MaxRetries = 9 }).Failures!;

        Assert.Equal(4, failures.Count());
    }
}
