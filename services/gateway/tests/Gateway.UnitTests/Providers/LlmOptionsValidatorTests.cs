using Gateway.Infrastructure.Providers;

namespace Gateway.UnitTests.Providers;

public sealed class LlmOptionsValidatorTests
{
    private readonly LlmOptionsValidator _sut = new();

    private static LlmOptions Options(params (string Alias, string Model)[] models)
    {
        var options = new LlmOptions();
        foreach (var (alias, model) in models)
        {
            options.Models[alias] = model;
        }

        return options;
    }

    [Fact]
    public void Accepts_a_catalog_with_a_default_entry()
    {
        var result = _sut.Validate(null, Options(("default", "chat"), ("large", "chat-large")));

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void Rejects_a_missing_default_entry()
    {
        var result = _sut.Validate(null, Options(("large", "chat-large")));

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("'default'", StringComparison.Ordinal));
    }

    [Fact]
    public void Rejects_an_empty_catalog()
    {
        Assert.True(_sut.Validate(null, Options()).Failed);
    }

    [Fact]
    public void Rejects_an_alias_without_a_model()
    {
        var result = _sut.Validate(null, Options(("default", "chat"), ("large", " ")));

        Assert.Contains(result.Failures!, f => f.Contains("Llm:Models:large", StringComparison.Ordinal));
    }

    [Fact]
    public void Rejects_an_alias_longer_than_clients_may_send()
    {
        var result = _sut.Validate(null, Options(("default", "chat"), (new string('m', LlmOptions.MaxAliasLength + 1), "chat")));

        Assert.True(result.Failed);
    }

    [Fact]
    public void Rejects_an_undefined_provider()
    {
        var options = Options(("default", "chat"));
        options.Provider = (LlmProviderKind)42;

        Assert.True(_sut.Validate(null, options).Failed);
    }

    [Fact]
    public void Reports_every_problem_at_once()
    {
        // One failed deployment should show everything that needs fixing, not one problem per attempt.
        var result = _sut.Validate(null, Options(("large", "")));

        Assert.Equal(2, result.Failures!.Count());
    }
}
