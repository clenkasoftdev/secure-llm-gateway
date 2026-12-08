using Gateway.Core.Chat;
using Gateway.Core.Providers;
using Gateway.Infrastructure.Providers;

namespace Gateway.UnitTests.Providers;

public sealed class MockProviderTests
{
    private readonly MockProvider _sut = new();

    [Fact]
    public async Task Echoes_the_last_user_message()
    {
        var request = new ProviderRequest(null,
        [
            new ChatMessage(ChatRole.User, "first"),
            new ChatMessage(ChatRole.Assistant, "answer"),
            new ChatMessage(ChatRole.User, "second <EMAIL_1>"),
        ], 100);

        var completion = await _sut.CompleteAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal("Echo: second <EMAIL_1>", completion.Content);
        Assert.Equal(MockProvider.ModelName, completion.Model);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("a", 1)]
    [InlineData("abcd", 1)]
    [InlineData("abcde", 2)]
    public void Estimates_four_characters_per_token_rounded_up(string text, int expected) =>
        Assert.Equal(expected, MockProvider.EstimateTokens(text));

    [Fact]
    public async Task Reports_usage_and_caps_output_tokens()
    {
        var request = new ProviderRequest(null, [new ChatMessage(ChatRole.User, new string('x', 400))], MaxOutputTokens: 3);

        var completion = await _sut.CompleteAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(100, completion.Usage.InputTokens);
        Assert.Equal(3, completion.Usage.OutputTokens);
    }

    [Fact]
    public async Task Is_deterministic()
    {
        var request = new ProviderRequest(null, [new ChatMessage(ChatRole.User, "same")], 100);

        var first = await _sut.CompleteAsync(request, TestContext.Current.CancellationToken);
        var second = await _sut.CompleteAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(first, second);
    }
}
