#if FLINT_REGTEST_SIMULATOR
using System;
using System.Globalization;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Flint.Sdk;
using BTCPayServer.Plugins.Flint.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.Flint.E2E;

/// <summary>
/// Test-only control surface for the BTCPay E2E stablecoin simulator: hands the plugin a completed cross-chain
/// receive as the provider would, without a real EVM transfer or hosted provider.
/// </summary>
[AllowAnonymous]
[IgnoreAntiforgeryToken]
[Route("plugins/flint/e2e/stablecoin")]
public class E2EStablecoinController : Controller
{
    private readonly StablecoinSimulator _simulator;
    private readonly StablecoinPaymentService _stablecoins;
    private readonly TimeProvider _time;

    public E2EStablecoinController(
        StablecoinSimulator simulator,
        StablecoinPaymentService stablecoins,
        TimeProvider time)
    {
        _simulator = simulator;
        _stablecoins = stablecoins;
        _time = time;
    }

    [HttpPost("{storeId}/deliver")]
    public async Task<IActionResult> Deliver(
        string storeId,
        [FromBody] E2EStablecoinDeliveryRequest? body,
        CancellationToken cancellationToken)
    {
        if (body is null || body.DepositAddress is not { Length: > 0 } depositAddress)
            return BadRequest(new { error = "depositAddress is required." });

        if (!_simulator.TryGet(depositAddress, out var quote))
            return NotFound(new { error = "That deposit address was not quoted by the simulator." });

        var paid = ParseAmount(body.PaidBaseUnits, quote.DepositAmount);
        var delivered = ParseAmount(body.DeliveredBaseUnits, quote.ExpectedReceivedAmount);
        var txHash = body.TxHash ?? "0x" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var paymentId = body.SdkPaymentId ?? "sim-payment-" + Guid.NewGuid().ToString("N");

        var payment = new SparkPayment(
            paymentId,
            SparkPaymentDirection.Receive,
            SparkPaymentStatus.Completed,
            SparkPaymentMethod.Spark,
            (long)delivered,
            0,
            _time.GetUtcNow(),
            PaymentHash: null,
            Bolt11: null,
            Preimage: null,
            Description: null,
            Conversion: new SparkConversionState(
                SparkCrossChainProvider.Orchestra,
                SparkConversionStatus.Completed,
                ProviderQuoteId: quote.ProviderQuoteId,
                ProviderOrderId: quote.ProviderOrderId,
                DeliveredAmount: delivered,
                RecipientAddress: "spark1pgsssimulatedwalletaddress",
                Chain: quote.Route.Chain,
                Asset: quote.Route.Asset,
                AssetDecimals: quote.Route.Decimals,
                ChainId: quote.Route.ChainId,
                AssetContract: quote.Route.ContractAddress,
                AssetAmountIn: paid,
                EstimatedOut: quote.ExpectedReceivedAmount,
                ServiceFeeAmount: quote.ServiceFeeAmount,
                ExternalTxHash: txHash));

        var outcome = await _stablecoins.TryCreditAsync(storeId, payment, cancellationToken).ConfigureAwait(false);
        return Ok(new
        {
            outcome = outcome.ToString(),
            sdkPaymentId = paymentId,
            txHash,
            depositAddress
        });
    }

    public sealed class E2EStablecoinDeliveryRequest
    {
        public string? DepositAddress { get; set; }
        public string? PaidBaseUnits { get; set; }
        public string? DeliveredBaseUnits { get; set; }
        public string? TxHash { get; set; }
        public string? SdkPaymentId { get; set; }
    }

    private static BigInteger ParseAmount(string? value, BigInteger fallback) =>
        BigInteger.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > BigInteger.Zero
                ? parsed
                : fallback;
}
#endif
