using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Breez.Sdk.Spark;
#if FLINT_REGTEST_SIMULATOR
using BTCPayServer.Plugins.Flint.E2E;
#endif
using Microsoft.Extensions.Logging;
// BTCPayServer has its own PaymentRequest type (the payment-requests feature) and this file lives under
// the BTCPayServer.* root namespace, so the SDK's must be aliased.
using SdkPaymentRequest = Breez.Sdk.Spark.PaymentRequest;

namespace BTCPayServer.Plugins.Flint.Sdk;

/// <summary>
/// <see cref="ISparkSdkClient"/> over a live <c>BreezSdk</c> instance.
/// </summary>
/// <remarks>
/// This class owns the native handle. It is the only place in the plugin that touches
/// <c>Breez.Sdk.Spark</c>'s request/response types.
/// </remarks>
public sealed class SparkSdkClient : ISparkSdkClient
{
    private readonly BreezSdk _sdk;
    private readonly IBolt11Parser _bolt11Parser;
    private readonly ILogger _logger;
    private readonly string _storeId;
    private string? _eventListenerId;
    private bool _disposed;
#if FLINT_REGTEST_SIMULATOR
    private readonly StablecoinSimulator _stablecoinSimulator;
#endif

    internal SparkSdkClient(
        string storeId,
        BreezSdk sdk,
        string? eventListenerId,
        IBolt11Parser bolt11Parser,
        ILogger logger
#if FLINT_REGTEST_SIMULATOR
        , StablecoinSimulator stablecoinSimulator
#endif
    )
    {
        _storeId = storeId;
        _sdk = sdk;
        _eventListenerId = eventListenerId;
        _bolt11Parser = bolt11Parser;
        _logger = logger;
#if FLINT_REGTEST_SIMULATOR
        _stablecoinSimulator = stablecoinSimulator;
#endif
    }

    public async Task<SparkNodeInfo> GetInfoAsync(bool ensureSynced, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var response = await _sdk.GetInfo(new GetInfoRequest(ensureSynced)).ConfigureAwait(false);
        return new SparkNodeInfo(
            response.identityPubkey,
            SparkPaymentMapper.ToSats(response.balanceSats),
            MapTokenBalances(response.tokenBalances));
    }

    /// <summary>
    /// The SDK's token-balance dictionary, flattened.
    /// </summary>
    /// <remarks>
    /// The dictionary key is the token identifier and so is <c>tokenMetadata.identifier</c>; the metadata's own
    /// value is preferred, because it is the one the rest of the metadata describes. Empty rather than null on
    /// a wallet with no tokens, which is what the SDK returns and what every wallet returns until Stable
    /// Balance has converted something.
    /// </remarks>
    private static IReadOnlyList<SparkTokenBalance> MapTokenBalances(
        Dictionary<string, Breez.Sdk.Spark.TokenBalance>? balances)
    {
        if (balances is null || balances.Count == 0)
            return [];

        var mapped = new List<SparkTokenBalance>(balances.Count);
        foreach (var (key, balance) in balances)
        {
            var metadata = balance.tokenMetadata;
            var identifier = string.IsNullOrWhiteSpace(metadata?.identifier) ? key : metadata!.identifier;
            if (string.IsNullOrWhiteSpace(identifier))
                continue;

            mapped.Add(new SparkTokenBalance(
                new SparkTokenIdentifier(identifier),
                balance.balance,
                metadata?.ticker ?? "?",
                metadata?.name ?? identifier,
                metadata?.decimals ?? 0,
                metadata?.isFreezable ?? false));
        }

        return mapped;
    }

    public async Task SyncWalletAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _sdk.SyncWallet(new SyncWalletRequest()).ConfigureAwait(false);
    }

    public async Task<SparkReceiveResult> ReceiveBolt11Async(
        string description,
        string? descriptionHash,
        long? amountSats,
        uint expirySecs,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        // The binding throws ArgumentNullException — not an SdkException — on a null description, and
        // an expiry of 0 is silently coerced to 24 h. Both are the caller's contract, asserted here so
        // a violation fails loudly rather than minting a subtly wrong invoice.
        ArgumentNullException.ThrowIfNull(description);
        ArgumentOutOfRangeException.ThrowIfZero(expirySecs);

        // Since SDK 0.32 the BOLT11 description is a union: a plain text memo is wrapped explicitly,
        // and the hash arm puts the digest in the BOLT11 `h` tag with no `d` tag — which is what
        // BTCPay's LNURL and Lightning-address endpoints ask for via DescriptionHashOnly.
        Bolt11InvoiceDescription sdkDescription = descriptionHash is null
            ? new Bolt11InvoiceDescription.Memo(description)
            : new Bolt11InvoiceDescription.Hash(descriptionHash);

        var method = new ReceivePaymentMethod.Bolt11Invoice(
            sdkDescription,
            // A negative or zero amount would be turned into an amountless invoice by the SSP; pass
            // null explicitly so that intent is visible rather than incidental.
            amountSats is > 0 ? (ulong)amountSats.Value : null,
            expirySecs,
            // paymentHash: null lets the SSP pick, which means it owns the preimage and claims the
            // HTLC for us. Supplying our own would make this a hold invoice we must claim manually.
            null,
            // receiverIdentityPublicKey: null since the SDK 0.23.0 binding change. The new field routes a
            // minted BOLT11 to another Spark identity; passing null (the documented "absent" encoding)
            // preserves the pre-0.23.0 behaviour of crediting the connected wallet, which is what every
            // LNURL prompt here needs. A connected-wallet invoice whose key we set would be a hold invoice
            // nobody can claim.
            null,
            // preimage: null since SDK 0.28 added the field. Supplying one would move the preimage out of the
            // SSP's hands, which is the same hold-invoice trade as paymentHash above; the plugin never wants
            // that, and null is the documented "let the SSP choose" encoding.
            preimage: null);

        var response = await _sdk.ReceivePayment(new ReceivePaymentRequest(method)).ConfigureAwait(false);
        return new SparkReceiveResult(response.paymentRequest, SparkPaymentMapper.ToSats(response.fee));
    }

    public async Task<SparkPayment?> GetPaymentAsync(
        string sdkPaymentId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrEmpty(sdkPaymentId);

        try
        {
            var response = await _sdk.GetPayment(new GetPaymentRequest(sdkPaymentId)).ConfigureAwait(false);
            return SparkPaymentMapper.Map(response.payment, _bolt11Parser);
        }
        catch (Exception ex) when (SparkErrors.IsNotFound(ex))
        {
            // "Not found" is an exception in this SDK, not a null. Translated here so no caller has to
            // know that.
            return null;
        }
    }

    public async Task<IReadOnlyList<SparkPayment>> ListPaymentsAsync(
        SparkListPaymentsQuery query,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query);

        var request = new ListPaymentsRequest(
            typeFilter: query.Direction switch
            {
                SparkPaymentDirection.Receive => [PaymentType.Receive],
                SparkPaymentDirection.Send => [PaymentType.Send],
                _ => null
            },
            statusFilter: query.CompletedOnly ? [Breez.Sdk.Spark.PaymentStatus.Completed] : null,
            // A token payment is one with token metadata. The SDK's Token details filter cannot say that on its own
            // (alone it reads "not a Spark transfer", which Lightning and deposits also are), so it goes by asset.
            assetFilter: query.Method switch
            {
                null or SparkPaymentMethod.Spark => null,
                SparkPaymentMethod.Token => new AssetFilter.Token(null),
                var other => throw new ArgumentOutOfRangeException(
                    nameof(query), other, "Payments can only be listed by kind for Spark transfers and token payments.")
            },
            paymentDetailsFilter: query.Method is SparkPaymentMethod.Spark
                ? [new PaymentDetailsFilter.Spark(null, null)]
                : null,
            fromTimestamp: query.From is null ? null : (ulong)Math.Max(0, query.From.Value.ToUnixTimeSeconds()),
            toTimestamp: null,
            offset: (uint)Math.Max(0, query.Offset),
            limit: (uint)Math.Max(1, query.Limit),
            // Newest-first suits the settlement reconciler, which is looking for something that just happened.
            // A quote-id scan is looking for the oldest row in its window — the send that was in flight when the
            // process died — so paging newest-first would walk away from it.
            sortAscending: query.Ascending);

        var response = await _sdk.ListPayments(request).ConfigureAwait(false);
        return response.payments is null
            ? []
            : response.payments.Select(p => SparkPaymentMapper.Map(p, _bolt11Parser)).ToList();
    }

    public async Task<SparkSendResult> SendBolt11Async(
        string bolt11,
        long? amountSats,
        string idempotencyKey,
        Func<SparkSendQuote, string?> approveQuote,
        TimeSpan? completionTimeout,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrEmpty(bolt11);
        ArgumentException.ThrowIfNullOrEmpty(idempotencyKey);
        ArgumentNullException.ThrowIfNull(approveQuote);

        // Wrapped so the caller can tell a prepare failure from a send failure. Nothing has been spent at this
        // point, and reporting it as an unknown outcome gets the payout cancelled ten minutes later over a blip
        // that moved no money. See SparkPreSendException.
        PrepareSendPaymentResponse prepared;
        try
        {
            prepared = await _sdk.PrepareSendPayment(new PrepareSendPaymentRequest(
                    new SdkPaymentRequest.Input(bolt11),
                    amount: amountSats is > 0 ? new BigInteger(amountSats.Value) : null))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new SparkPreSendException(ex);
        }

        // Prepare succeeds even with a zero balance — the funds check happens in SendPayment — so this
        // quote is free to obtain and must be checked before committing.
        // Saturating, never a raw cast: these are provider-supplied u64s, and the fee guard downstream is a
        // `<=` against a ceiling — a value that wrapped negative would sail under any ceiling, which is the
        // exact number the guard exists to stop. Saturated to long.MaxValue, the same value fails every guard.
        var feeSats = prepared.paymentMethod switch
        {
            SendPaymentMethod.Bolt11Invoice bolt11Method => SaturatingAdd(
                ToSatsSaturating(bolt11Method.lightningFeeSats),
                ToSatsSaturating(bolt11Method.sparkTransferFeeSats ?? 0)),
            SendPaymentMethod.SparkAddress sparkAddress => SparkPaymentMapper.ToSats(sparkAddress.fee),
            _ => 0
        };
        var paymentHash = (prepared.paymentMethod as SendPaymentMethod.Bolt11Invoice)?
            .invoiceDetails?.paymentHash?.ToLowerInvariant();

        var quote = new SparkSendQuote(SparkPaymentMapper.ToSats(prepared.amount), feeSats, paymentHash);
        var rejection = approveQuote(quote);
        if (rejection is not null)
        {
            _logger.LogInformation(
                "Store {StoreId}: refused to send {AmountSats} sat over Lightning: {Reason}",
                _storeId, quote.AmountSats, rejection);
            return new SparkSendResult(null, quote, rejection);
        }

        var options = new SendPaymentOptions.Bolt11Invoice(
            // preferSpark: false keeps the payment on the Lightning rail. A Spark-rail send to a
            // Lightning destination cannot be linked back to the invoice, which would break payout
            // bookkeeping.
            preferSpark: false,
            completionTimeoutSecs: completionTimeout is { TotalSeconds: > 0 } timeout
                ? (uint)Math.Min(timeout.TotalSeconds, uint.MaxValue)
                : null);

        var response = await _sdk
            .SendPayment(new SendPaymentRequest(prepared, options, idempotencyKey))
            .ConfigureAwait(false);
        return new SparkSendResult(SparkPaymentMapper.Map(response.payment, _bolt11Parser), quote, null);
    }

    public async Task<SparkOnchainFeeQuote> QuoteOnchainSendAsync(
        string address,
        long amountSats,
        bool feesIncluded,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var (_, quote) = await PrepareOnchainAsync(address, amountSats, feesIncluded).ConfigureAwait(false);
        return quote;
    }

    public async Task<SparkOnchainSendResult> SendToBitcoinAddressAsync(
        string address,
        long amountSats,
        SparkOnchainSpeed speed,
        bool feesIncluded,
        string idempotencyKey,
        Func<SparkOnchainQuote, string?> approveQuote,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrEmpty(idempotencyKey);
        ArgumentNullException.ThrowIfNull(approveQuote);

        var (prepared, tiers) = await PrepareOnchainAsync(address, amountSats, feesIncluded)
            .ConfigureAwait(false);

        var quote = new SparkOnchainQuote(
            SparkPaymentMapper.ToSats(prepared.amount), tiers.FeeFor(speed), feesIncluded, tiers);

        var rejection = approveQuote(quote);
        if (rejection is not null)
        {
            _logger.LogInformation(
                "Store {StoreId}: refused a {AmountSats} sat cooperative exit quoted at {FeeSats} sat: {Reason}",
                _storeId, quote.AmountSats, quote.FeeSats, rejection);
            return new SparkOnchainSendResult(null, quote, rejection);
        }

        var response = await _sdk
            .SendPayment(new SendPaymentRequest(
                prepared,
                new SendPaymentOptions.BitcoinAddress(ToSdkSpeed(speed)),
                idempotencyKey))
            .ConfigureAwait(false);

        return new SparkOnchainSendResult(
            SparkPaymentMapper.Map(response.payment, _bolt11Parser), quote, null);
    }

    /// <summary>
    /// One <c>PrepareSendPayment</c> against a bitcoin address, with the response's own claims checked.
    /// </summary>
    /// <remarks>
    /// The two assertions are not paranoia. <c>PrepareSendPaymentResponse.feePolicy</c> echoes back the policy
    /// that <em>will</em> be applied, and if it ever disagreed with what was asked for, the difference is whether
    /// the fee comes out of the swept amount or out of the merchant's reserve — silently. And the
    /// <c>paymentMethod</c> cast is what distinguishes an address the SDK understood as a bitcoin address from
    /// one it resolved as something else entirely (a BIP21 URI, a Spark address, a Lightning address); sending on
    /// the wrong rail is money in the wrong place.
    /// </remarks>
    private async Task<(PrepareSendPaymentResponse Prepared, SparkOnchainFeeQuote Quote)> PrepareOnchainAsync(
        string address,
        long amountSats,
        bool feesIncluded)
    {
        ArgumentException.ThrowIfNullOrEmpty(address);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amountSats);

        var requestedPolicy = feesIncluded ? FeePolicy.FeesIncluded : FeePolicy.FeesExcluded;
        var prepared = await _sdk.PrepareSendPayment(new PrepareSendPaymentRequest(
                new SdkPaymentRequest.Input(address),
                amount: new BigInteger(amountSats),
                feePolicy: requestedPolicy))
            .ConfigureAwait(false);

        if (prepared.paymentMethod is not SendPaymentMethod.BitcoinAddress bitcoinAddress)
        {
            throw new InvalidOperationException(
                $"Spark resolved the sweep destination as {prepared.paymentMethod.GetType().Name} rather than a "
                + "Bitcoin address; refusing to send.");
        }

        if (prepared.feePolicy != requestedPolicy)
        {
            throw new InvalidOperationException(
                $"Spark quoted the sweep with fee policy {prepared.feePolicy} rather than the requested "
                + $"{requestedPolicy}; refusing to send.");
        }

        var feeQuote = bitcoinAddress.feeQuote;
        return (prepared, new SparkOnchainFeeQuote(
            feeQuote.id,
            DateTimeOffset.FromUnixTimeSeconds((long)Math.Min(feeQuote.expiresAt, long.MaxValue)),
            SlowFeeSats: Total(feeQuote.speedSlow),
            MediumFeeSats: Total(feeQuote.speedMedium),
            FastFeeSats: Total(feeQuote.speedFast)));

        // The executed payment's `fees` equalled this sum exactly on every observed coop exit, so the sum is the
        // fee; neither half is meaningful on its own. Clamping each half and then adding them raw would still
        // wrap for two near-max halves, so the addition saturates too — see the fee-quote note above.
        static long Total(SendOnchainSpeedFeeQuote tier) =>
            SaturatingAdd(ToSatsSaturating(tier.userFeeSat), ToSatsSaturating(tier.l1BroadcastFeeSat));
    }

    /// <summary>A provider u64 as satoshi, saturated at <see cref="long.MaxValue"/> instead of cast raw.</summary>
    /// <remarks>
    /// A raw <c>(long)</c> of a u64 past <c>long.MaxValue</c> wraps negative, and every fee guard in this plugin
    /// is a <c>&lt;=</c> against a ceiling — a negative fee passes all of them. Saturated, the same absurd value
    /// fails all of them, which is the direction a guard on provider-supplied numbers must fail in.
    /// </remarks>
    internal static long ToSatsSaturating(ulong value) =>
        value > long.MaxValue ? long.MaxValue : (long)value;

    /// <summary>Adds two non-negative fee components without wrapping past <see cref="long.MaxValue"/>.</summary>
    internal static long SaturatingAdd(long a, long b) =>
        a > long.MaxValue - b ? long.MaxValue : a + b;

    /// <remarks>
    /// Mapped explicitly rather than cast. The SDK's enum is ordered <c>Fast = 0, Medium = 1, Slow = 2</c> and
    /// the plugin's is ordered slowest-first, so a numeric cast would quietly buy the most expensive tier for
    /// every merchant who asked for the cheapest.
    /// </remarks>
    private static OnchainConfirmationSpeed ToSdkSpeed(SparkOnchainSpeed speed) => speed switch
    {
        SparkOnchainSpeed.Slow => OnchainConfirmationSpeed.Slow,
        SparkOnchainSpeed.Fast => OnchainConfirmationSpeed.Fast,
        SparkOnchainSpeed.Medium => OnchainConfirmationSpeed.Medium,
        _ => throw new ArgumentOutOfRangeException(nameof(speed), speed, "Unknown confirmation speed.")
    };

    #region On-chain deposits

    public async Task<string> GetBitcoinDepositAddressAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        // newAddress: null asks for the existing address, minting one only if the wallet has none. Rotation is
        // available and deliberately not offered: previously issued addresses stay monitored so nothing would be
        // stranded, but a merchant funding a store wants an address they can save once.
        var response = await _sdk
            .ReceivePayment(new ReceivePaymentRequest(new ReceivePaymentMethod.BitcoinAddress(null)))
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(response.paymentRequest))
        {
            throw new InvalidOperationException(
                "Spark returned an empty Bitcoin deposit address. Sending to it would lose the funds.");
        }

        return response.paymentRequest;
    }

    public async Task<IReadOnlyList<SparkDepositInfo>> ListUnclaimedDepositsAsync(
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var response = await _sdk
            .ListUnclaimedDeposits(new ListUnclaimedDepositsRequest())
            .ConfigureAwait(false);

        return response.deposits is null
            ? []
            : response.deposits.Where(IsUnclaimed).Select(MapDeposit).ToList();
    }

    /// <summary>
    /// False for a deposit the SDK has already credited but still lists.
    /// </summary>
    /// <remarks>
    /// Since 0.26 the SDK can claim a deposit before it matures, and such a deposit stays in
    /// <c>ListUnclaimedDeposits</c> with <c>InstantClaimStatus.Claimed</c> until the service provider spends its
    /// output, some time after the credit. Breez's guidance is to treat that status as settled. Shown as
    /// unclaimed, it would read as money still on its way — or, once it matured, as a stuck deposit inviting a
    /// second claim of funds already in the balance.
    /// </remarks>
    internal static bool IsUnclaimed(DepositInfo deposit) =>
        deposit.instantClaimStatus is not InstantClaimStatus.Claimed;

    public async Task<SparkClaimDepositResult> ClaimDepositAsync(
        string txId,
        uint vout,
        SparkMaxFee maxFee,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrEmpty(txId);
        ArgumentNullException.ThrowIfNull(maxFee);

        try
        {
            var response = await _sdk
                .ClaimDeposit(new ClaimDepositRequest(txId, vout, ToSdkMaxFee(maxFee)))
                .ConfigureAwait(false);

            return MapClaimOutcome(response.outcome, _bolt11Parser);
        }
        catch (Exception ex)
        {
            // A failed claim spends nothing — the SDK either broadcasts the claim transaction or it does not —
            // so this is reported rather than thrown. The deposit stays in the unclaimed list and the merchant
            // can try again at a different ceiling.
            _logger.LogWarning(ex,
                "Store {StoreId}: claiming deposit {TxId}:{Vout} at {MaxFee} failed ({Reason})",
                _storeId, txId, vout, maxFee, SparkErrors.Describe(ex));
            return new SparkClaimDepositResult(null, SparkErrors.Describe(ex));
        }
    }

    public async Task<SparkRecommendedFees> GetRecommendedFeesAsync(
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var fees = await _sdk.RecommendedFees().ConfigureAwait(false);
        return new SparkRecommendedFees(
            ToLong(fees.fastestFee),
            ToLong(fees.halfHourFee),
            ToLong(fees.hourFee),
            ToLong(fees.economyFee),
            ToLong(fees.minimumFee));
    }

    /// <remarks>
    /// The claim error is flattened into a kind plus the numbers an operator can act on. Only
    /// <c>MaxDepositClaimFeeExceeded</c> carries a required fee, and that value is exactly what a one-click
    /// manual claim uses as its ceiling — which is why it is lifted out rather than left inside a message.
    /// </remarks>
    /// <summary>
    /// What a manual claim did, from the SDK's three-way outcome.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Since 0.26 a claim no longer simply returns its payment. <c>Settled</c> still does; <c>Submitted</c> is a
    /// claim made before maturity that settles asynchronously, and the credit arrives later as an ordinary deposit
    /// payment; <c>Deferred</c> claimed nothing, and the SDK keeps the ceiling it was given on the deposit and
    /// retries under it by itself. The plugin only ever claims a matured deposit by hand, so the last two are
    /// unusual here — but a deferral is reported as a failure with its reason rather than as a success, because
    /// the merchant pressed a button that did not move the money.
    /// </para>
    /// </remarks>
    internal static SparkClaimDepositResult MapClaimOutcome(ClaimDepositOutcome? outcome, IBolt11Parser bolt11Parser) =>
        outcome switch
    {
        ClaimDepositOutcome.Settled settled =>
            new SparkClaimDepositResult(SparkPaymentMapper.Map(settled.payment, bolt11Parser), null),
        ClaimDepositOutcome.Submitted => new SparkClaimDepositResult(null, null, Submitted: true),
        ClaimDepositOutcome.Deferred deferred => new SparkClaimDepositResult(null, DescribeDeferral(deferred.reason)),
        _ => new SparkClaimDepositResult(null, "Spark did not say what the claim did.")
    };

    internal static string DescribeDeferral(ClaimDeferredReason? reason) => reason switch
    {
        ClaimDeferredReason.MaxFeeExceeded exceeded => string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "Nothing was claimed: claiming this deposit now costs {0:N0} sat, above the {1:N0} sat allowed. "
            + "Spark keeps that ceiling on the deposit and claims it by itself once the cost fits.",
            exceeded.requiredFeeSats, exceeded.maxFeeSats),
        ClaimDeferredReason.NoEarlyClaimAvailable =>
            "Nothing was claimed yet: the service provider will not credit this deposit early at its current "
            + "depth. Spark claims it by itself, usually within a confirmation or two.",
        ClaimDeferredReason.ProviderDeclined declined =>
            $"Nothing was claimed: the service provider declined ({Describe(declined.message)}).",
        _ => "Nothing was claimed yet, and Spark did not say why."
    };

    private static SparkDepositInfo MapDeposit(DepositInfo deposit) => new(
        deposit.txid,
        deposit.vout,
        ToLong(deposit.amountSats),
        deposit.isMature,
        deposit.claimError switch
        {
            // SDK 0.28 dropped the required fee *rate* from this error and kept the required fee in sats, so
            // the rate is left unreported rather than derived: dividing a fee by a transaction the plugin has
            // not weighed would invent a number, and the operator's action (raise the cap, or accept the
            // quoted fee) follows from the sats figure alone.
            DepositClaimError.MaxDepositClaimFeeExceeded exceeded => new SparkDepositClaimFailure(
                SparkDepositClaimFailureKind.MaxFeeExceeded,
                "The fee needed to claim this deposit is above the limit this store allows.",
                ToLong(exceeded.requiredFeeSats)),
            DepositClaimError.MissingUtxo => new SparkDepositClaimFailure(
                SparkDepositClaimFailureKind.MissingUtxo,
                "The transaction output this deposit refers to no longer exists on-chain. It was most likely "
                + "replaced or reorganised away, in which case nothing was ever received."),
            DepositClaimError.Generic generic => new SparkDepositClaimFailure(
                SparkDepositClaimFailureKind.Other, Describe(generic.message)),
            null => null,
            var other => new SparkDepositClaimFailure(
                SparkDepositClaimFailureKind.Other, Describe(other.ToString()))
        },
        deposit.refundTxId);

    private static string Describe(string? message) =>
        string.IsNullOrWhiteSpace(message) ? "Spark did not say why." : message;

    /// <remarks>
    /// <para>
    /// <b>Three fee types live within one call of each other in this SDK</b> — <c>MaxFee</c> on the claim request
    /// and in the config, <c>DepositClaimError</c>'s own fee fields on the claim error, and <c>Fee</c> on a
    /// refund request with a different variant set. Mapping in exactly one direction, here, is what keeps them
    /// from being confused at a call site.
    /// </para>
    /// <para>
    /// SDK 0.28 split what used to be one union: the three variants moved to <c>MaxOnchainFee</c>, and
    /// <c>MaxFee</c> became a wrapper pairing them with an optional share of the claim amount. The share is
    /// null here because the plugin's own policy (<see cref="SparkMaxFee"/>) has no proportional arm — it is a
    /// ceiling a merchant sets, not a percentage — and null is exactly the SDK's "on-chain part only", the same
    /// shape the SDK's own fixed-amount example uses.
    /// </para>
    /// </remarks>
    private static MaxFee ToSdkMaxFee(SparkMaxFee maxFee) => new(
        ToSdkMaxOnchainFee(maxFee),
        proportionalPpm: null);

    private static MaxOnchainFee ToSdkMaxOnchainFee(SparkMaxFee maxFee) => maxFee switch
    {
        SparkMaxFee.Fixed fixedFee => new MaxOnchainFee.Fixed(ToUlong(fixedFee.Sats)),
        SparkMaxFee.Rate rate => new MaxOnchainFee.Rate(ToUlong(rate.SatPerVbyte)),
        SparkMaxFee.NetworkRecommended recommended =>
            new MaxOnchainFee.NetworkRecommended(ToUlong(recommended.LeewaySatPerVbyte)),
        _ => throw new ArgumentOutOfRangeException(nameof(maxFee), maxFee, "Unknown deposit claim fee policy.")
    };

    #endregion

    #region Stable Balance

    public async Task<SparkUserSettings> GetUserSettingsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var settings = await _sdk.GetUserSettings().ConfigureAwait(false);
        return new SparkUserSettings(settings.sparkPrivateModeEnabled, settings.stableBalanceActiveLabel);
    }

    public async Task SetStableBalanceActiveAsync(
        bool activate,
        string? label,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (activate && string.IsNullOrWhiteSpace(label))
        {
            throw new ArgumentException(
                "Activating stable balance needs the label of a token in the wallet's configured token list.",
                nameof(label));
        }

        // sparkPrivateModeEnabled: null leaves that setting alone. The activation field is a three-state
        // optional-of-enum where null also means "unchanged", so deactivation must be an explicit Unset — this
        // is why the method takes a boolean rather than a nullable label.
        StableBalanceActiveLabel activeLabel = activate
            ? new StableBalanceActiveLabel.Set(label!.Trim())
            : new StableBalanceActiveLabel.Unset();

        await _sdk
            .UpdateUserSettings(new UpdateUserSettingsRequest(null, activeLabel))
            .ConfigureAwait(false);

        _logger.LogInformation(
            "Store {StoreId}: stable balance {Action}{Label}. The conversion runs on the SDK's own background "
            + "worker, so balances do not move immediately and no event will report when they do",
            _storeId, activate ? "activated" : "deactivated", activate ? $" as {label}" : string.Empty);
    }

    public async Task<SparkConversionLimits> FetchConversionLimitsAsync(
        SparkConversionDirection direction,
        SparkTokenIdentifier token,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        // The token is required in both directions, though it reaches the SDK differently: as the request's own
        // tokenIdentifier for FromBitcoin (which throws without one) and inside the conversion type for
        // ToBitcoin.
        ConversionType conversionType = direction is SparkConversionDirection.ToBitcoin
            ? new ConversionType.ToBitcoin(token.Value)
            : new ConversionType.FromBitcoin();

        var response = await _sdk
            .FetchConversionLimits(new FetchConversionLimitsRequest(conversionType, token.Value))
            .ConfigureAwait(false);

        return new SparkConversionLimits(direction, response.minFromAmount, response.minToAmount);
    }

    public async Task RefundPendingConversionsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _sdk.RefundPendingConversions().ConfigureAwait(false);
    }

    #endregion

    #region Cross-chain

    public async Task<IReadOnlyList<SparkCrossChainRoute>> GetCrossChainRoutesAsync(
        string address,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrEmpty(address);

        var details = await ParseCrossChainAddressAsync(address).ConfigureAwait(false);
        var routes = await _sdk
            .GetCrossChainRoutes(new CrossChainRouteFilter.Send(details, deliveryMethod: null))
            .ConfigureAwait(false);

        RequireRoutes(routes?.Length ?? 0, address);
        return routes!.Select(MapRoute).ToList();
    }

    /// <summary>
    /// Refuses an empty route table, because an empty route table is not an answer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Split out as a static so the rule is testable without a live SDK — everything else on this class needs
    /// the native handle, and this is the one decision here that is pure policy rather than translation.
    /// </para>
    /// <para>
    /// With <c>Config.crossChainConfig</c> unset the SDK answers every route query with an empty array and
    /// <em>no error</em>; the spike watched the identical call go from 0 routes to 54 purely by setting it. The
    /// plugin sets that config on every mainnet connect, so an empty result means something upstream of the
    /// merchant is wrong — and reporting it as "no routes available" would send them off changing chains to fix
    /// a configuration fault.
    /// </para>
    /// </remarks>
    internal static void RequireRoutes(int count, string address)
    {
        if (count == 0)
            throw new SparkCrossChainNotConfiguredException(address);
    }

    public async Task<SparkCrossChainQuote> QuoteCrossChainAsync(
        SparkCrossChainRoute route,
        string recipientAddress,
        SparkSendAmount amount,
        uint? maxSlippageBps,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var (_, quote) = await PrepareCrossChainAsync(route, recipientAddress, amount, maxSlippageBps)
            .ConfigureAwait(false);
        return quote;
    }

    public async Task<SparkCrossChainSendResult> SendCrossChainAsync(
        SparkCrossChainRoute route,
        string recipientAddress,
        SparkSendAmount amount,
        uint? maxSlippageBps,
        string? idempotencyKey,
        Func<SparkCrossChainQuote, Task<string?>> approveQuote,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(amount);
        ArgumentNullException.ThrowIfNull(approveQuote);

        // Asserted, not silently corrected. The SDK *rejects* an idempotency key on any send with a token
        // transfer leg — "Idempotency key is not supported for payments with a token transfer leg", raised as
        // InvalidInput — so dropping the key here would turn a caller's false belief that it has deduplication
        // into a successful send it thinks is replayable. Failing loudly, before anything moves, is the only
        // safe reading: the caller has to have chosen the token-path recovery strategy instead.
        if (idempotencyKey is not null && !amount.SupportsIdempotencyKey)
        {
            throw new InvalidOperationException(
                "A cross-chain send funded from a token balance cannot carry an idempotency key — the SDK "
                + "rejects one outright. Persist the provider quote id before sending and reconcile against it "
                + "instead; never re-send blind.");
        }

        var (prepared, quote) = await PrepareCrossChainAsync(route, recipientAddress, amount, maxSlippageBps)
            .ConfigureAwait(false);

        // Awaited before the send: the caller persists the committed quote id here, and on the token path that
        // write is the whole crash-recovery story.
        var rejection = await approveQuote(quote).ConfigureAwait(false);
        if (rejection is not null)
        {
            _logger.LogInformation(
                "Store {StoreId}: refused a cross-chain send of {Amount} to {Address} on {Chain}: {Reason}",
                _storeId, amount, recipientAddress, route.Chain, rejection);
            return new SparkCrossChainSendResult(null, quote, rejection);
        }

        // options: null — SendPaymentOptions has no cross-chain variant at all (only BitcoinAddress,
        // Bolt11Invoice and SparkAddress), so there is nothing to pass and nothing to choose.
        var response = await _sdk
            .SendPayment(new SendPaymentRequest(prepared, null, idempotencyKey))
            .ConfigureAwait(false);

        return new SparkCrossChainSendResult(
            SparkPaymentMapper.Map(response.payment, _bolt11Parser), quote, null);
    }

    /// <summary>
    /// One <c>PrepareSendPayment</c> against a cross-chain route, with the response's own claims checked.
    /// </summary>
    /// <remarks>
    /// The cast on <c>paymentMethod</c> is the same assertion the cooperative-exit path makes and for the same
    /// reason: it is what distinguishes a destination the SDK resolved as a cross-chain address from one it
    /// resolved as something else, and sending on the wrong rail puts money in the wrong place. No fee policy is
    /// requested — the documented behaviour is that <c>feePolicy</c> is ignored on cross-chain conversion sends,
    /// so asking for one and then asserting it came back would assert a promise the SDK never makes.
    /// </remarks>
    private async Task<(PrepareSendPaymentResponse Prepared, SparkCrossChainQuote Quote)> PrepareCrossChainAsync(
        SparkCrossChainRoute route,
        string recipientAddress,
        SparkSendAmount amount,
        uint? maxSlippageBps)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentException.ThrowIfNullOrEmpty(recipientAddress);
        ArgumentNullException.ThrowIfNull(amount);

        if (route.Handle is not CrossChainRoutePair pair)
        {
            throw new InvalidOperationException(
                "This cross-chain route did not come from the SDK's own route table. The SDK is given back the "
                + "route object it produced, because a reconstructed one is not what the provider quoted.");
        }

        var (sdkAmount, tokenIdentifier) = ToSdkAmount(amount);

        var prepared = await _sdk.PrepareSendPayment(new PrepareSendPaymentRequest(
                new SdkPaymentRequest.CrossChain(recipientAddress, pair, maxSlippageBps, null),
                amount: sdkAmount,
                tokenIdentifier: tokenIdentifier))
            .ConfigureAwait(false);

        if (prepared.paymentMethod is not SendPaymentMethod.CrossChainAddress crossChain)
        {
            throw new InvalidOperationException(
                $"Spark resolved the cross-chain destination as {prepared.paymentMethod.GetType().Name} rather "
                + "than a cross-chain address; refusing to send.");
        }

        // The prepared payment's recipient is an echo from the provider, and every guard downstream of here is
        // amount-shaped — none of them would notice the money going to the right chain at the wrong address.
        // Case-insensitive because the request may carry an EIP-55 mixed-case address and the echo a lowercased
        // one: those are the same account, and a checksum-only difference is not a redirection.
        if (!string.Equals(crossChain.recipientAddress, recipientAddress, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Spark prepared this cross-chain send for {crossChain.recipientAddress}, which is not the "
                + "destination that was requested; refusing to send.");
        }

        var context = crossChain.providerContext as CrossChainProviderContext.Orchestra;

        return (prepared, new SparkCrossChainQuote(
            MapRoute(crossChain.route),
            crossChain.recipientAddress,
            SparkPaymentMapper.ToSats(crossChain.amountIn),
            crossChain.assetAmountIn,
            crossChain.estimatedOut,
            crossChain.feeAmount,
            crossChain.serviceFeeAmount,
            crossChain.serviceFeeAsset,
            ToLong(crossChain.sourceTransferFeeSats),
            ParseExpiry(crossChain.expiresAt),
            context?.quoteId,
            context?.depositAddress));
    }

    /// <summary>
    /// The single place the SDK's <c>amount</c> and <c>tokenIdentifier</c> arguments are produced.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This method is the whole mitigation for the unit trap.</b> The SDK takes the two as independent
    /// positional parameters and silently reinterprets the first according to the second — satoshi with no token
    /// identifier, token base units with one — so the only structural defence is to make it impossible to set
    /// one without the other. Both come out of this one switch over
    /// <see cref="SparkSendAmount"/>'s two cases, so there is no expression anywhere in the plugin that can
    /// produce a mismatched pair.
    /// </para>
    /// <para>
    /// Nothing above this line ever sees a bare number for either.
    /// </para>
    /// </remarks>
    internal static (BigInteger Amount, string? TokenIdentifier) ToSdkAmount(SparkSendAmount amount) =>
        amount switch
        {
            SparkSendAmount.Bitcoin bitcoin => (new BigInteger(bitcoin.Sats), (string?)null),
            SparkSendAmount.Token token => (token.BaseUnits, token.Identifier.Value),
            _ => throw new ArgumentOutOfRangeException(nameof(amount), amount, "Unknown send amount unit.")
        };

    /// <summary>
    /// Resolves an address into the SDK's own cross-chain address details.
    /// </summary>
    /// <remarks>
    /// <c>Parse</c> is offline and needs no operator, so this is a free validity check as well as a conversion.
    /// A bare EVM address carries <b>no chain</b> — <c>chainId</c> and <c>contractAddress</c> both come back
    /// null — which is why the destination chain is a separate setting rather than something inferred from the
    /// address.
    /// </remarks>
    private async Task<CrossChainAddressDetails> ParseCrossChainAddressAsync(string address)
    {
        var parsed = await _sdk.Parse(address).ConfigureAwait(false);
        if (parsed is InputType.CrossChainAddress crossChain)
            return crossChain.v1;

        throw new SdkException.InvalidInput(
            $"@v1=Spark read this as {parsed.GetType().Name} rather than an address on another chain.");
    }

    private static SparkCrossChainRoute MapRoute(CrossChainRoutePair pair) => new(
        pair.provider switch
        {
            CrossChainProvider.Orchestra => SparkCrossChainProvider.Orchestra,
            CrossChainProvider.Boltz => SparkCrossChainProvider.Boltz,
            _ => SparkCrossChainProvider.Unknown
        },
        pair.chain,
        pair.chainId,
        pair.asset,
        pair.contractAddress,
        pair.decimals,
        // acceptedAssets (0.26) is the Spark side of the route: what a send can be funded from, and what a
        // receive can land as. The per-asset amount limits riding on it are read by the receive path; a send
        // only needs to know which of the two balances can fund it.
        pair.acceptedAssets is null
            ? []
            : pair.acceptedAssets
                .Select(accepted => accepted.asset is SparkAsset.Token
                    ? SparkCrossChainSource.Token
                    : SparkCrossChainSource.Bitcoin)
                .Distinct()
                .ToList(),
        pair);

    public async Task<IReadOnlyList<SparkCrossChainReceiveRoute>> GetCrossChainReceiveRoutesAsync(
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
#if FLINT_REGTEST_SIMULATOR
        return _stablecoinSimulator.Routes;
#else

        // contractAddress: null lists every source; the caller filters by asset. The SDK already leaves out routes
        // this wallet could not complete (#1141) and ones the provider only takes with a refund address (TON),
        // which a receive cannot carry because the payer is not known when the quote is made.
        var routes = await _sdk
            .GetCrossChainRoutes(
                new CrossChainRouteFilter.Receive(contractAddress: null, deliveryMethod: null))
            .ConfigureAwait(false);

        return routes is null ? [] : routes.Select(MapReceiveRoute).ToList();
#endif
    }

    public async Task<SparkCrossChainReceiveQuote> ReceiveCrossChainAsync(
        SparkCrossChainReceiveRoute route,
        BigInteger amount,
        uint maxSlippageBps,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(route);
        if (amount <= BigInteger.Zero)
            throw new ArgumentOutOfRangeException(nameof(amount), amount, "A cross-chain receive needs an amount.");
#if FLINT_REGTEST_SIMULATOR
        return _stablecoinSimulator.Quote(route, amount, maxSlippageBps);
#else

        if (route.Handle is not CrossChainRoutePair pair)
        {
            throw new InvalidOperationException(
                "This cross-chain route did not come from the SDK's own route table. The SDK is given back the "
                + "route object it produced, because a reconstructed one is not what the provider quoted.");
        }

        var response = await _sdk.ReceivePayment(new ReceivePaymentRequest(
                new ReceivePaymentMethod.CrossChain(
                    pair,
                    amount,
                    // null: the SDK lands the wallet's active Stable Balance token when the route can deliver it,
                    // and sats otherwise. Forcing Bitcoin would convert a dollar-holding store's receipt to
                    // bitcoin and then straight back, paying the spread twice.
                    destination: null,
                    // The payer covers the provider's fee, which is BTCPay's model for a network fee too: the
                    // invoice asks for its price plus the cost of this route.
                    feeMode: CrossChainFeeMode.FeesExcluded,
                    maxSlippageBps: maxSlippageBps,
                    targetOverpayBps: null,
                    // The payer is not known when a BTCPay checkout quote is made, so no refund address can be
                    // supplied here; the provider refunds the sending address when that is safe.
                    refundAddress: null)))
            .ConfigureAwait(false);

        // Asserted rather than assumed: an address with no quote behind it is one no payer should be shown.
        // The received amount is checked too, and against zero specifically because a zero (or negative) answer
        // is not merely unusable — it slips past a fee-share check downstream, since a quote that lands nothing
        // costs the payer nothing, and on settlement the credited amount is what the provider delivers. A
        // mispriced or degenerate provider answer must be refused here, at the boundary.
        if (response.crossChainInfo is not { } info
            || string.IsNullOrWhiteSpace(info.depositAddress)
            || info.depositAmount <= BigInteger.Zero
            || info.expectedReceivedAmount <= BigInteger.Zero)
        {
            throw new InvalidOperationException(
                "Spark returned a cross-chain receive without a deposit address, a deposit amount and an "
                + "expected received amount; refusing to show it to a payer.");
        }

        return new SparkCrossChainReceiveQuote(
            route,
            info.depositAddress,
            info.depositAmount,
            info.expectedReceivedAmount,
            string.IsNullOrWhiteSpace(info.destinationAsset) ? "BTC" : info.destinationAsset,
            string.IsNullOrWhiteSpace(info.tokenIdentifier) ? null : info.tokenIdentifier,
            info.serviceFeeAmount,
            string.IsNullOrWhiteSpace(info.serviceFeeAsset) ? null : info.serviceFeeAsset,
            FromUnixSeconds(info.expiresAt),
            string.IsNullOrWhiteSpace(response.paymentRequest) ? info.depositAddress : response.paymentRequest);
#endif
    }

    internal static SparkCrossChainReceiveRoute MapReceiveRoute(CrossChainRoutePair pair)
    {
        var accepted = pair.acceptedAssets ?? [];
        var bitcoin = accepted.FirstOrDefault(asset => asset.asset is SparkAsset.Bitcoin);

        return new SparkCrossChainReceiveRoute(
            pair.provider switch
            {
                CrossChainProvider.Orchestra => SparkCrossChainProvider.Orchestra,
                CrossChainProvider.Boltz => SparkCrossChainProvider.Boltz,
                _ => SparkCrossChainProvider.Unknown
            },
            pair.chain,
            string.IsNullOrWhiteSpace(pair.chainId) ? null : pair.chainId,
            pair.asset,
            string.IsNullOrWhiteSpace(pair.contractAddress) ? null : pair.contractAddress,
            pair.decimals,
            LandsAsBitcoin: bitcoin is not null,
            LandsAsToken: accepted.Any(asset => asset.asset is SparkAsset.Token),
            BitcoinLimits: bitcoin?.limits is { } limits
                ? new SparkCrossChainLimits(limits.minAmount, limits.maxAmount, limits.minUsdCents, limits.maxUsdCents)
                : null,
            Handle: pair);
    }

    /// <summary>A unix-seconds expiry, clamped so a malformed value cannot throw out of a checkout.</summary>
    private static DateTimeOffset FromUnixSeconds(ulong unixSeconds)
    {
        const long maxUnixSeconds = 253_402_300_799; // 9999-12-31T23:59:59Z, the limit DateTimeOffset accepts.
        return DateTimeOffset.FromUnixTimeSeconds(unixSeconds > maxUnixSeconds ? maxUnixSeconds : (long)unixSeconds);
    }

    /// <remarks>
    /// The cross-chain quote reports its expiry as an ISO-8601 <em>string</em>, where the cooperative-exit quote
    /// reports its own as a Unix <c>ulong</c>. An unparseable value is treated as already expired rather than as
    /// never expiring: the failure mode of the first is one wasted re-quote, and of the second is committing to
    /// a quote the provider has already dropped.
    /// </remarks>
    private static DateTimeOffset ParseExpiry(string? expiresAt) =>
        DateTimeOffset.TryParse(
            expiresAt,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : DateTimeOffset.MinValue;

    #endregion

    #region Unilateral exit

    public async Task<SparkExitQuote> PrepareUnilateralExitAsync(
        ulong feeRateSatPerVbyte,
        string destinationAddress,
        IReadOnlyList<string>? leafIds,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var prepared = await PrepareExitAsync(feeRateSatPerVbyte, destinationAddress, leafIds)
            .ConfigureAwait(false);
        return MapExitQuote(prepared);
    }

    public async Task<SparkExitResult> UnilateralExitAsync(
        ulong feeRateSatPerVbyte,
        string destinationAddress,
        IReadOnlyList<string>? leafIds,
        IReadOnlyList<SparkExitFundingUtxo> fundingUtxos,
        byte[]? fundingSecretKey,
        Func<SparkExitQuote, string?> approveQuote,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(fundingUtxos);
        ArgumentNullException.ThrowIfNull(approveQuote);

        // Quoted inside this call rather than accepted from the caller, for the same reason as before the SDK
        // change: a quote describes the wallet's tree, which moves under it, and 0.25 made the quote the thing
        // the build consumes rather than an argument it re-derives from. A caller that held one across a
        // request boundary would hand back a document describing leaves the wallet no longer has.
        var prepared = await PrepareExitAsync(feeRateSatPerVbyte, destinationAddress, leafIds)
            .ConfigureAwait(false);
        var quote = MapExitQuote(prepared);

        // Asserted rather than left to the SDK, and asserted against *this* quote rather than a caller's, since
        // the quote is what says whether any step needs funding. Skipping the check when the quote asks for
        // funding would let a caller that simply never found a UTXO reach the SDK, which fails somewhere inside
        // the build with no indication of what was missing; a zero-length key produces a signer that signs
        // nothing.
        //
        // The reverse case is not an error and must not be treated as one: a quote whose leaves are all
        // cooperative — or whose unilateral leaves have their fees built into on-chain transactions — reports no
        // funding, and the SDK's contract is then to be given no funding inputs and no signer. Demanding either
        // would leave an operator unable to recover funds that need nothing from them.
        if (quote.RequiresFunding)
        {
            if (fundingUtxos.Count == 0)
            {
                throw new ArgumentException(
                    "This recovery needs at least one confirmed funding output to pay its on-chain fees.",
                    nameof(fundingUtxos));
            }

            if (fundingSecretKey is null || fundingSecretKey.Length == 0)
            {
                throw new ArgumentException(
                    "This recovery needs the private key for its funding outputs so the CPFP transactions can "
                    + "be signed.",
                    nameof(fundingSecretKey));
            }
        }

        var inputs = quote.RequiresFunding
            ? fundingUtxos.Select(ToSdkFundingInput).ToArray()
            : [];

        var rejection = approveQuote(quote);
        if (rejection is not null)
        {
            _logger.LogInformation(
                "Store {StoreId}: refused to build a recovery recovering {RecoverableSat} sat for "
                + "{FeeSat} sat in fees: {Reason}",
                _storeId, quote.RecoverableValueSat, quote.TotalFeeSat, rejection);
            throw new SparkExitRefusedException(rejection);
        }

        // A one-shot signer over the funding key, or none when there is nothing to sign. Created after the veto
        // so a refused exit never materialises key material, and disposed in a finally because the binding's
        // implementation owns a native handle.
        var signer = quote.RequiresFunding && fundingSecretKey is not null
            ? BreezSdkSparkMethods.SingleKeyCpfpSigner(fundingSecretKey)
            : null;
        try
        {
            RecoverFundsResponse response;
            try
            {
                // The signer is nullable in the binding, and null is its contract for "nothing to sign": a
                // recovery with no funding step has no CPFP child for a key to pay for.
                response = await _sdk
                    .RecoverFunds(new RecoverFundsRequest(prepared, inputs), signer)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (SparkErrors.TranslateUnilateralExit(ex) is { } typed)
            {
                // A funding shortfall means the outputs were wrong, not that the exit is impossible, and it
                // built and broadcast nothing. Raised as a typed exception so the service above can put the
                // SDK's own number in front of an operator.
                throw typed;
            }

            var transactions = MapExitTransactions(response.transactions);
            var failed = MapFailedLeaves(response.failed);
            _logger.LogInformation(
                "Store {StoreId}: built a recovery over {LeafCount} leaves recovering {RecoverableSat} sat for "
                + "{FeeSat} sat in fees, as {TxCount} signed transactions ({CooperativeCount} cooperative). "
                + "Nothing has been broadcast",
                _storeId, response.leaves?.Length ?? 0, ToLong(response.recoverableValueSats),
                ToLong(response.totalFeeSats), transactions.Count,
                transactions.Count(tx => tx.Kind is SparkExitTxKind.Cooperative));

            if (failed.Count > 0)
            {
                // Not a failure of the build, and not silent either: the operators co-sign leaf by leaf, so the
                // set above is a complete recovery of everything except these leaves, each of which needs an
                // attempt of its own. An operator who is shown only the totals would believe the whole balance
                // is on its way.
                _logger.LogWarning(
                    "Store {StoreId}: Spark built no cooperative recovery for {FailedCount} leaf(s): {Reasons}",
                    _storeId, failed.Count,
                    string.Join("; ", failed.Select(leaf => leaf.LeafId + " — " + leaf.Reason)));
            }

            return new SparkExitResult(
                ToLong(response.recoverableValueSats),
                ToLong(response.totalFeeSats),
                response.feeRateSatPerVbyte,
                response.destination,
                transactions,
                MapExitLeaves(response.leaves),
                failed);
        }
        finally
        {
            // The interface the binding exposes is not IDisposable; its generated implementation is.
            if (signer is IDisposable disposable)
                disposable.Dispose();
        }
    }

    public async Task<SparkExitProgress> CheckUnilateralExitAsync(
        SparkExitResult exit,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(exit);

        var request = new CheckRecoverFundsRequest(ToSdkExit(exit));
        var checkedExit = await _sdk.CheckRecoverFunds(request).ConfigureAwait(false);

        var verdict = checkedExit.verdict switch
        {
            RecoveryVerdict.Done => SparkExitVerdict.Done,
            RecoveryVerdict.Redo => SparkExitVerdict.Redo,
            RecoveryVerdict.Valid => SparkExitVerdict.Valid,
            _ => throw new ArgumentOutOfRangeException(
                nameof(exit), checkedExit.verdict?.GetType().Name,
                "Spark returned a recovery verdict this plugin does not know.")
        };

        return new SparkExitProgress(
            verdict,
            ToLong(checkedExit.recovery.recoverableValueSats),
            ToLong(checkedExit.recovery.totalFeeSats),
            MapExitTransactions(checkedExit.recovery.transactions));
    }

    /// <summary>
    /// Exports the SDK's unilateral-exit backup blob for this wallet.
    /// </summary>
    /// <remarks>
    /// See <see cref="ISparkSdkClient.ExportUnilateralExitStateAsync"/>: this is the one thing that makes the
    /// exit data survivable without the operators, and it is sensitive because it describes the wallet's whole
    /// balance and its history.
    /// </remarks>
    public async Task<string> ExportUnilateralExitStateAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var exported = await _sdk.ExportUnilateralExitState().ConfigureAwait(false);
        return exported.exitState;
    }

    public async Task<SparkExitStateImport> ImportUnilateralExitStateAsync(
        string exitState,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(exitState);

        var imported = await _sdk
            .ImportUnilateralExitState(new ImportUnilateralExitStateRequest(exitState))
            .ConfigureAwait(false);

        return new SparkExitStateImport(
            imported.importedLeaves, imported.skippedForeignLeaves,
            imported.skippedConflictingLeaves, imported.skippedChains);
    }

    /// <summary>
    /// One <c>PrepareRecoverFunds</c>, with the response's own echo of the request checked.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The check is the same discipline <see cref="PrepareOnchainAsync"/> applies to <c>feePolicy</c>, and it
    /// matters more here: the prepared response is handed straight back to <c>RecoverFunds</c>, which builds
    /// and signs against <em>its</em> destination and rate rather than against the arguments passed here. If
    /// those ever disagreed, the operator would be handed signed transactions paying somewhere else.
    /// </para>
    /// <para>
    /// <c>fundingStrategy</c> is left null, which is the SDK's default of per-branch funding: the plugin spends
    /// one funding UTXO and lets the SDK fan it out. Per-node funding exists to sign several fee rates in
    /// advance from several UTXOs, which is a mobile wallet's concern; a merchant exits once, at one rate, and
    /// one UTXO is the funding requirement the page shows.
    /// </para>
    /// </remarks>
    private async Task<PrepareRecoverFundsResponse> PrepareExitAsync(
        ulong feeRateSatPerVbyte,
        string destinationAddress,
        IReadOnlyList<string>? leafIds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationAddress);
        ArgumentOutOfRangeException.ThrowIfZero(feeRateSatPerVbyte);

        var prepared = await _sdk.PrepareRecoverFunds(new PrepareRecoverFundsRequest(
                feeRateSatPerVbyte,
                destinationAddress,
                ToSdkLeafSelection(leafIds),
                // P2WPKH is the only funding kind offered. The SDK also accepts P2TR and an arbitrary script,
                // and neither is a choice a merchant makes: the funding key is derived on one fixed path, and a
                // funding kind that disagrees with the input supplied later produces a signature that does not
                // verify.
                ToSdkFundingKind(),
                fundingStrategy: null))
            .ConfigureAwait(false);

        RequireQuoteEchoesRequest(prepared, feeRateSatPerVbyte, destinationAddress);
        return prepared;
    }

    /// <summary>
    /// The funding kind every exit in this plugin is quoted with.
    /// </summary>
    /// <remarks>
    /// Named once, because the quote and the build have to agree on it. <see cref="ToSdkFundingInput"/> builds
    /// the P2WPKH half of the same decision, and the two are deliberately adjacent so a future funding kind
    /// cannot be added to one without the other.
    /// </remarks>
    internal static CpfpFundingKind ToSdkFundingKind() => new CpfpFundingKind.P2wpkh();

    /// <summary>
    /// Refuses a quote that does not describe the exit that was asked for.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Split out as a static so the rule is testable without a live SDK, like
    /// <see cref="RequireRoutes"/>.
    /// </para>
    /// <para>
    /// The destination comparison ignores case because bech32 and bech32m are case-insensitive and an
    /// operator's address may be pasted in either form, while still catching the failure this exists for: a
    /// response describing a <em>different</em> address. The fee rate is a plain integer echo with no
    /// normalisation possible, so it is compared exactly.
    /// </para>
    /// </remarks>
    internal static void RequireQuoteEchoesRequest(
        PrepareRecoverFundsResponse prepared,
        ulong feeRateSatPerVbyte,
        string destinationAddress)
    {
        ArgumentNullException.ThrowIfNull(prepared);

        if (!string.Equals(prepared.destination, destinationAddress, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Spark quoted the recovery against a different destination address than the one "
                + "requested. The sweep transaction is signed against the quote, so this would pay somewhere "
                + "else; refusing to build.");
        }

        if (prepared.feeRateSatPerVbyte != feeRateSatPerVbyte)
        {
            throw new InvalidOperationException(
                $"Spark quoted the unilateral exit at {prepared.feeRateSatPerVbyte} sat/vB rather than the "
                + $"requested {feeRateSatPerVbyte} sat/vB. Every fee and the funding amount follow from the "
                + "rate, so refusing to build rather than funding against the wrong figure.");
        }
    }

    /// <remarks>
    /// <para>
    /// Null and empty are both automatic selection, because a caller that has no leaf ids and a caller that has
    /// an empty list mean the same thing, and <c>Specific([])</c> would be a request to recover nothing. Blank
    /// ids are rejected rather than filtered: a hole in a persisted leaf list means the resume would silently
    /// pin a smaller exit than the one the operator funded.
    /// </para>
    /// <para>
    /// <b>Automatic means <c>All</c>, not <c>RecoverableOnly</c>, and the difference is the whole point of this
    /// feature.</b> <c>RecoverableOnly</c> covers leaves that already left the balance — money the operators
    /// moved on-chain on their own. This plugin's exit exists for the other case: the operators have stopped
    /// cooperating, so the merchant's still-in-balance funds have to be walked out through their pre-signed
    /// tree. <c>All</c> is what the SDK documents for exactly that situation, and it is also what the previous
    /// SDK's <c>Auto</c> did. Picking <c>RecoverableOnly</c> here would quietly recover only the funds already
    /// out of reach and report "nothing worth recovering" for the balance the operator is trying to rescue.
    /// </para>
    /// </remarks>
    internal static ExitLeafSelection ToSdkLeafSelection(IReadOnlyList<string>? leafIds)
    {
        if (leafIds is null || leafIds.Count == 0)
            return new ExitLeafSelection.All();

        if (leafIds.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException(
                "A pinned leaf selection contains a blank leaf id, which would quote a different exit than the "
                + "one it is resuming.",
                nameof(leafIds));
        }

        return new ExitLeafSelection.Specific(leafIds.ToArray());
    }

    /// <remarks>
    /// P2WPKH only, matching the funding kind the prepare asks for. The value is clamped rather than wrapped on
    /// the way to the SDK's <c>u64</c>; a negative one is a caller bug and is refused, because an output the
    /// SDK believes is worth zero would be signed for a fee it cannot pay.
    /// </remarks>
    internal static CpfpInput ToSdkFundingInput(SparkExitFundingUtxo utxo)
    {
        ArgumentNullException.ThrowIfNull(utxo);
        ArgumentException.ThrowIfNullOrWhiteSpace(utxo.Txid);
        ArgumentException.ThrowIfNullOrWhiteSpace(utxo.PubkeyHex);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(utxo.ValueSat);

        return new CpfpInput.P2wpkh(utxo.Txid, utxo.Vout, ToUlong(utxo.ValueSat), utxo.PubkeyHex);
    }

    internal static SparkExitQuote MapExitQuote(PrepareRecoverFundsResponse prepared)
    {
        ArgumentNullException.ThrowIfNull(prepared);

        // Null funding is the SDK saying no step of this recovery has a CPFP child to pay for — every selected
        // leaf is cooperative, or is a unilateral one whose fees are built into the transactions already
        // on-chain. That is a complete answer, not a missing one: the build then takes no funding inputs and no
        // signer, so what must not happen is the page sizing an address for zero sat and waiting for sats that
        // nothing will ever spend.
        var funding = prepared.funding;

        return new SparkExitQuote(
            ToLong(prepared.recoverableValueSats),
            ToLong(prepared.totalFeeSats),
            funding is null ? 0 : ToLong(funding.singleUtxoSats),
            MapExitLeaves(prepared.leaves),
            ToLong(prepared.fanoutFeeSats),
            funding?.perBranch is null
                ? []
                : funding.perBranch
                    .Select(branch => new SparkExitBranchFunding(branch.leafId, ToLong(branch.fundingSats)))
                    .ToList(),
            prepared.feeRateSatPerVbyte,
            prepared.destination,
            MapFinishedLeafIds(prepared.exitChainState),
            RequiresFunding: funding is not null,
            MapSkippedLeaves(prepared.skipped));
    }

    /// <summary>
    /// The leaves the quote looked at and left out, with the SDK's reason spelled out.
    /// </summary>
    /// <remarks>
    /// Every level is null-tolerant, like <see cref="MapFinishedLeafIds"/>: this runs on a request path and the
    /// binding's arrays are reference types.
    /// </remarks>
    internal static IReadOnlyList<SparkExitSkippedLeaf> MapSkippedLeaves(SkippedLeaf[]? skipped) =>
        skipped is null
            ? []
            : skipped
                .Where(leaf => leaf is not null && !string.IsNullOrWhiteSpace(leaf.leafId))
                .Select(leaf => new SparkExitSkippedLeaf(
                    leaf.leafId, ToLong(leaf.valueSats), DescribeSkippedReason(leaf.reason)))
                .ToList();

    /// <remarks>
    /// <para>
    /// A sentence rather than a mirrored enum, because this is shown to an operator and nothing branches on it.
    /// </para>
    /// <para>
    /// <b>An unknown reason falls back to a description instead of throwing, unlike every other mapping on this
    /// seam.</b> The rule everywhere else is that an unrecognised SDK variant is a hard failure, because the
    /// alternatives are guessing how to move money. Here the information is a label on a leaf that is <em>not</em>
    /// being recovered: refusing the whole quote over one addition to the SDK's reason union would take a
    /// recoverable balance away from an operator, which is the failure this feature exists to prevent.
    /// </para>
    /// </remarks>
    internal static string DescribeSkippedReason(SkippedLeafReason? reason) => reason switch
    {
        SkippedLeafReason.FeeExceedsValue =>
            "recovering it would cost more than it is worth at this fee rate",
        SkippedLeafReason.FundsNotFound =>
            "Spark could not find its funds on-chain",
        SkippedLeafReason.Unverified =>
            "Spark could not look up its funds this time; quoting again may include it",
        SkippedLeafReason.OperatorsUnavailable =>
            "Spark could not reach the operators to locate its funds; quoting again may include it",
        SkippedLeafReason.NotRecoverable notRecoverable
            when !string.IsNullOrWhiteSpace(notRecoverable.message) =>
            "no recovery can be built for it: " + notRecoverable.message,
        SkippedLeafReason.NotRecoverable =>
            "no recovery can be built for it",
        null => "Spark did not say why",
        _ => "Spark gave a reason this plugin does not recognise (" + reason.GetType().Name + ")"
    };

    /// <remarks>
    /// One sentence per cooperative failure. The two fee fields on <c>ReplacementFeeTooLow</c> are named because
    /// they are what the operator has to act on: an earlier recovery of the same leaf is on the network and this
    /// one pays too little to replace it, so the retry needs a rate at or above the one reported.
    /// </remarks>
    internal static string DescribeCooperativeFailure(CooperativeRecoveryError? error) => error switch
    {
        CooperativeRecoveryError.OperatorsUnavailable unavailable when !string.IsNullOrWhiteSpace(unavailable.message) =>
            "the operators could not co-sign it: " + unavailable.message,
        CooperativeRecoveryError.OperatorsUnavailable =>
            "the operators could not co-sign it",
        CooperativeRecoveryError.ReplacementFeeTooLow low =>
            string.Format(
                CultureInfo.InvariantCulture,
                "an earlier recovery of it is already on the network and this one pays too little to replace "
                + "it; retry at {0} sat/vB ({1:N0} sat)",
                low.requiredFeeRateSatPerVbyte, ToLong(low.requiredFeeSats)),
        CooperativeRecoveryError.Generic generic when !string.IsNullOrWhiteSpace(generic.message) =>
            "the operators refused to co-sign it: " + generic.message,
        CooperativeRecoveryError.Generic => "the operators refused to co-sign it",
        null => "Spark did not say why",
        _ => "Spark gave a reason this plugin does not recognise (" + error.GetType().Name + ")"
    };

    /// <summary>
    /// The leaves the prepare's chain read shows as finished: a refund that was swept, or a branch the exit can
    /// no longer continue.
    /// </summary>
    /// <remarks>
    /// These are exactly the leaves the SDK drops from a quote even when they are named
    /// (<c>drop_finished_leaves</c>), so they are what lets a caller tell "done" apart from "missing from local
    /// storage" when a pinned leaf does not come back. Every level is null-tolerant: the binding's records are
    /// reference types a future SDK may leave unset, and this runs on a request path.
    /// </remarks>
    internal static IReadOnlyList<string> MapFinishedLeafIds(ExitChainState? state)
    {
        if (state is null)
            return [];

        var swept = (state.refunds ?? [])
            .Where(refund => refund?.state is ExitRefundState.Swept)
            .Select(refund => refund.leafId);

        return swept
            .Concat(state.stoppedLeafIds ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static IReadOnlyList<SparkExitLeaf> MapExitLeaves(RecoverFundsLeaf[]? leaves) =>
        leaves is null
            ? []
            : leaves
                .Where(leaf => leaf is not null && !string.IsNullOrWhiteSpace(leaf.leafId))
                .Select(leaf => new SparkExitLeaf(
                    leaf.leafId, ToLong(leaf.valueSats), MapRecoveryMethod(leaf.method)))
                .ToList();

    /// <remarks>
    /// Mapped by name, and an unknown variant is a hard failure. The method decides whether the page asks an
    /// operator for Bitcoin, so a guess here would be a wrong instruction about money — but note the SDK only
    /// has two, and neither is a shape this plugin has to interpret to build anything.
    /// </remarks>
    internal static SparkExitRecoveryMethod MapRecoveryMethod(RecoveryMethod method) => method switch
    {
        RecoveryMethod.Cooperative => SparkExitRecoveryMethod.Cooperative,
        RecoveryMethod.Unilateral => SparkExitRecoveryMethod.Unilateral,
        _ => throw new ArgumentOutOfRangeException(
            nameof(method), method,
            "Spark said a leaf would be recovered by a method this plugin does not know.")
    };

    private static IReadOnlyList<SparkExitTransaction> MapExitTransactions(
        RecoveryTransaction[]? transactions) =>
        transactions is null ? [] : transactions.Select(MapExitTransaction).ToList();

    private static IReadOnlyList<SparkExitFailedLeaf> MapFailedLeaves(CooperativeRecoveryFailure[]? failed) =>
        failed is null
            ? []
            : failed
                .Where(failure => failure is not null && !string.IsNullOrWhiteSpace(failure.leafId))
                .Select(failure => new SparkExitFailedLeaf(
                    failure.leafId, DescribeCooperativeFailure(failure.error)))
                .ToList();

    /// <summary>
    /// Rebuilds an SDK exit response from the stored result, to hand back to <c>CheckUnilateralExit</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>CheckUnilateralExit</c> reads the chain and nothing else — no wallet, no leaves, no signer, no
    /// funding — which is what makes an exit followable on a device that has lost everything but the stored
    /// response. So the reconstruction is exact rather than approximate: every transaction is handed back with
    /// the status the stored copy carries, because the SDK replaces those statuses from the chain and would
    /// otherwise be judging a set whose <c>dependsOn</c> edges had been quietly dropped.
    /// </para>
    /// <para>
    /// The fields the check does not read (<c>cpfpFeeSat</c>, <c>fanoutFeeSat</c>, <c>sweepFeeSat</c>) are
    /// reconstructed as zero rather than as their real values, because the plugin's persisted
    /// <see cref="SparkExitResult"/> does not keep them — it keeps the two totals an operator is shown. That is
    /// a deliberate omission and not an oversight: adding fields to the record for numbers nothing reads would
    /// be cargo, and the verdict and the per-transaction statuses are what the follow-up flow acts on.
    /// </para>
    /// </remarks>
    internal static RecoverFundsResponse ToSdkExit(SparkExitResult exit)
    {
        ArgumentNullException.ThrowIfNull(exit);

        return new RecoverFundsResponse(
            ToUlong(exit.RecoverableValueSat),
            ToUlong(exit.TotalFeeSat),
            cooperativeFeeSats: 0,
            cpfpFeeSats: 0,
            fanoutFeeSats: 0,
            refundFeeSats: 0,
            sweepFeeSats: 0,
            exit.Leaves.Select(leaf => new RecoverFundsLeaf(
                leaf.LeafId,
                ToUlong(leaf.ValueSat),
                // Unknown reads as unilateral on the way back in, which is the pessimistic direction: a
                // unilateral leaf is the one that needs funding and operator-free work. The check does not
                // branch on it — it reads the chain, the transactions and their statuses — and the plugin's
                // record keeps leaf ids rather than methods, so this is the one field the reconstruction
                // cannot reproduce exactly. It is named here rather than left to look like an oversight.
                leaf.Method is { } method ? ToSdkRecoveryMethod(method) : RecoveryMethod.Unilateral))
                .ToArray(),
            // The cooperative leaves the operators refused, reconstructed from what the build reported. The
            // check does not read them, but a null here would be a different response from the one the SDK
            // returned, and the point of this reconstruction is to hand back the same document.
            exit.Failed?.Select(failure => new CooperativeRecoveryFailure(
                failure.LeafId,
                outputTxid: string.Empty,
                outputVout: 0,
                // The error union is what the reason was rendered from; a Generic carrying the same sentence
                // is the only lossless-enough reconstruction, and nothing downstream parses it.
                new CooperativeRecoveryError.Generic(failure.Reason))).ToArray()
                ?? [],
            exit.Transactions.Select(ToSdkExitTransaction).ToArray(),
            // Not needed by the check, and not reconstructible from what is stored: the funding outputs are
            // followed by the SDK at build time, and an exit that is being followed does not rebuild.
            fundingInputs: [],
            exit.FeeRateSatPerVbyte,
            exit.Destination);
    }

    internal static RecoveryTransaction ToSdkExitTransaction(SparkExitTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        return new RecoveryTransaction(
            ToSdkExitTxKind(transaction.Kind),
            transaction.NodeId,
            transaction.Txid,
            transaction.TxHex,
            transaction.CpfpTxHex,
            transaction.CsvTimelockBlocks,
            transaction.DependsOn.ToArray(),
            ToSdkExitTxStatus(transaction.Status));
    }

    internal static RecoveryTxKind ToSdkExitTxKind(SparkExitTxKind kind) => kind switch
    {
        SparkExitTxKind.Cooperative => RecoveryTxKind.Cooperative,
        SparkExitTxKind.Fanout => RecoveryTxKind.FanOut,
        SparkExitTxKind.TreeNode => RecoveryTxKind.Node,
        SparkExitTxKind.Refund => RecoveryTxKind.Refund,
        SparkExitTxKind.Sweep => RecoveryTxKind.Sweep,
        _ => throw new ArgumentOutOfRangeException(
            nameof(kind), kind, "Unknown plugin recovery transaction kind.")
    };

    /// <remarks>
    /// The reverse of <see cref="MapRecoveryMethod"/>, for the reconstruction the check consumes.
    /// </remarks>
    internal static RecoveryMethod ToSdkRecoveryMethod(SparkExitRecoveryMethod method) => method switch
    {
        SparkExitRecoveryMethod.Cooperative => RecoveryMethod.Cooperative,
        SparkExitRecoveryMethod.Unilateral => RecoveryMethod.Unilateral,
        _ => throw new ArgumentOutOfRangeException(
            nameof(method), method, "Unknown plugin leaf recovery method.")
    };

    private static ExitTransactionStatus ToSdkExitTxStatus(SparkExitTxStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);

        return status.Readiness switch
        {
            SparkExitTxReadiness.Confirmed => new ExitTransactionStatus.Confirmed(status.BlockHeight),
            SparkExitTxReadiness.Ready => new ExitTransactionStatus.Ready(),
            SparkExitTxReadiness.Unverified => new ExitTransactionStatus.Unverified(),
            // The plugin collapses the SDK's two waiting cases into one, because what a merchant needs to know
            // is "not yet" and, when it is a timelock, from which height. Handing it back as
            // WaitingForDependencies is the safe reconstruction: both are "do not broadcast", and the SDK
            // replaces the status from the chain on the way out anyway.
            _ => new ExitTransactionStatus.WaitingForDependencies()
        };
    }

    internal static SparkExitTransaction MapExitTransaction(RecoveryTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        return new SparkExitTransaction(
            MapExitTxKind(transaction.kind),
            transaction.nodeId,
            transaction.txid,
            transaction.txHex,
            transaction.cpfpTxHex,
            transaction.csvTimelockBlocks,
            transaction.dependsOn is null ? [] : transaction.dependsOn.ToList(),
            MapExitTxStatus(transaction.status));
    }

    /// <remarks>
    /// Mapped by name, and an unknown variant is a hard failure rather than a fallback. What a transaction is
    /// decides how it may be broadcast — alone, or packaged with a CPFP child — so a kind this plugin does not
    /// understand cannot be given broadcast instructions, and guessing would be instructions to lose money.
    /// Failing here costs nothing: the SDK has broadcast none of it.
    /// </remarks>
    internal static SparkExitTxKind MapExitTxKind(RecoveryTxKind kind) => kind switch
    {
        RecoveryTxKind.Cooperative => SparkExitTxKind.Cooperative,
        RecoveryTxKind.FanOut => SparkExitTxKind.Fanout,
        RecoveryTxKind.Node => SparkExitTxKind.TreeNode,
        RecoveryTxKind.Refund => SparkExitTxKind.Refund,
        RecoveryTxKind.Sweep => SparkExitTxKind.Sweep,
        _ => throw new ArgumentOutOfRangeException(
            nameof(kind), kind,
            "Spark returned a recovery transaction of a kind this plugin does not know how to broadcast.")
    };

    /// <summary>
    /// Collapses the SDK's status union onto the plugin's readiness plus whatever height that case carries.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Mapped by case rather than by ordinal, and an unknown case is a hard failure. <c>Ready</c> is the one
    /// answer that authorises a broadcast, so falling back to it for a variant this plugin has never seen would
    /// be exactly the wrong default — a new SDK state would arrive as permission to push a transaction out.
    /// </para>
    /// <para>
    /// The two waiting cases collapse into <see cref="SparkExitTxReadiness.Waiting"/> deliberately: a merchant
    /// needs to know "not yet" and, when it is a timelock, the height it unlocks at. Which of the SDK's two
    /// reasons it is changes nothing an operator does, and <see cref="SparkExitTxStatus.SpendableAtHeight"/>
    /// carries the part that does.
    /// </para>
    /// </remarks>
    internal static SparkExitTxStatus MapExitTxStatus(ExitTransactionStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);

        return status switch
        {
            ExitTransactionStatus.Confirmed confirmed =>
                new SparkExitTxStatus(SparkExitTxReadiness.Confirmed, BlockHeight: confirmed.blockHeight),
            ExitTransactionStatus.Ready =>
                new SparkExitTxStatus(SparkExitTxReadiness.Ready),
            ExitTransactionStatus.WaitingForTimelock timelock =>
                new SparkExitTxStatus(
                    SparkExitTxReadiness.Waiting, SpendableAtHeight: timelock.spendableAtHeight),
            ExitTransactionStatus.WaitingForDependencies =>
                new SparkExitTxStatus(SparkExitTxReadiness.Waiting),
            ExitTransactionStatus.Unverified =>
                new SparkExitTxStatus(SparkExitTxReadiness.Unverified),
            _ => throw new ArgumentOutOfRangeException(
                nameof(status), status.GetType().Name,
                "Spark returned a unilateral-exit transaction status this plugin does not know how to "
                + "broadcast; refusing to guess whether it is safe to send.")
        };
    }

    #endregion

    private static long ToLong(ulong value) => (long)Math.Min(value, long.MaxValue);

    private static ulong ToUlong(long value) => value < 0 ? 0UL : (ulong)value;

    public async Task DisconnectAsync()
    {
        if (_disposed)
            return;

        var listenerId = Interlocked.Exchange(ref _eventListenerId, null);
        if (listenerId is not null)
        {
            try
            {
                await _sdk.RemoveEventListener(listenerId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Non-fatal: Dispose below frees the handle, after which no listener can be invoked.
                _logger.LogWarning(ex, "Store {StoreId}: could not remove the Spark event listener", _storeId);
            }
        }

        try
        {
            await _sdk.Disconnect().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Store {StoreId}: Spark disconnect failed", _storeId);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            // Disconnect alone leaves the wallet live and still able to mint invoices; only Dispose
            // frees the native handle. Double-disposing is safe, and disposing without disconnecting
            // first is safe too.
            _sdk.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Store {StoreId}: disposing the Spark SDK instance failed", _storeId);
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(SparkSdkClient),
                $"The Spark wallet for store {_storeId} has been shut down.");
    }
}
