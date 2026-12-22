using Gateway.Core.Routing;

namespace Gateway.UnitTests.Routing;

public sealed class ModelCatalogTests
{
    private static readonly ModelCatalog Catalog = new("azure.ai.openai", new Dictionary<string, string>
    {
        [ModelCatalog.DefaultAlias] = "chat",
        ["large"] = "chat-large",
    });

    [Fact]
    public void No_model_resolves_to_the_default_route()
    {
        Assert.True(Catalog.TryResolve(null, out var route));
        Assert.Equal(new ModelRoute(ModelCatalog.DefaultAlias, "azure.ai.openai", "chat"), route);
    }

    [Fact]
    public void Alias_resolves_to_its_route()
    {
        Assert.True(Catalog.TryResolve("large", out var route));
        Assert.Equal(new ModelRoute("large", "azure.ai.openai", "chat-large"), route);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("chat")] // a provider-side name is not an alias: clients cannot bypass the catalog
    [InlineData("LARGE")] // matched exactly: model names are identifiers
    [InlineData("")]
    public void Anything_else_does_not_resolve(string requested)
    {
        Assert.False(Catalog.TryResolve(requested, out var route));
        Assert.Null(route);
    }

    [Fact]
    public void Lists_its_aliases()
    {
        Assert.Equal(new[] { "default", "large" }, Catalog.Aliases.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Requires_a_default_entry()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            new ModelCatalog("p", new Dictionary<string, string> { ["large"] = "chat-large" }));

        Assert.Contains(ModelCatalog.DefaultAlias, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "chat")]
    [InlineData(" ", "chat")]
    [InlineData("small", "")]
    public void Rejects_empty_aliases_and_models(string alias, string model)
    {
        var models = new Dictionary<string, string> { [ModelCatalog.DefaultAlias] = "chat", [alias] = model };

        Assert.Throws<ArgumentException>(() => new ModelCatalog("p", models));
    }
}
