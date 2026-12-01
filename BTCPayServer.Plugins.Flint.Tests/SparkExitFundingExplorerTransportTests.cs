using BTCPayServer.Plugins.Flint.Services;
using BTCPayServer.Plugins.Flint.Tests.Fakes;
using Xunit;

namespace BTCPayServer.Plugins.Flint.Tests;

/// <summary>
/// Which of the exit explorer's two clients serves a URL.
/// </summary>
/// <remarks>
/// The direct client's connect-time address filter and its refusal to follow redirects are asserted through the
/// real container in <c>SparkPluginStartupTests</c>, because they exist only in the plugin's registration.
/// </remarks>
public class SparkExitFundingExplorerTransportTests
{
    [Theory]
    [InlineData("http://explorerzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz.onion/api/address/x/utxo")]
    [InlineData("http://EXPLORER.ONION/api/v1/fees/recommended")]
    public void An_onion_explorer_goes_through_the_SOCKS_client(string url) =>
        Assert.Equal(SparkExitFundingExplorer.OnionHttpClientName, SparkExitFundingExplorer.ClientNameFor(url));

    [Theory]
    [InlineData("https://mempool.space/api/v1/fees/recommended")]
    [InlineData("http://127.0.0.1:3002/address/x/utxo")]
    [InlineData("http://onion.example.com/api")]
    [InlineData("not a url")]
    public void Anything_else_uses_the_direct_client(string url) =>
        Assert.Equal(SparkExitFundingExplorer.HttpClientName, SparkExitFundingExplorer.ClientNameFor(url));

    [Fact]
    public async Task An_onion_explorer_without_Tor_is_refused_rather_than_dialed_clearnet()
    {
        // The SOCKS client with no SOCKS endpoint configured sets no proxy at all — a request through it dials
        // clearnet directly, with none of the connect-time filtering the direct client carries. For an .onion
        // name that leaks the DNS query to a clearnet resolver and reaches anything planted in this server's
        // own hosts file, so an unreachable answer is the honest one. No client may even be created.
        var factory = new RefusingClientFactory();
        var logger = new CapturingLogger<SparkExitFundingExplorer>();
        var explorer = new SparkExitFundingExplorer(
            factory,
            Microsoft.Extensions.Options.Options.Create(new BTCPayServer.Configuration.BTCPayServerOptions()),
            TimeProvider.System,
            logger);

        var (outputs, error) = await explorer.ListConfirmedAsync(
            "http://explorerzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz.onion/api",
            "bcrt1qtxwcjjvf4ny9wsw9emgnpazey2vde3xhnyqpw0",
            "02" + new string('a', 62),
            TestContext.Current.CancellationToken);

        // The payer-facing answer is the generic "could not be read" every transport failure gets; the
        // reason an operator can act on is in the log.
        Assert.Null(outputs);
        Assert.NotNull(error);
        Assert.Contains("Tor is not configured", logger.AllText);
        Assert.Equal(0, factory.Creations);
    }

    /// <summary>Proves the refusal happened before any client was asked for, by refusing to make one.</summary>
    private sealed class RefusingClientFactory : System.Net.Http.IHttpClientFactory
    {
        public int Creations { get; private set; }

        public System.Net.Http.HttpClient CreateClient(string name)
        {
            Creations++;
            throw new Xunit.Sdk.XunitException(
                $"a client was created for a request that should have been refused: {name}");
        }
    }
}
