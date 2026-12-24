using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace BTCPayServer.Plugins.Flint.Tests.BtcpayE2E;

/// <summary>
/// A stablecoin payment through the host, driven by the E2E-only simulator behind the Spark SDK seam.
/// </summary>
/// <remarks>
/// <para>
/// <b>What this closes.</b> The unit suite covers <c>StablecoinPaymentService</c> and the checkout component;
/// the BTCPay E2E suite covers Lightning and sweeps but could not touch USDC/USDT because the hosted provider
/// is mainnet-only. This exercises the real BTCPay Server: the store switch, invoice prompt creation, the
/// anonymous checkout quote endpoint, the Greenfield payment link and quote withdrawal at the offered cutoff,
/// quote matching and invoice crediting, and the Greenfield reporting view.
/// </para>
/// <para>
/// <b>How the payment arrives.</b> The E2E plugin build (<c>FlintRegtestSimulator=true</c>) replaces only the
/// SDK's cross-chain receive routes and quotes with deterministic ones and exposes a test-only delivery endpoint.
/// A delivery hands <c>StablecoinPaymentService.TryCreditAsync</c> the same completed-receive shape the SDK
/// supplies after the provider order settles. The rest of the wallet remains the real SDK on the local Spark
/// stack.
/// </para>
/// </remarks>
[Trait("Category", "BtcpayE2E")]
[Collection(BtcpayE2EStack.CollectionName)]
public class StablecoinBtcpayE2ETests
{
    private const string UsdcMethod = "USDC-FLINT";
    private const string BaseUsdcContract = "0x833589fCD6eDb6E08f4c7C32D4f71b54bdA02913";

    private readonly BtcpayE2EStack _stack;

    public StablecoinBtcpayE2ETests(BtcpayE2EStack stack) => _stack = stack;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_stablecoin_quote_is_offered_at_checkout_hides_at_the_cutoff_and_still_settles_a_late_delivery()
    {
        Assert.SkipUnless(BtcpayE2EStack.IsEnabled, BtcpayE2EStack.SkipReason);

        try
        {
            using (var enabled = await _stack.Api.PutStoreAsync(
                       "/spark/stablecoins", """{"enabled":true}""", Ct))
            {
                Assert.True(enabled.RootElement.GetProperty("enabled").GetBoolean());
                Assert.True(enabled.RootElement.GetProperty("available").GetBoolean());
            }

            string invoiceId;
            using (var created = await _stack.Api.PostStoreAsync(
                       "/invoices",
                       """
                       {
                         "amount": "10",
                         "currency": "USD",
                         "checkout": {
                           "paymentMethods": ["USDC-FLINT", "USDT-FLINT"],
                           "expirationMinutes": 30
                         },
                         "metadata": { "itemDesc": "flint stablecoin e2e" }
                       }
                       """,
                       Ct))
            {
                invoiceId = created.RootElement.GetProperty("id").GetString()!;
                Assert.Equal("New", created.RootElement.GetProperty("status").GetString());
            }

            using (var methods = await _stack.Api.GetStoreAsync($"/invoices/{invoiceId}/payment-methods", Ct))
            {
                var usdc = FindMethod(methods.RootElement, UsdcMethod);
                Assert.True(usdc.HasValue, $"invoice {invoiceId} has no {UsdcMethod} prompt");
                Assert.True(
                    string.IsNullOrEmpty(Text(usdc!.Value, "paymentLink")),
                    "a stablecoin prompt must not carry a payment link before a network is quoted");
            }

            using var quoted = await _stack.PostFormAnonymousAsync(
                $"/plugins/flint/checkout/{invoiceId}/{UsdcMethod}/quote",
                [new KeyValuePair<string, string>("chain", "base")],
                Ct);
            var quote = quoted.RootElement.GetProperty("quote");
            var quoteId = quote.GetProperty("id").GetString()!;
            var address = quote.GetProperty("address").GetString()!;
            var paymentRequest = quote.GetProperty("paymentRequest").GetString()!;
            var offeredSeconds = quote.GetProperty("offeredSecondsRemaining").GetInt64();

            Assert.Matches(new Regex("^0x[0-9a-fA-F]{40}$"), address);
            Assert.Equal("USDC", quote.GetProperty("asset").GetString());
            Assert.Equal("base", quote.GetProperty("chain").GetString());
            Assert.Equal("10.08", quote.GetProperty("amount").GetString());
            Assert.Equal("0.08", quote.GetProperty("fee").GetString());
            Assert.Equal(
                $"ethereum:{BaseUsdcContract}@8453/transfer?address={address}&uint256=10080000",
                paymentRequest);
            Assert.InRange(offeredSeconds, 1, 30);

            // A second request for the same network and due reuses the quote while it is offered.
            using (var reused = await _stack.PostFormAnonymousAsync(
                       $"/plugins/flint/checkout/{invoiceId}/{UsdcMethod}/quote",
                       [new KeyValuePair<string, string>("chain", "base")],
                       Ct))
            {
                Assert.Equal(quoteId, reused.RootElement.GetProperty("quote").GetProperty("id").GetString());
                Assert.Equal(address, reused.RootElement.GetProperty("quote").GetProperty("address").GetString());
            }

            using (var methods = await _stack.Api.GetStoreAsync($"/invoices/{invoiceId}/payment-methods", Ct))
            {
                var usdc = FindMethod(methods.RootElement, UsdcMethod)!.Value;
                Assert.Equal(paymentRequest, Text(usdc, "paymentLink"));
                Assert.Equal(address, Text(usdc, "destination"));
            }

            await Task.Delay(TimeSpan.FromSeconds(offeredSeconds + 1), Ct);

            var linkWithdrawn = false;
            var cutoffDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);
            while (DateTimeOffset.UtcNow < cutoffDeadline)
            {
                using var methods = await _stack.Api.GetStoreAsync($"/invoices/{invoiceId}/payment-methods", Ct);
                var usdc = FindMethod(methods.RootElement, UsdcMethod);
                if (string.IsNullOrEmpty(Text(usdc!.Value, "paymentLink")))
                {
                    linkWithdrawn = true;
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
            }

            Assert.True(linkWithdrawn, "the Greenfield payment link stayed live after the offered cutoff");

            // The provider still delivers after the address was hidden, as the production incident showed.
            var paymentId = "sim-stablecoin-" + Guid.NewGuid().ToString("N")[..16];
            var txHash = "0x" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            using (var delivered = await _stack.Api.PostAsync(
                       $"/plugins/flint/e2e/stablecoin/{_stack.StoreId}/deliver",
                       $$"""
                       {
                         "depositAddress": "{{address}}",
                         "sdkPaymentId": "{{paymentId}}",
                         "txHash": "{{txHash}}"
                       }
                       """,
                       Ct))
            {
                Assert.Equal("Credited", delivered.RootElement.GetProperty("outcome").GetString());
                Assert.Equal(paymentId, delivered.RootElement.GetProperty("sdkPaymentId").GetString());
            }

            var lastStatus = "unknown";
            var settlementDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(60);
            while (DateTimeOffset.UtcNow < settlementDeadline)
            {
                using var invoice = await _stack.Api.GetStoreAsync($"/invoices/{invoiceId}", Ct);
                lastStatus = invoice.RootElement.GetProperty("status").GetString() ?? "unknown";
                if (lastStatus == "Settled")
                    break;
                await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
            }

            Assert.True(
                lastStatus == "Settled",
                $"invoice {invoiceId} was credited by the simulated stablecoin delivery but BTCPay reports "
                + $"{lastStatus}");

            using (var methods = await _stack.Api.GetStoreAsync($"/invoices/{invoiceId}/payment-methods", Ct))
            {
                var usdc = FindMethod(methods.RootElement, UsdcMethod)!.Value;
                var payments = usdc.GetProperty("payments").EnumerateArray().ToList();
                Assert.Contains(payments, p => string.Equals(Text(p, "id"), paymentId, StringComparison.Ordinal));
            }

            using (var reports = await _stack.Api.GetStoreAsync("/reports", Ct))
            {
                Assert.Contains(
                    reports.RootElement.EnumerateArray().Select(e => e.GetString()),
                    name => name == "Flint Stablecoin Payments");
            }

            using (var report = await _stack.Api.PostStoreAsync(
                       "/reports",
                       """{"search":"view:Flint Stablecoin Payments,startdate:2020-01-01T00:00:00Z"}""",
                       Ct))
            {
                var rows = report.RootElement.GetProperty("data").ToString();
                Assert.Contains(invoiceId, rows, StringComparison.Ordinal);
                Assert.Contains(txHash, rows, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("USDC", rows, StringComparison.Ordinal);
            }
        }
        finally
        {
            try
            {
                await _stack.Api.PutStoreAsync("/spark/stablecoins", """{"enabled":false}""", Ct);
            }
            catch
            {
                // Best-effort cleanup; a failure here must not hide the test's own assertion.
            }
        }
    }

    private static JsonElement? FindMethod(JsonElement methods, string paymentMethodId) =>
        methods.EnumerateArray()
            .Where(m => string.Equals(Text(m, "paymentMethodId"), paymentMethodId, StringComparison.Ordinal))
            .Select(m => (JsonElement?)m)
            .FirstOrDefault();

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
