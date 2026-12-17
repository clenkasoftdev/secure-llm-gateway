using System.Net;
using Gateway.Api.Networking;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Gateway.ApiTests;

/// <summary>
/// The gateway sees the client's address only when a trusted proxy reports it. The in-memory test
/// server has no real connection, so <see cref="ConnectionFrom"/> sets the address the request
/// "comes from", and an extra endpoint at the end of the pipeline shows what the app made of it.
/// </summary>
public sealed class ForwardedHeadersTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    // Addresses from the documentation ranges: a proxy inside the trusted subnet, the real client,
    // and a sender that is not a trusted proxy.
    private const string Proxy = "10.20.0.5";
    private const string Client = "203.0.113.7";
    private const string Outsider = "192.0.2.10";

    private WebApplicationFactory<Program> WithKnownNetworks(params string[] networks) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                networks.Select((network, i) => new KeyValuePair<string, string?>(
                    $"{ForwardedHeadersSetup.KnownNetworksKey}:{i}", network))));
            builder.ConfigureTestServices(services => services.AddSingleton<IStartupFilter, ConnectionFrom>());
        });

    private static async Task<string> RemoteAddressSeenAsync(
        WebApplicationFactory<Program> app, string connectionFrom, string? forwardedFor)
    {
        // Authenticated: the fallback policy also covers requests that match no endpoint.
        using var client = app.CreateAuthenticatedClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ConnectionFrom.Path, UriKind.Relative));
        request.Headers.Add(ConnectionFrom.Header, connectionFrom);
        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
        }

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_trusted_proxy_reports_the_client_address()
    {
        using var app = WithKnownNetworks("10.20.0.0/24");

        Assert.Equal(Client, await RemoteAddressSeenAsync(app, Proxy, Client));
    }

    [Fact]
    public async Task Addresses_a_client_wrote_into_the_header_itself_are_ignored()
    {
        // The client sends "X-Forwarded-For: 198.51.100.1"; the proxy appends the real address.
        using var app = WithKnownNetworks("10.20.0.0/24");

        Assert.Equal(Client, await RemoteAddressSeenAsync(app, Proxy, $"198.51.100.1, {Client}"));
    }

    [Fact]
    public async Task The_header_from_an_untrusted_sender_is_ignored()
    {
        using var app = WithKnownNetworks("10.20.0.0/24");

        Assert.Equal(Outsider, await RemoteAddressSeenAsync(app, Outsider, Client));
    }

    [Fact]
    public async Task Without_configuration_no_proxy_is_trusted()
    {
        // Default: a client connecting directly (compose, local) cannot claim another address.
        using var app = WithKnownNetworks();

        Assert.Equal(Proxy, await RemoteAddressSeenAsync(app, Proxy, Client));
    }

    [Fact]
    public void An_invalid_network_stops_the_app_at_startup()
    {
        using var app = WithKnownNetworks("10.20.0.0/33");

        var error = Assert.ThrowsAny<Exception>(() => app.CreateClient());

        Assert.Contains(ForwardedHeadersSetup.KnownNetworksKey, AllMessages(error), StringComparison.Ordinal);
    }

    private static string AllMessages(Exception error) =>
        error is AggregateException aggregate
            ? string.Join(" | ", aggregate.Flatten().InnerExceptions.Select(e => e.Message))
            : error.Message + (error.InnerException is null ? string.Empty : " | " + AllMessages(error.InnerException));

    /// <summary>
    /// Test plumbing around the real pipeline: before it, sets the connection's remote address from
    /// a test header; after it, answers requests no endpoint matched with the address the app saw.
    /// </summary>
    private sealed class ConnectionFrom : IStartupFilter
    {
        public const string Header = "Test-Connection-From";
        public const string Path = "/test/remote-address";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers[Header].ToString());
                return nextMiddleware(context);
            });
            next(app);
            app.Run(context => context.Response.WriteAsync(context.Connection.RemoteIpAddress?.ToString() ?? "none"));
        };
    }
}
