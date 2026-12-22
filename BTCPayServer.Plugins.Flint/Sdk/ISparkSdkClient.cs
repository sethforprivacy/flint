using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.Flint.Sdk;

/// <summary>
/// The subset of the Breez Spark SDK this plugin uses, expressed in plugin-side types.
/// </summary>
/// <remarks>
/// <para>
/// The seam exists for two reasons. First, testability: the SDK loads a ~200 MB native library and
/// talks to the Lightspark SSP, so none of the money-handling logic above it could otherwise be
/// unit-tested. Second, discipline: the SDK's surface has several traps (BigInteger amounts, opaque
/// payment ids, "not found" reported as an exception, <c>ex.Message</c> being <c>"@v1=…"</c> garbage)
/// and confining them to <see cref="SparkSdkClient"/> keeps them from leaking into the client.
/// </para>
/// <para>
/// <b>Cancellation tokens are accepted and mostly ignored.</b> No <c>IBreezSdk</c> method takes a
/// <c>CancellationToken</c> and there is no way to cancel an in-flight SDK call (spike notes §8).
/// Implementations may use the token to stop waiting, but the underlying call keeps running.
/// </para>
/// </remarks>
public interface ISparkSdkClient : IDisposable
{
    /// <summary>
    /// Wallet identity and balance.
    /// </summary>
    /// <param name="ensureSynced">
    /// False reads the cached value and returns in ~0 ms; true forces a sync, which costs ~2.2 s on
    /// the first call after connect and is coalesced across concurrent callers afterwards. Request
    /// paths should pass false. Note that <c>true</c> is <em>not</em> enough to make the balance
    /// current — see <see cref="SparkNodeInfo"/> and <see cref="SyncWalletAsync"/>.
    /// </param>
    Task<SparkNodeInfo> GetInfoAsync(bool ensureSynced, CancellationToken cancellationToken = default);

    /// <summary>
    /// Forces a wallet sync.
    /// </summary>
    /// <remarks>
    /// The only reliable way to make <see cref="SparkNodeInfo.BalanceSats"/> current: in the funded run
    /// the balance stayed at its stale value for ~20 s after settlement even through
    /// <c>GetInfo(ensureSynced: true)</c>, and only an explicit sync moved it. Costs ~800 ms. Anything
    /// that compares the balance against a threshold — the sweep task — must call this first.
    /// </remarks>
    Task SyncWalletAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Mints a BOLT11 invoice on the SSP.
    /// </summary>
    /// <param name="description">
    /// Must be non-null (the SDK binding throws <c>ArgumentNullException</c> on null) and at most 639
    /// UTF-8 bytes when it is placed in the <c>d</c> tag.
    /// </param>
    /// <param name="descriptionHash">
    /// Null to put <paramref name="description"/> in the BOLT11 <c>d</c> tag. A 64-character lower-case
    /// SHA-256 hex digest to mint a description-hash-only invoice instead, with the hash in the <c>h</c>
    /// tag and no <c>d</c> tag — what LUD-06 requires for the LNURL and Lightning-address metadata.
    /// </param>
    /// <param name="amountSats">Null for an amountless invoice. Zero is also treated as amountless by the SDK.</param>
    /// <param name="expirySecs">
    /// Must be a positive value. Zero is silently coerced to 24 h and null to 30 days by the SDK, so
    /// callers must always pass an explicit expiry.
    /// </param>
    Task<SparkReceiveResult> ReceiveBolt11Async(
        string description,
        string? descriptionHash,
        long? amountSats,
        uint expirySecs,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks a payment up by the SDK's own payment id. Returns null when there is no such payment.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is <em>not</em> addressable by payment hash. Passing a payment hash returns null (the SDK
    /// throws "Query returned no rows", which this maps to null).
    /// </para>
    /// <para>
    /// This is also the <b>authoritative</b> status of a payment. The status carried on an event is not:
    /// <c>PaymentSucceeded</c> was observed firing twice for one payment on two threads 57 ms apart, and
    /// a completed receive was observed emitting only <c>PaymentPending</c> and never
    /// <c>PaymentSucceeded</c> at all, with the completion visible only from storage afterwards. Re-read
    /// here before crediting anything.
    /// </para>
    /// <para>
    /// For an outgoing payment the id to pass is the <c>idempotencyKey</c> given to
    /// <see cref="SendBolt11Async"/>: the SDK adopts it as <c>Payment.id</c>, so after a crash mid-send
    /// this call answers definitively whether the send happened.
    /// </para>
    /// </remarks>
    Task<SparkPayment?> GetPaymentAsync(string sdkPaymentId, CancellationToken cancellationToken = default);

    /// <summary>Bounded query over settled/pending payment history.</summary>
    Task<IReadOnlyList<SparkPayment>> ListPaymentsAsync(
        SparkListPaymentsQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Pays a BOLT11 invoice, giving the caller a veto on the quoted fee before any money moves.
    /// </summary>
    /// <param name="amountSats">
    /// Required for an amountless invoice, ignored otherwise.
    /// </param>
    /// <param name="idempotencyKey">
    /// Must be a UUID string; the SDK rejects anything else with "Invalid TransferId format". Derive it
    /// deterministically so a retry after a crash cannot double-spend. The SDK adopts this value as the
    /// resulting <c>Payment.id</c>, and a replay with the same key returns the original payment without
    /// spending again — verified on cooperative exits, including with a freshly re-quoted prepare.
    /// </param>
    /// <param name="approveQuote">
    /// Called after the SDK has quoted the payment and before it is executed. Return null to proceed,
    /// or a human-readable reason to abort. Must not throw.
    /// </param>
    /// <remarks>
    /// Quotes and execution happen inside this one call on purpose. A prepared response for a bitcoin
    /// address expires after ~60 s, so anything that persists a prepare across a user interaction or a
    /// task boundary is a latent failure; keeping the pair atomic removes the window entirely.
    /// </remarks>
    Task<SparkSendResult> SendBolt11Async(
        string bolt11,
        long? amountSats,
        string idempotencyKey,
        Func<SparkSendQuote, string?> approveQuote,
        TimeSpan? completionTimeout,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Quotes a cooperative exit without sending anything.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A bare <c>PrepareSendPayment</c>, used to show a merchant what a sweep would cost. It is <b>not</b> free
    /// of side effects the way the BOLT11 prepare is: the bitcoin-address branch reserves leaves first, so it
    /// fails with insufficient funds when the balance cannot cover the amount. It also does not validate that
    /// <c>amount + fee ≤ balance</c> — that arithmetic is the caller's, and getting it wrong surfaces as a late
    /// "insufficient funds" from the send.
    /// </para>
    /// <para>
    /// The returned quote has its own id and a ~60 s expiry and must not be held: every prepare mints a new
    /// quote, and sending against a stale one is rejected by the service provider. Treat this as an estimate and
    /// let <see cref="SendToBitcoinAddressAsync"/> obtain the quote it actually commits to.
    /// </para>
    /// </remarks>
    /// <param name="amountSats">
    /// Required — there is no "send everything" mode. Even <paramref name="feesIncluded"/> needs an explicit
    /// amount; it only changes who absorbs the fee.
    /// </param>
    Task<SparkOnchainFeeQuote> QuoteOnchainSendAsync(
        string address,
        long amountSats,
        bool feesIncluded,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends to a Bitcoin address as a <b>cooperative exit</b>, giving the caller a veto on the quoted fee
    /// before any money moves. This is what auto-sweep does.
    /// </summary>
    /// <param name="feesIncluded">
    /// True to net the fee out of <paramref name="amountSats"/> (the SDK's <c>FeePolicy.FeesIncluded</c>), so the
    /// recipient receives <c>amount − fee</c> and the balance drops by exactly <c>amount</c>. False charges the
    /// fee on top, and the caller is responsible for having checked that the balance covers both.
    /// </param>
    /// <param name="idempotencyKey">
    /// Must be a UUID string. The SDK adopts it as <c>Payment.id</c>, verified on real cooperative exits, so
    /// persisting it <em>before</em> this call is what makes a crash mid-send recoverable:
    /// <see cref="GetPaymentAsync"/> on the same key afterwards answers definitively whether the exit happened.
    /// A replay with the same key returns the original payment without spending again — including with a freshly
    /// re-quoted prepare, since deduplication is keyed on this value alone.
    /// </param>
    /// <param name="approveQuote">
    /// Called with the quote the send is about to commit to, and before it is executed. Return null to proceed or
    /// a human-readable reason to abort. Must not throw. This is where a fee guard belongs: the quote passed here
    /// is the real one, not the estimate a UI displayed.
    /// </param>
    /// <remarks>
    /// Quote and execution are deliberately inside this one call, for the reason given on
    /// <see cref="QuoteOnchainSendAsync"/>: a prepare for a bitcoin address expires in about a minute, so any
    /// design that persists one across a task or request boundary is a latent failure. A caller that still meets
    /// the expiry — the retry window is not zero — should call again with the <em>same</em> idempotency key.
    /// </remarks>
    Task<SparkOnchainSendResult> SendToBitcoinAddressAsync(
        string address,
        long amountSats,
        SparkOnchainSpeed speed,
        bool feesIncluded,
        string idempotencyKey,
        Func<SparkOnchainQuote, string?> approveQuote,
        CancellationToken cancellationToken = default);

    #region On-chain deposits

    /// <summary>
    /// The wallet's static Bitcoin deposit address, for topping the wallet up on-chain.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Stable across calls and cached by the SDK: the underlying request asks for the existing address, creating
    /// one only if none exists yet. Rotation is available in the SDK and deliberately not exposed here —
    /// previously issued addresses stay monitored, so rotation strands nothing, but a merchant funding a store
    /// wants one address they can save.
    /// </para>
    /// <para>
    /// This is a live service-provider call, not a local derivation, so it costs a round trip and can fail.
    /// </para>
    /// </remarks>
    Task<string> GetBitcoinDepositAddressAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Deposits the SDK knows about but has not credited.
    /// </summary>
    /// <remarks>
    /// A local storage read, so it is cheap and works even when the service provider does not. Returns both
    /// not-yet-mature deposits and matured ones whose claim failed; only the latter need anybody
    /// (<see cref="SparkDepositInfo.NeedsAttention"/>).
    /// </remarks>
    Task<IReadOnlyList<SparkDepositInfo>> ListUnclaimedDepositsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims one deposit at an explicit fee ceiling, overriding the wallet's configured cap for this attempt.
    /// </summary>
    /// <param name="maxFee">
    /// The ceiling for this claim. Required: the whole reason to call this by hand is that the configured cap
    /// was too low, so inheriting it would reproduce the failure.
    /// </param>
    Task<SparkClaimDepositResult> ClaimDepositAsync(
        string txId,
        uint vout,
        SparkMaxFee maxFee,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Current mempool fee rates, in sat/vB.
    /// </summary>
    /// <remarks>
    /// Read from a public mempool API rather than a Spark operator. Shown next to the claim-fee policy so a
    /// merchant can see the conditions a stuck deposit is stuck in.
    /// </remarks>
    Task<SparkRecommendedFees> GetRecommendedFeesAsync(CancellationToken cancellationToken = default);

    #endregion

    #region Stable Balance

    /// <summary>Reads the wallet's user settings, including whether stable balance is active.</summary>
    Task<SparkUserSettings> GetUserSettingsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Activates or deactivates stable balance.
    /// </summary>
    /// <param name="activate">
    /// True to activate with <paramref name="label"/>, false to deactivate. An explicit boolean rather than
    /// "null means off", because the SDK's field is a three-state optional-of-enum in which <c>null</c> means
    /// <em>leave unchanged</em> — passing null intending to deactivate would silently do nothing.
    /// </param>
    /// <param name="label">
    /// The plugin-chosen label from the wallet's configured token list, e.g. <c>USDB</c>. This is an
    /// integrator-defined display string with no protocol meaning, <b>not</b> the token identifier. Ignored when
    /// <paramref name="activate"/> is false.
    /// </param>
    /// <remarks>
    /// <b>Both directions move money, and neither is instant.</b> Activation queues a BTC→token conversion and
    /// deactivation queues the reverse, on the SDK's own background worker rather than inline — so the balances
    /// do not move when this returns, and nothing observes the transition, because no SDK event reports one.
    /// </remarks>
    Task SetStableBalanceActiveAsync(
        bool activate,
        string? label,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The service's minimum for a conversion in one direction.
    /// </summary>
    /// <remarks>
    /// Note the unit of the returned minimum follows the <em>from</em> side and so differs between the two
    /// directions; <see cref="SparkConversionLimits"/> carries the direction for exactly that reason.
    /// </remarks>
    Task<SparkConversionLimits> FetchConversionLimitsAsync(
        SparkConversionDirection direction,
        SparkTokenIdentifier token,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Refunds conversions the SDK is holding in <c>RefundNeeded</c>.
    /// </summary>
    /// <remarks>
    /// No request, no response, and no event will tell anyone it worked — the next poll is how the plugin finds
    /// out. Driven from the sweep timer rather than from a loop of its own, because a stuck conversion also
    /// blocks sweeping and the two want to be looked at together.
    /// </remarks>
    Task RefundPendingConversionsAsync(CancellationToken cancellationToken = default);

    #endregion

    #region Cross-chain

    /// <summary>
    /// Routes that can deliver to an address on another chain.
    /// </summary>
    /// <exception cref="SparkCrossChainNotConfiguredException">
    /// When the SDK returns <em>no</em> routes. That is not "nothing reaches this address": with the SDK's
    /// cross-chain configuration unset it returns an empty array and no error at all, so an empty result is a
    /// configuration fault and is raised as one rather than reported as an absent route.
    /// </exception>
    /// <remarks>
    /// The returned routes are unfiltered — Boltz routes appear even though every Boltz prepare currently fails.
    /// <c>CrossChainRouteResolver</c> is where that filtering lives, so the seam stays a faithful report of what
    /// the SDK said.
    /// </remarks>
    Task<IReadOnlyList<SparkCrossChainRoute>> GetCrossChainRoutesAsync(
        string address,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Quotes a cross-chain send without sending anything.
    /// </summary>
    /// <remarks>
    /// Roughly a 60-second life, like every other quote here, and it must not be held across a task or request
    /// boundary — <see cref="SendCrossChainAsync"/> obtains the quote it actually commits to.
    /// </remarks>
    Task<SparkCrossChainQuote> QuoteCrossChainAsync(
        SparkCrossChainRoute route,
        string recipientAddress,
        SparkSendAmount amount,
        uint? maxSlippageBps,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends across chains, giving the caller a veto on the quote before any money moves.
    /// </summary>
    /// <param name="amount">
    /// <b>Carries its own unit</b>, and the unit decides everything else about this call — see
    /// <see cref="SparkSendAmount"/>. The SDK's <c>amount</c> and <c>tokenIdentifier</c> arguments are derived
    /// from this one value together, so they cannot disagree.
    /// </param>
    /// <param name="idempotencyKey">
    /// A UUID, or null.
    /// <para>
    /// <b>Must be null when <paramref name="amount"/> is a token amount.</b> The SDK <em>rejects</em> a key on
    /// any send with a token transfer leg, with <c>InvalidInput</c> — it does not ignore it — so passing one
    /// fails the send. Implementations assert this rather than silently dropping the key, because a caller that
    /// believed it had deduplication and did not is exactly how a sweep gets sent twice.
    /// </para>
    /// <para>
    /// For a bitcoin amount a key is supported and should be passed. Omitting it is also safe on that path —
    /// the SDK then derives a deterministic UUIDv5 from the provider's quote id, so re-sending an identical
    /// prepare deduplicates at the protocol layer — but an explicit key doubles as the sweep record's own key.
    /// </para>
    /// </param>
    /// <param name="approveQuote">
    /// Called with the quote the send is about to commit to and before it is executed. Return null to proceed
    /// or a human-readable reason to abort. Must not throw. The fee and overpay guards belong here.
    /// <para>
    /// <b>Asynchronous, unlike the cooperative-exit equivalent, and that is load-bearing.</b> This callback is
    /// the only point at which the caller sees the quote the send will actually commit to — the prepare that
    /// produced it happens inside this method — and on the token path the caller <em>must persist that quote's
    /// id before the send proceeds</em>, because it is the only thing that will identify the send afterwards.
    /// A synchronous callback would force a blocking database write inside the SDK call.
    /// </para>
    /// </param>
    Task<SparkCrossChainSendResult> SendCrossChainAsync(
        SparkCrossChainRoute route,
        string recipientAddress,
        SparkSendAmount amount,
        uint? maxSlippageBps,
        string? idempotencyKey,
        Func<SparkCrossChainQuote, Task<string?>> approveQuote,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The USDC/USDT sources a payer can send from into this wallet.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unfiltered by asset, and possibly empty. Unlike <see cref="GetCrossChainRoutesAsync"/> an empty list is not
    /// raised as a configuration fault: checkout asks for these on invoice creation, and a provider outage there
    /// must cost the store its stablecoin option, not its invoice.
    /// </para>
    /// <para>A live provider call. Cache the answer; never call this per page view.</para>
    /// </remarks>
    Task<IReadOnlyList<SparkCrossChainReceiveRoute>> GetCrossChainReceiveRoutesAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Quotes a cross-chain receive into this wallet: a provider deposit address on the route's chain, and the
    /// amount the payer must send to it.
    /// </summary>
    /// <param name="amount">
    /// What the wallet should end up with, in the <em>route's</em> base units at USD parity — so
    /// <c>10 × 10^decimals</c> is ten dollars. The SDK sizes the deposit above it to cover the provider's fee
    /// (<c>FeesExcluded</c>), which is the payer's to pay, exactly as a network fee is on-chain.
    /// </param>
    /// <param name="maxSlippageBps">
    /// How far the delivery may fall short of the quote before the provider refuses it, in basis points (the SDK
    /// accepts 10–500). Also the drift the SDK tolerates between its own estimate and the provider's firm quote.
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>This persists a provider row that the SDK polls for up to 24 hours past the quote's expiry</b>, whether or
    /// not anyone ever pays it. Callers must not mint these freely: reuse a live quote, and cap how many one
    /// invoice may request.
    /// </para>
    /// <para>
    /// Where the payment lands is the SDK's choice and the right one: the wallet's active Stable Balance token when
    /// the route can deliver it, so a dollar-holding store is not converted to bitcoin and back, and sats
    /// otherwise.
    /// </para>
    /// </remarks>
    Task<SparkCrossChainReceiveQuote> ReceiveCrossChainAsync(
        SparkCrossChainReceiveRoute route,
        BigInteger amount,
        uint maxSlippageBps,
        CancellationToken cancellationToken = default);

    #endregion

    #region Unilateral exit

    /// <summary>
    /// Quotes a unilateral exit — what a forced, non-cooperative withdrawal from the statechain would recover
    /// and cost — without building or signing anything.
    /// </summary>
    /// <param name="feeRateSatPerVbyte">
    /// The rate every transaction in the exit is built at. It is a single rate for the whole tree, so it also
    /// decides which leaves are worth exiting at all, and there is no per-level override.
    /// </param>
    /// <param name="destinationAddress">
    /// Where the final sweep pays. Validated by the SDK, not here; the caller is still expected to have parsed
    /// it for the store's own network first, because a mainnet-shaped address is a valid regtest string.
    /// </param>
    /// <param name="leafIds">
    /// Null or empty selects automatically (the SDK's <c>ExitLeafSelection.Auto</c>): the SDK picks whichever
    /// leaves are worth exiting at this fee rate. Anything else pins the selection to exactly those leaves
    /// (<c>Specific</c>), which is how a resume re-quotes the <em>same</em> exit — see
    /// <see cref="SparkExitLeaf"/>.
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>An empty result is a normal answer.</b> With automatic selection the SDK returns no leaves at all when
    /// nothing clears the fee rate, and that must reach the merchant as "nothing worth exiting right now"
    /// rather than as a failure.
    /// </para>
    /// <para>
    /// <b>Cheap, free of side effects, and made from what the wallet already holds locally.</b> Unlike the send
    /// paths it reserves nothing, expires nothing and mints no quote id. Since SDK 0.25 it also reads each
    /// leaf's pre-signed transaction chain out of local storage rather than from the operators, which is what
    /// makes an exit quotable at all in the situation the feature exists for. What it cannot do is obtain that
    /// data: a leaf can be exited this way only once its chain has been collected, which happens on
    /// <see cref="SyncWalletAsync"/> and in the background as funds arrive.
    /// </para>
    /// <para>
    /// The quote is a description of the wallet's tree at one moment and the tree moves as payments settle, so
    /// a quote is not carried across a request boundary. <see cref="UnilateralExitAsync"/> takes its own.
    /// </para>
    /// </remarks>
    Task<SparkExitQuote> PrepareUnilateralExitAsync(
        ulong feeRateSatPerVbyte,
        string destinationAddress,
        IReadOnlyList<string>? leafIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Quotes and then builds a unilateral exit in one call, giving the caller a veto on the quote in between.
    /// Returns signed transactions and <b>broadcasts nothing</b>.
    /// </summary>
    /// <param name="leafIds">
    /// As on <see cref="PrepareUnilateralExitAsync"/>. A build resuming a previously quoted exit passes the ids
    /// the operator funded for, so the leaves and the funding requirement cannot drift apart underneath them.
    /// </param>
    /// <param name="fundingUtxos">
    /// P2WPKH outputs that will pay every fee in the exit. Must be non-empty <b>when
    /// <see cref="SparkExitQuote.RequiresFunding"/> is true</b>, and is ignored otherwise: a recovery of nothing
    /// but cooperative leaves needs no Bitcoin of the operator's, and the SDK's contract for it is no funding
    /// inputs at all. The SDK accepts several and judges their combined value <em>after following each one</em>:
    /// an outpoint an earlier attempt already spent is walked to whatever it became (fan-out outputs, CPFP
    /// change) rather than rejected, and one spent only by an unconfirmed transaction is kept, because the
    /// rebuild replaces that child. A first build passes the single output
    /// <see cref="SparkExitQuote.SingleUtxoFundingSat"/> was sized for; a rebuild passes back everything earlier
    /// builds were given, plus any fresh top-up — the SDK's documented second attempt. A shortfall surfaces as
    /// <see cref="SparkExitFundingShortfallException"/>.
    /// </param>
    /// <param name="fundingSecretKey">
    /// The private key for those outputs, used to build a one-shot signer for the CPFP transactions. Required
    /// when the quote needs funding and may be null when it does not. Held only for the duration of this call
    /// and never logged. The array is the caller's to own and is not cleared here.
    /// </param>
    /// <param name="approveQuote">
    /// Called with the quote this build is about to commit to, and before anything is built. Return null to
    /// proceed or a human-readable refusal, which is raised as <see cref="SparkExitRefusedException"/>. Must not
    /// throw. This is where the "is this still worth doing" guard belongs: the quote passed here is the fresh
    /// one, not whatever a page rendered minutes ago.
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>Quote and build are one call, and since 0.25 that is a property of the SDK rather than a choice
    /// here.</b> The prepared response is what the build consumes — it carries the tree walk the build works
    /// from — so a caller cannot hold one across a request boundary even if it wanted to. The reason it would
    /// not want to is unchanged: the leaf set is a function of the wallet's tree, which moves as payments
    /// settle, so a build against a quote taken earlier can commit to a different set of leaves than the
    /// operator funded for.
    /// </para>
    /// <para>
    /// <b>Nothing is broadcast, by the SDK or by this plugin.</b> The returned transactions are signed and
    /// inert; an operator pushes them out by hand. Which of them may go out <em>now</em> is read off each
    /// transaction's <see cref="SparkExitTransaction.Status"/>, not derived here: since 0.25 the SDK reports
    /// readiness per transaction (ready, waiting on a dependency, waiting on a timelock, already confirmed,
    /// or unverifiable) and that is authoritative. That is also what makes the failure modes here benign:
    /// every exception this can throw has moved no coins.
    /// </para>
    /// <para>
    /// A later call is how a stuck exit is recovered. Because the SDK reads confirmed chain state, steps that
    /// have already confirmed are not rebuilt, and everything still outstanding is rebuilt at the fee rate
    /// passed here — which replaces the earlier version on the network. A partial or empty transaction set is
    /// a valid outcome of that, not a failure.
    /// </para>
    /// </remarks>
    /// <exception cref="SparkExitRefusedException"><paramref name="approveQuote"/> returned a refusal.</exception>
    /// <exception cref="SparkExitFundingShortfallException">
    /// The funding outputs do not cover the exit's fees. Carries what the SDK said was needed.
    /// </exception>
    Task<SparkExitResult> UnilateralExitAsync(
        ulong feeRateSatPerVbyte,
        string destinationAddress,
        IReadOnlyList<string>? leafIds,
        IReadOnlyList<SparkExitFundingUtxo> fundingUtxos,
        byte[]? fundingSecretKey,
        Func<SparkExitQuote, string?> approveQuote,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks the chain how far a built exit has got, and what to do about it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This reads the chain and nothing else</b> — no wallet, no leaves, no signer, no funding — which is
    /// what makes an exit followable on a device that has lost everything but the stored response. An exit runs
    /// for days, so this is called after each broadcast and whenever a page wants to show progress.
    /// </para>
    /// <para>
    /// The statuses it reports <em>replace</em> the ones in <paramref name="exit"/>. The verdict is what the
    /// caller switches on: <see cref="SparkExitVerdict.Valid"/> means carry on broadcasting whatever is ready,
    /// <see cref="SparkExitVerdict.Done"/> means the money is at the destination address,
    /// <see cref="SparkExitVerdict.Redo"/> means this transaction set can no longer finish as it stands and the
    /// exit has to be quoted and built again from the same leaves. The funds are not lost in that case — they
    /// are still in the tree, or in an output the plugin controls — but nothing can be salvaged from the stored
    /// set, so a caller must not present "redo" as a pause.
    /// </para>
    /// <para>
    /// A caller that has persisted the exit can rebuild the response this needs from its own record; see
    /// <see cref="SparkExitResult"/>. Broadcasting an already-confirmed transaction is harmless, so a caller
    /// never has to remember what it sent.
    /// </para>
    /// </remarks>
    Task<SparkExitProgress> CheckUnilateralExitAsync(
        SparkExitResult exit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Exports the SDK's unilateral-exit backup blob for this wallet.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The transactions an exit is built from live in the SDK's local storage. While the operators are
    /// reachable they can be fetched again, so a wallet restored from its seed rebuilds them; when that storage
    /// is gone and the operators are unreachable they cannot be recovered from anywhere, and the leaves they
    /// cover cannot be exited. This is the way to keep that data somewhere the wallet's own storage cannot take
    /// with it, and it works for every leaf the wallet holds, not just the ones an exit has been quoted for.
    /// </para>
    /// <para>
    /// <b>The value is sensitive and the caller owns protecting it.</b> Carrying every leaf and its
    /// transactions, it discloses the wallet's balance, how that balance is split, and the history of what the
    /// wallet received and spent. It can reach several megabytes. Whatever stores it has to encrypt it, and it
    /// must never be logged or shown.
    /// </para>
    /// </remarks>
    Task<string> ExportUnilateralExitStateAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts an exported blob back into this wallet's storage.
    /// </summary>
    /// <param name="exitState">
    /// A value from <see cref="ExportUnilateralExitStateAsync"/> on the <b>same network</b>, and the same
    /// wallet: a leaf is taken only when the exit state records this wallet as its owner, and the rest are
    /// reported back in <see cref="SparkExitStateImport.SkippedForeignLeaves"/>.
    /// </param>
    /// <remarks>
    /// <para>
    /// It does not contact the operators, so it works while they are unreachable — which is the whole point of
    /// having the backup. A restart of the plugin does this on its own when a store has one configured.
    /// </para>
    /// <para>
    /// Imports never make a leaf <em>less</em> exitable: an exported value carries no mark of when it was
    /// taken, so the wallet keeps whatever usable exit data it already has and the imported copy is used only
    /// for a leaf it has nothing for, and only when that copy is complete on its own.
    /// <see cref="SparkExitStateImport.SkippedConflictingLeaves"/> is the one count that means data could not
    /// be put back, because the copy disagrees with a node the wallet already holds on a value that cannot
    /// change.
    /// </para>
    /// <para>
    /// An out-of-date value can restore leaves that have since been spent, so the reported balance may read
    /// high until the next sync reconciles it with the operators.
    /// </para>
    /// </remarks>
    Task<SparkExitStateImport> ImportUnilateralExitStateAsync(
        string exitState,
        CancellationToken cancellationToken = default);

    #endregion

    /// <summary>
    /// Detaches the event listener and stops the background sync loop.
    /// </summary>
    /// <remarks>
    /// This is <b>not</b> a shutdown. After the SDK's own <c>Disconnect()</c> the instance still
    /// serves the network and still mints live invoices (spike notes §4); only <see cref="IDisposable.Dispose"/>
    /// closes it. Always call both, in this order.
    /// </remarks>
    Task DisconnectAsync();
}
