#if FLINT_REGTEST_SIMULATOR
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Threading;
using BTCPayServer.Plugins.Flint.Sdk;

namespace BTCPayServer.Plugins.Flint.E2E;

/// <summary>
/// Deterministic cross-chain receive provider for the BTCPay E2E harness. Compiled only when
/// <c>FlintRegtestSimulator</c> is set; it supplies routes and quotes without the hosted Orchestra provider, so the
/// stablecoin checkout, cutoff and crediting paths can run against a local regtest BTCPay Server.
/// </summary>
public sealed class StablecoinSimulator
{
    private const string HandlePrefix = "flint-e2e:";

    private readonly ConcurrentDictionary<string, SimulatedQuote> _quotes = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _time;
    private readonly TimeSpan _quoteLifetime;
    private int _quoteCount;

    public StablecoinSimulator(TimeProvider time)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _quoteLifetime = ReadQuoteLifetime();
    }

    public IReadOnlyList<SparkCrossChainReceiveRoute> Routes { get; } =
    [
        Route("base", "8453", "USDC", "0x833589fCD6eDb6E08f4c7C32D4f71b54bdA02913"),
        Route("ethereum", "1", "USDC", "0xA0b86991c6218b36c1d19D4a2e9Eb0cE3606eB48"),
        Route("ethereum", "1", "USDT", "0xdAC17F958D2ee523a2206206994597C13D831ec7")
    ];

    private static SparkCrossChainReceiveRoute Route(string chain, string chainId, string asset, string contract) =>
        new(
            SparkCrossChainProvider.Orchestra,
            chain,
            chainId,
            asset,
            contract,
            Decimals: 6,
            LandsAsBitcoin: true,
            LandsAsToken: true,
            BitcoinLimits: null,
            Handle: HandlePrefix + chain + ":" + asset);

    public SparkCrossChainReceiveQuote Quote(
        SparkCrossChainReceiveRoute route,
        BigInteger amount,
        uint maxSlippageBps)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (route.Handle is not string handle || !handle.StartsWith(HandlePrefix, StringComparison.Ordinal))
            throw new InvalidOperationException("The cross-chain route did not come from the E2E simulator.");

        var scale = BigInteger.Pow(10, (int)route.Decimals);
        var fixedFee = 50_000 * scale / 1_000_000;
        var proportional = amount * 30 / 10_000;
        var serviceFee = fixedFee + proportional;
        var deposit = amount + serviceFee;
        // $1 = 1,000 sats at the simulator's fixed $100,000/BTC rate, matching FakeSparkSdkClient.
        var expected = amount * 1_000 / scale;
        if (expected <= BigInteger.Zero)
            expected = BigInteger.One;

        var index = Interlocked.Increment(ref _quoteCount);
        var address = "0x" + index.ToString("x40", CultureInfo.InvariantCulture);
        var now = _time.GetUtcNow();
        var record = new SimulatedQuote(
            route,
            address,
            "sim-quote-" + index.ToString(CultureInfo.InvariantCulture),
            "sim-order-" + index.ToString(CultureInfo.InvariantCulture),
            deposit,
            expected,
            serviceFee,
            now,
            now + _quoteLifetime);
        _quotes[address] = record;

        return new SparkCrossChainReceiveQuote(
            route,
            address,
            deposit,
            expected,
            "BTC",
            null,
            serviceFee,
            route.Asset,
            record.ExpiresAt,
            address);
    }

    public bool TryGet(string depositAddress, out SimulatedQuote quote) =>
        _quotes.TryGetValue(depositAddress, out quote!);

    private static TimeSpan ReadQuoteLifetime()
    {
        var raw = Environment.GetEnvironmentVariable("FLINT_STABLECOIN_SIM_QUOTE_SECONDS");
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            && seconds >= 31 && seconds <= 3_600)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return TimeSpan.FromSeconds(50);
    }
}

public sealed record SimulatedQuote(
    SparkCrossChainReceiveRoute Route,
    string DepositAddress,
    string ProviderQuoteId,
    string ProviderOrderId,
    BigInteger DepositAmount,
    BigInteger ExpectedReceivedAmount,
    BigInteger ServiceFeeAmount,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt);
#endif
