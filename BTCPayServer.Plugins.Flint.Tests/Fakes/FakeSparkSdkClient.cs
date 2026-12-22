using System.Numerics;
using Breez.Sdk.Spark;
using BTCPayServer.Plugins.Flint.Sdk;

namespace BTCPayServer.Plugins.Flint.Tests.Fakes;

/// <summary>
/// In-memory <see cref="ISparkSdkClient"/> that models the SDK's hazards rather than an idealised SDK.
/// </summary>
/// <remarks>
/// <para>
/// A fake that only ever behaves well would let through the bugs it is meant to catch. So this one: honours
/// <c>From</c>, <c>Offset</c> and <c>Limit</c> on payment queries (a single unpaged page hides the case where
/// the target payment has been pushed off page one); indexes sends under their idempotency key the way the
/// real SDK does by adopting the key as the payment id; can hold both the Receive and the Send leg of one
/// payment hash; and can be told to fail a send after the quote was approved.
/// </para>
/// <para>
/// The cooperative-exit surface models five hazards the funded run found, all of which the sweep engine has to
/// survive and none of which a cooperative fake would ever produce:
/// </para>
/// <list type="bullet">
/// <item><description><b>The quote does not check the balance.</b>
/// <see cref="QuoteOnchainSendAsync"/> succeeds whenever the amount alone fits, exactly as
/// <c>PrepareSendPayment</c> does; the <c>amount + fee &lt;= balance</c> check happens only at send. That is how
/// "insufficient funds at send despite a clean quote" arises here rather than being stipulated.</description></item>
/// <item><description><b>Quotes expire.</b> <see cref="ExpireNextQuotes"/> makes the next N sends fail the way
/// the service provider does, so a caller that reuses a stale prepare — or forgets to re-quote — is
/// caught.</description></item>
/// <item><description><b>The dust floor is enforced locally, at quote time.</b></description></item>
/// <item><description><b>A send can return still-pending and never complete.</b> The default
/// <see cref="NextOnchainSendStatus"/> is <c>Pending</c>, and nothing in this fake ever promotes it: a caller
/// that treats "sent" as "confirmed" fails.</description></item>
/// <item><description><b>An idempotency-key replay returns the original payment and spends nothing.</b> The
/// balance is untouched and <see cref="OnchainSendCalls"/> still records the attempt, so a test can prove both
/// halves.</description></item>
/// </list>
/// </remarks>
public sealed class FakeSparkSdkClient : ISparkSdkClient
{
    /// <summary>The SDK's script-type-dependent floor for a P2WPKH destination, enforced at quote time.</summary>
    public const long DustFloorSats = 294;

    private readonly WriteLog? _writeLog;

    public FakeSparkSdkClient(WriteLog? writeLog = null)
    {
        _writeLog = writeLog;
    }

    public long BalanceSats { get; set; } = 12_345;
    public string IdentityPubkey { get; set; } = "02aafff7";

    /// <summary>Token balances reported by <see cref="GetInfoAsync"/>. Empty is the normal state.</summary>
    public List<SparkTokenBalance> TokenBalances { get; } = [];

    /// <summary>Thrown by every method when set, to exercise the failure paths.</summary>
    public Exception? FailWith { get; set; }

    /// <summary>Thrown only by <see cref="SendBolt11Async"/>, after the quote has been approved.</summary>
    public Exception? FailSendWith { get; set; }

    public List<ReceiveCall> ReceiveCalls { get; } = [];
    public List<SparkListPaymentsQuery> ListQueries { get; } = [];
    public List<string> GetPaymentCalls { get; } = [];
    public List<SendCall> SendCalls { get; } = [];

    /// <summary>Invoice returned by the next <see cref="ReceiveBolt11Async"/>.</summary>
    public string NextPaymentRequest { get; set; } = "lnbcrt-fake";

    /// <summary>
    /// Payments addressable by id. The real SDK adopts a send's idempotency key as its payment id, so
    /// <see cref="SendBolt11Async"/> registers its result here under that key.
    /// </summary>
    public Dictionary<string, SparkPayment> PaymentsById { get; } = [];

    /// <summary>Payment history, oldest first. Queries return it newest-first, as the SDK does.</summary>
    public List<SparkPayment> Payments { get; } = [];

    /// <summary>Quote handed to the caller's fee-approval callback.</summary>
    public SparkSendQuote NextQuote { get; set; } = new(1000, 4, null);

    /// <summary>Status the next successful send resolves to.</summary>
    public SparkPaymentStatus NextSendStatus { get; set; } = SparkPaymentStatus.Completed;

    /// <summary>Payment returned by a send that was not vetoed. Overrides <see cref="NextSendStatus"/>.</summary>
    public SparkPayment? NextSendResult { get; set; }

    public bool Disconnected { get; private set; }
    public bool Disposed { get; private set; }
    public int SyncCount { get; private set; }

    public Task<SparkNodeInfo> GetInfoAsync(bool ensureSynced, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        // Logged with its argument, because the sweep engine's invariant is an *ordering* — sync, then read — and a
        // call count cannot express one.
        _writeLog?.Record(ensureSynced ? "sdk:getinfo:synced" : "sdk:getinfo:cached");
        return Task.FromResult(new SparkNodeInfo(IdentityPubkey, BalanceSats, TokenBalances.ToList()));
    }

    /// <summary>
    /// Runs inside <see cref="SyncWalletAsync"/>, after the count. What a real sync does — surface a payment
    /// the wallet had not stored yet, move the balance — a test expresses here; a thrown exception is a sync
    /// that failed.
    /// </summary>
    public Action<FakeSparkSdkClient>? OnSync { get; set; }

    public Task SyncWalletAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        SyncCount++;
        _writeLog?.Record("sdk:sync");
        OnSync?.Invoke(this);
        return Task.CompletedTask;
    }

    public Task<SparkReceiveResult> ReceiveBolt11Async(
        string description,
        string? descriptionHash,
        long? amountSats,
        uint expirySecs,
        CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        ReceiveCalls.Add(new ReceiveCall(description, descriptionHash, amountSats, expirySecs));
        return Task.FromResult(new SparkReceiveResult(NextPaymentRequest, 0));
    }

    /// <summary>
    /// When set, <see cref="GetPaymentAsync"/> returns a task that never completes.
    /// </summary>
    /// <remarks>
    /// Deliberately ignores the cancellation token, for the same reason
    /// <see cref="FakeSparkSdkClientFactory"/>'s hanging connect does: no <c>IBreezSdk</c> method takes one and
    /// none can be aborted, so a fake that honoured the token would let a caller "fix" a hang by passing a
    /// cancellation it does not really have. Anything that must survive a hung SDK read has to bound its own
    /// wait, and this is what proves it does.
    /// </remarks>
    public bool HangGetPayment { get; set; }

    public Task<SparkPayment?> GetPaymentAsync(string sdkPaymentId, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        GetPaymentCalls.Add(sdkPaymentId);
        if (HangGetPayment)
            return new TaskCompletionSource<SparkPayment?>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        return Task.FromResult(PaymentsById.GetValueOrDefault(sdkPaymentId));
    }

    public Task<IReadOnlyList<SparkPayment>> ListPaymentsAsync(
        SparkListPaymentsQuery query,
        CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        ListQueries.Add(query);

        // Newest-first, then the window, then the page — the same order the SDK applies them, which is what
        // makes an unpaged caller's blind spot reproducible here.
        IEnumerable<SparkPayment> results = Enumerable.Reverse(Payments);
        if (query.Direction is { } direction)
            results = results.Where(p => p.Direction == direction);
        if (query.CompletedOnly)
            results = results.Where(p => p.Status is SparkPaymentStatus.Completed);
        if (query.From is { } from)
            results = results.Where(p => p.Timestamp >= from);
        // The storage filters the real client maps a kind to: Spark transfers, or payments carrying token metadata.
        if (query.Method is { } method)
            results = results.Where(p => p.Method == method);

        // Honoured, because a caller that pages in the wrong direction walks away from what it is looking for
        // and a fake that ignored the flag would let that pass.
        if (query.Ascending)
            results = results.Reverse();

        return Task.FromResult<IReadOnlyList<SparkPayment>>(
            results.Skip(query.Offset).Take(query.Limit).ToList());
    }

    /// <summary>
    /// Completed by <see cref="SendBolt11Async"/> the moment it is entered, so a test can know a send is in
    /// flight rather than guessing with a sleep.
    /// </summary>
    public TaskCompletionSource SendEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// When set, <see cref="SendBolt11Async"/> waits on it before producing a result — holding one send open so a
    /// second concurrent caller can be observed arriving (or, once serialised, observed not arriving).
    /// </summary>
    public TaskCompletionSource? HoldSendUntil { get; set; }

    public async Task<SparkSendResult> SendBolt11Async(
        string bolt11,
        long? amountSats,
        string idempotencyKey,
        Func<SparkSendQuote, string?> approveQuote,
        TimeSpan? completionTimeout,
        CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        SendCalls.Add(new SendCall(bolt11, amountSats, idempotencyKey, completionTimeout));
        SendEntered.TrySetResult();
        if (HoldSendUntil is not null)
            await HoldSendUntil.Task.ConfigureAwait(false);

        var rejection = approveQuote(NextQuote);
        if (rejection is not null)
            return new SparkSendResult(null, NextQuote, rejection);

        if (FailSendWith is not null)
            throw FailSendWith;

        // A BOLT11 settles once: the service provider answers a send naming an invoice this wallet already
        // paid with the earlier payment, and spends nothing. The real SDK's Lightning payment ids are opaque
        // and are not the idempotency key we sent, so the client's "did an earlier attempt already send
        // this?" probe can miss exactly this payment — the duplicate-claim record is what has to catch it.
        if (Payments.FirstOrDefault(p => p.Direction is SparkPaymentDirection.Send
                && p.Bolt11 == bolt11
                && p.Status is SparkPaymentStatus.Completed or SparkPaymentStatus.Pending)
            is { } alreadyPaid)
        {
            return new SparkSendResult(alreadyPaid, NextQuote, null);
        }

        var payment = NextSendResult ?? new SparkPayment(
            // The real SDK adopts the idempotency key as the payment id.
            idempotencyKey,
            SparkPaymentDirection.Send,
            NextSendStatus,
            SparkPaymentMethod.Lightning,
            NextQuote.AmountSats,
            NextQuote.FeeSats,
            DateTimeOffset.UtcNow,
            NextQuote.PaymentHash,
            bolt11,
            null,
            null);

        PaymentsById[payment.SdkPaymentId] = payment;
        Payments.Add(payment);
        return new SparkSendResult(payment, NextQuote, null);
    }

    #region Cooperative exits

    /// <summary>
    /// Tier fees returned by every quote. Defaults to the values measured in the funded regtest run:
    /// <c>userFeeSat</c> 750 plus <c>l1BroadcastFeeSat</c> 1,200/1,440/1,680.
    /// </summary>
    /// <remarks>
    /// Flat on purpose — the same numbers whatever the amount, which is what the real SDK does and what the whole
    /// economics of sweeping turns on.
    /// </remarks>
    public SparkOnchainFeeQuote OnchainTiers { get; set; } = new(
        "SparkCoopExitFeeQuote:019fccd4-f72e-510c-0000-5126aade792a",
        DateTimeOffset.UnixEpoch.AddSeconds(1785847996),
        SlowFeeSats: 1950,
        MediumFeeSats: 2190,
        FastFeeSats: 2430);

    /// <summary>
    /// Tier fees the <em>send</em> commits to, when they differ from what a preceding quote showed.
    /// </summary>
    /// <remarks>
    /// The hazard: a cooperative-exit quote lives about a minute, and the fee it names is not a promise. A caller
    /// that checks its fee limit only against the earlier quote would commit to whatever the send came back with —
    /// so this is what makes the guard inside the approval callback the enforcement point rather than a duplicate
    /// of the pre-flight one.
    /// </remarks>
    public SparkOnchainFeeQuote? OnchainTiersAtSend { get; set; }

    /// <summary>Thrown by <see cref="QuoteOnchainSendAsync"/> when set, in place of quoting.</summary>
    public Exception? FailQuoteWith { get; set; }

    /// <summary>Thrown by <see cref="SendToBitcoinAddressAsync"/> when set, after the quote is approved.</summary>
    public Exception? FailOnchainSendWith { get; set; }

    /// <summary>
    /// The balance the <em>send</em> sees, when it differs from what the quote saw.
    /// </summary>
    /// <remarks>
    /// Set this to reproduce the hazard rather than stipulate it: the quote does not check the balance, exactly as
    /// <c>PrepareSendPayment</c> does not, so a balance that shrinks in between produces the real
    /// "insufficient funds" the service provider would — a receive that has not settled, or a concurrent spend.
    /// </remarks>
    public long? BalanceOnSend { get; set; }

    /// <summary>
    /// How many of the next sends fail with the service provider's expired-quote error before one succeeds.
    /// </summary>
    public int ExpireNextQuotes { get; set; }

    /// <summary>Status the next successful cooperative exit resolves to. Pending is the observed norm.</summary>
    public SparkPaymentStatus NextOnchainSendStatus { get; set; } = SparkPaymentStatus.Pending;

    /// <summary>Txid reported on the exit. Present from the first pending event in the funded run.</summary>
    public string? NextOnchainTxId { get; set; } =
        "8808985e78ad465c25727d5ad749f60a5787855d4f1ddffebfc4afb4dbde1b37";

    public List<OnchainQuoteCall> OnchainQuoteCalls { get; } = [];
    public List<OnchainSendCall> OnchainSendCalls { get; } = [];

    /// <summary>
    /// Quotes handed to the caller's approval callback, in order — so a test can prove the guard was offered the
    /// committed quote rather than the earlier estimate.
    /// </summary>
    public List<SparkOnchainQuote> ApprovedQuotes { get; } = [];

    public Task<SparkOnchainFeeQuote> QuoteOnchainSendAsync(
        string address,
        long amountSats,
        bool feesIncluded,
        CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        OnchainQuoteCalls.Add(new OnchainQuoteCall(address, amountSats, feesIncluded));
        _writeLog?.Record("sdk:quote");

        if (FailQuoteWith is not null)
            throw FailQuoteWith;

        // Local, 0 ms, and on the requested amount rather than on what the recipient nets — which is what the real
        // SDK checks, and why the engine has to do the recipient-side arithmetic itself.
        if (amountSats < DustFloorSats)
        {
            throw new SdkException.InvalidInput(
                $"@v1=Amount is below the minimum of {DustFloorSats} sats required for this address");
        }

        // Deliberately no balance check. PrepareSendPayment does not validate amount + fee <= balance; only
        // amount > balance fails, and even that only at send.
        return Task.FromResult(OnchainTiers);
    }

    public Task<SparkOnchainSendResult> SendToBitcoinAddressAsync(
        string address,
        long amountSats,
        SparkOnchainSpeed speed,
        bool feesIncluded,
        string idempotencyKey,
        Func<SparkOnchainQuote, string?> approveQuote,
        CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        OnchainSendCalls.Add(new OnchainSendCall(address, amountSats, speed, feesIncluded, idempotencyKey));
        _writeLog?.Record($"sdk:send:{idempotencyKey}");

        // No dust check here. The real SDK enforces the floor when the payment is prepared, which
        // QuoteOnchainSendAsync models, and duplicating it on this path only ever produced an unreachable branch.

        var tiers = OnchainTiersAtSend ?? OnchainTiers;
        var quote = new SparkOnchainQuote(amountSats, tiers.FeeFor(speed), feesIncluded, tiers);
        ApprovedQuotes.Add(quote);

        var rejection = approveQuote(quote);
        if (rejection is not null)
            return Task.FromResult(new SparkOnchainSendResult(null, quote, rejection));

        // Deduplication is keyed on the idempotency key alone — not on the prepare — and returns the original
        // payment without spending again. Checked before every failure mode below, because a replay of a send that
        // already went through must not be able to fail.
        if (PaymentsById.TryGetValue(idempotencyKey, out var existing))
            return Task.FromResult(new SparkOnchainSendResult(existing, quote, null));

        if (ExpireNextQuotes > 0)
        {
            ExpireNextQuotes--;
            throw new SdkException.SparkException(
                "@v1=Service error: service provider error: graphql error: The coop exit fee quote has expired, "
                + "please request a new quote.");
        }

        if (FailOnchainSendWith is not null)
            throw FailOnchainSendWith;

        // The check the quote skipped. One message covers "no funds at all" and "not enough for amount + fee"; the
        // real SDK cannot distinguish them either. BalanceOnSend is how a test makes the balance move between the
        // quote and the send, which is the only way this branch is reachable through the engine — the engine's own
        // arithmetic keeps it unreachable otherwise, which is the point of that arithmetic.
        if (BalanceOnSend is { } atSend)
            BalanceSats = atSend;

        var debited = feesIncluded ? amountSats : amountSats + quote.FeeSats;
        if (debited > BalanceSats)
            throw new SdkException.SparkException("@v1=Tree service error: insufficient funds");

        BalanceSats -= debited;

        var payment = new SparkPayment(
            // The SDK adopts the idempotency key as the payment id, verified on real cooperative exits.
            idempotencyKey,
            SparkPaymentDirection.Send,
            NextOnchainSendStatus,
            SparkPaymentMethod.Withdraw,
            // The payment's amount is what the destination gets, NOT what was asked for: under FeesIncluded the
            // SDK has already netted the fee out by the time it hands back a Payment, so amount + fees == debited
            // under both policies. The funded run measured a 72,733 sat drain coming back as amount 70,783 with
            // fees 1,950, and a mainnet sweep of 62,000 at a 1,710 sat fee paid the destination exactly 60,290.
            // A fake that echoed the requested amount here would be idealised in precisely the way that let a
            // double-subtraction of the fee ship in the merchant-facing sweep message.
            quote.RecipientAmountSats,
            quote.FeeSats,
            DateTimeOffset.UtcNow,
            PaymentHash: null,
            Bolt11: null,
            Preimage: null,
            Description: $"on-chain withdrawal {NextOnchainTxId}",
            TxId: NextOnchainTxId);

        PaymentsById[payment.SdkPaymentId] = payment;
        Payments.Add(payment);
        return Task.FromResult(new SparkOnchainSendResult(payment, quote, null));
    }

    #endregion

    #region On-chain deposits

    /// <summary>The static deposit address. Constant across calls, as the real one is.</summary>
    public string DepositAddress { get; set; } = "bc1pfake0staticdeposit0address0000000000000000000000000000000000";

    /// <summary>Thrown by <see cref="GetBitcoinDepositAddressAsync"/> when set.</summary>
    /// <remarks>
    /// A real possibility rather than a contrived one: minting the address is a live service-provider call,
    /// unlike listing unclaimed deposits, which is a local storage read. A surface that let a failure here stop
    /// it from showing the unclaimed list would be hiding the thing a merchant came to look at.
    /// </remarks>
    public Exception? FailDepositAddressWith { get; set; }

    /// <summary>Thrown by <see cref="ListUnclaimedDepositsAsync"/> when set.</summary>
    public Exception? FailUnclaimedDepositsWith { get; set; }

    /// <summary>Thrown by <see cref="GetRecommendedFeesAsync"/> when set.</summary>
    public Exception? FailRecommendedFeesWith { get; set; }

    /// <summary>Deposits the SDK knows about and has not credited.</summary>
    public List<SparkDepositInfo> UnclaimedDeposits { get; } = [];

    /// <summary>
    /// Fee rates reported to callers, defaulted to the live mainnet sample the spike took.
    /// </summary>
    /// <remarks>
    /// Deliberately the <em>cheap</em> market that was observed, not an expensive one. It is the case that makes
    /// the point: even at <c>fastestFee=3</c> the SDK's default 1 sat/vB claim ceiling is already below the
    /// half-hour rate, so a fake that modelled an expensive mempool would make the default look wrong only
    /// under stress rather than essentially always.
    /// </remarks>
    public SparkRecommendedFees RecommendedFees { get; set; } = new(3, 3, 2, 2, 1);

    /// <summary>
    /// Returned by <see cref="ClaimDepositAsync"/> in place of a payment, when set.
    /// </summary>
    /// <remarks>
    /// A returned failure, not a thrown one — matching the real client, which catches and reports, because a
    /// claim that failed broadcast nothing and must leave the deposit claimable again.
    /// </remarks>
    public string? ClaimFailsWith { get; set; }

    public List<ClaimCall> ClaimCalls { get; } = [];

    public Task<string> GetBitcoinDepositAddressAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        _writeLog?.Record("sdk:deposit-address");
        if (FailDepositAddressWith is not null)
            throw FailDepositAddressWith;
        return Task.FromResult(DepositAddress);
    }

    public Task<IReadOnlyList<SparkDepositInfo>> ListUnclaimedDepositsAsync(
        CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        if (FailUnclaimedDepositsWith is not null)
            throw FailUnclaimedDepositsWith;
        return Task.FromResult<IReadOnlyList<SparkDepositInfo>>(UnclaimedDeposits.ToList());
    }

    public Task<SparkClaimDepositResult> ClaimDepositAsync(
        string txId,
        uint vout,
        SparkMaxFee maxFee,
        CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        ClaimCalls.Add(new ClaimCall(txId, vout, maxFee));
        _writeLog?.Record($"sdk:claim:{txId}:{vout}");

        if (ClaimFailsWith is not null)
            return Task.FromResult(new SparkClaimDepositResult(null, ClaimFailsWith));

        var deposit = UnclaimedDeposits.FirstOrDefault(
            candidate => candidate.TxId == txId && candidate.Vout == vout);

        // The real SDK will not claim a deposit it does not have, and a fake that invented one would let a
        // caller "claim" a deposit that had already been claimed between the page render and the button press.
        if (deposit is null)
            return Task.FromResult(new SparkClaimDepositResult(null, "No such unclaimed deposit."));

        // The fee actually charged is capped by, not equal to, the ceiling — so a caller that reported the
        // ceiling as the fee paid would be overstating it.
        var chargedFee = maxFee switch
        {
            SparkMaxFee.Fixed fixedFee => Math.Min(fixedFee.Sats, deposit.ClaimError?.RequiredFeeSats ?? fixedFee.Sats),
            _ => deposit.ClaimError?.RequiredFeeSats ?? 0
        };

        UnclaimedDeposits.Remove(deposit);
        BalanceSats += deposit.AmountSats - chargedFee;

        var payment = new SparkPayment(
            Guid.NewGuid().ToString(),
            SparkPaymentDirection.Receive,
            SparkPaymentStatus.Completed,
            SparkPaymentMethod.Deposit,
            deposit.AmountSats - chargedFee,
            chargedFee,
            DateTimeOffset.UtcNow,
            PaymentHash: null,
            Bolt11: null,
            Preimage: null,
            Description: $"on-chain deposit {txId}:{vout}",
            TxId: txId);

        PaymentsById[payment.SdkPaymentId] = payment;
        Payments.Add(payment);
        return Task.FromResult(new SparkClaimDepositResult(payment, null));
    }

    public Task<SparkRecommendedFees> GetRecommendedFeesAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        if (FailRecommendedFeesWith is not null)
            throw FailRecommendedFeesWith;
        return Task.FromResult(RecommendedFees);
    }

    public sealed record ClaimCall(string TxId, uint Vout, SparkMaxFee MaxFee);

    #endregion

    #region Stable Balance

    /// <summary>The active stable-balance label the wallet reports. Null is deactivated.</summary>
    public string? StableBalanceActiveLabel { get; set; }

    /// <summary>
    /// Whether this wallet was connected with a stable-balance configuration.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The hazard that hid the deactivation bug.</b> The SDK separates which tokens a wallet has
    /// <em>available</em> — declared in the connect config — from which one is <em>active</em>. Ask a wallet
    /// with no config to deactivate and it throws <c>Stable balance is not configured</c>; a fake that let the
    /// call succeed regardless made "enabled but never disableable" invisible, in the same way a deterministic
    /// quote id hid F1 and a handle that was never disposed hid F2.
    /// </para>
    /// <para>
    /// Set by <see cref="FakeSparkStoreSettingsStore"/> on every reconnect, from the <em>production</em> rule
    /// for building that config — so narrowing the rule breaks these tests rather than passing them.
    /// </para>
    /// </remarks>
    public bool StableBalanceConfigured { get; set; } = true;

    /// <summary>Thrown by <see cref="GetUserSettingsAsync"/> when set.</summary>
    public Exception? FailUserSettingsWith { get; set; }

    /// <summary>Thrown by <see cref="SetStableBalanceActiveAsync"/> when set.</summary>
    public Exception? FailStableBalanceWith { get; set; }

    /// <summary>
    /// Token identifiers <see cref="FetchConversionLimitsAsync"/> will answer for.
    /// </summary>
    /// <remarks>
    /// Anything else is rejected, which is what the real SDK does with an identifier it does not know — and is
    /// the check the plugin relies on to refuse a mistyped token <em>before</em> storing it. A fake that
    /// answered for every string would let a store be configured for a token that does not exist.
    /// </remarks>
    public HashSet<string> KnownTokens { get; } = [StableBalanceSettings.DefaultTokenIdentifier];

    /// <summary>The BTC→token conversion floor, in satoshi, as measured live.</summary>
    public BigInteger? ConversionMinimumFromBitcoinSats { get; set; } = 800;

    public List<StableBalanceCall> StableBalanceCalls { get; } = [];
    public int RefundPendingConversionsCalls { get; private set; }

    public Task<SparkUserSettings> GetUserSettingsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        if (FailUserSettingsWith is not null)
            throw FailUserSettingsWith;
        return Task.FromResult(new SparkUserSettings(false, StableBalanceActiveLabel));
    }

    public Task SetStableBalanceActiveAsync(
        bool activate,
        string? label,
        CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        StableBalanceCalls.Add(new StableBalanceCall(activate, label));
        _writeLog?.Record($"sdk:stable:{(activate ? "on" : "off")}");

        if (FailStableBalanceWith is not null)
            throw FailStableBalanceWith;

        // What the real SDK does with a wallet that has no stable-balance config: it refuses, in both
        // directions. Deactivation is the one that matters, because it is the direction a merchant needs when
        // their money is already in the token.
        if (!StableBalanceConfigured)
            throw new SdkException.Generic("@v1=Stable balance is not configured");

        // Only the label changes. The *balance* deliberately does not: the real conversion runs on a background
        // worker and no event reports it, so a fake that moved the balance here would let a caller believe the
        // money had converted by the time this returned.
        StableBalanceActiveLabel = activate ? label : null;
        return Task.CompletedTask;
    }

    public Task<SparkConversionLimits> FetchConversionLimitsAsync(
        SparkConversionDirection direction,
        SparkTokenIdentifier token,
        CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();

        if (!KnownTokens.Contains(token.Value))
            throw new SdkException.InvalidInput($"@v1=Unknown token identifier: {token.Value}");

        // The unit of the returned minimum follows the *from* side, so the same field means satoshi in one
        // direction and token base units in the other. Modelled, because a caller that compared them would be
        // comparing a dollar figure with a sats figure.
        return Task.FromResult(direction is SparkConversionDirection.FromBitcoin
            ? new SparkConversionLimits(direction, ConversionMinimumFromBitcoinSats, null)
            : new SparkConversionLimits(direction, 500_000, null));
    }

    public Task RefundPendingConversionsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        RefundPendingConversionsCalls++;
        _writeLog?.Record("sdk:refund-conversions");
        return Task.CompletedTask;
    }

    public sealed record StableBalanceCall(bool Activate, string? Label);

    #endregion

    #region Cross-chain

    /// <summary>The mainnet USDB identifier, for tests that need a stable-balance token.</summary>
    public static SparkTokenIdentifier Usdb => new(StableBalanceSettings.DefaultTokenIdentifier);

    /// <summary>
    /// Whether the SDK's cross-chain configuration is set.
    /// </summary>
    /// <remarks>
    /// <b>The trap this fake exists to reproduce.</b> With it false the real SDK's route query returns an empty
    /// array and <em>no error at all</em> — the spike watched the identical call go from 0 routes to 54 purely
    /// by setting the config. The client turns that into
    /// <see cref="SparkCrossChainNotConfiguredException"/>, and this is what lets a test prove it does.
    /// </remarks>
    public bool CrossChainConfigured { get; set; } = true;

    /// <summary>
    /// The route table, defaulted to the shape observed live.
    /// </summary>
    /// <remarks>
    /// Three routes, all of which matter. Orchestra carries real USDT on arbitrum and can be funded from either
    /// balance. Boltz carries USDT on the same chain and <b>only from Bitcoin</b> — it cannot do token sends in
    /// v1 — and it carries <c>USDT0</c> elsewhere, which is the LayerZero token and a different asset a
    /// merchant expecting Tether will not accept. Every one of those is a way for a naive filter to pick the
    /// wrong route.
    /// </remarks>
    public List<SparkCrossChainRoute> CrossChainRoutes { get; } =
    [
        new(SparkCrossChainProvider.Orchestra, "arbitrum", "42161", "USDT",
            "0xFd086bC7CD5C481DCC9C85ebE478A1C0b69FCbb9", 6,
            [SparkCrossChainSource.Bitcoin, SparkCrossChainSource.Token], "route:orchestra:arbitrum:USDT"),
        new(SparkCrossChainProvider.Boltz, "arbitrum", "42161", "USDT",
            "0xFd086bC7CD5C481DCC9C85ebE478A1C0b69FCbb9", 6,
            [SparkCrossChainSource.Bitcoin], "route:boltz:arbitrum:USDT"),
        new(SparkCrossChainProvider.Boltz, "polygon", "137", "USDT0",
            "0xc2132d05d31c914a87c6611c10748aeb04b58e8f", 6,
            [SparkCrossChainSource.Bitcoin], "route:boltz:polygon:USDT0")
    ];

    /// <summary>Thrown by <see cref="GetCrossChainRoutesAsync"/> when set, in place of answering.</summary>
    public Exception? FailCrossChainRoutesWith { get; set; }

    /// <summary>Thrown by a cross-chain prepare when set, after the route has been chosen.</summary>
    public Exception? FailCrossChainQuoteWith { get; set; }

    /// <summary>
    /// Run after each prepare, so a test can move the market between the pre-flight quote and the send's.
    /// </summary>
    /// <remarks>
    /// The hazard it exists for: a cross-chain quote lives about a minute and the spread it names is not a
    /// promise. A caller that checked its fee ceiling only against the earlier quote would commit to whatever
    /// the send came back with, and nothing else in this fake can reproduce that.
    /// </remarks>
    public Action? WhenQuoted { get; set; }

    /// <summary>Thrown by <see cref="SendCrossChainAsync"/> when set, after the quote is approved.</summary>
    public Exception? FailCrossChainSendWith { get; set; }

    /// <summary>How many of the next cross-chain sends fail with the provider's expired-quote error.</summary>
    public int ExpireNextCrossChainQuotes { get; set; }

    /// <summary>
    /// The provider's own floor, in satoshi, below which a prepare is refused.
    /// </summary>
    /// <remarks>
    /// 1,500, the lowest amount that succeeded when the spike binary-searched it — the SDK exposes no getter,
    /// so this is discoverable only by attempting a prepare, and arrives as a <c>NetworkException</c> rather
    /// than as a typed "too small".
    /// </remarks>
    public long CrossChainMinimumSats { get; set; } = 1_500;

    /// <summary>
    /// Destination-asset base units per satoshi, as a rational, from the live quote the spike captured.
    /// </summary>
    /// <remarks>
    /// 35,721,666 USDT base units for 55,277 sats. Kept as a ratio rather than a rounded rate so the fake's
    /// arithmetic stays integral and a test can assert exact figures.
    /// </remarks>
    public (BigInteger Numerator, BigInteger Denominator) CrossChainRate { get; set; } = (35_721_666, 55_277);

    /// <summary>The provider's spread, in basis points of the gross destination amount.</summary>
    public long CrossChainFeeBps { get; set; } = 34;

    /// <summary>
    /// When set, the quote's <c>AmountInSats</c> is this rather than the computed overpay: a provider answering
    /// zero (or a negative) for what the send takes out of the wallet, while still naming a delivery. The value
    /// guard's debited side is the only thing that can catch the shape, so a test must be able to ask for it.
    /// </summary>
    public long? CrossChainAmountInSatsOverride { get; set; }

    /// <summary>
    /// How far the source leg is overpaid, in basis points, floored at 50 satoshi.
    /// </summary>
    /// <remarks>
    /// Defaulted to the <c>max(50 bps, ~50 sats)</c> that was measured live. Adjustable because the pad is
    /// <b>not derivable from any setting</b> — it absorbs the provider's fee as well as slippage, so it moves
    /// with the market — and a caller that sized a sweep against the default and never re-checked the quote
    /// would be caught out the first time it widened.
    /// </remarks>
    public long CrossChainOverpayBps { get; set; } = 50;

    /// <summary>
    /// How many prepares return a provider quote id before the rest come back without one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Null — the default — means every prepare carries an id, which is what every observed Orchestra quote
    /// did. The field is nullable on <c>SparkCrossChainQuote</c> all the same, and an external audit (H-2)
    /// found that a missing one silently disabled the only thing that makes a token-funded send recoverable:
    /// the caller wrote the id when there was one and sent anyway when there was not.
    /// </para>
    /// <para>
    /// Two settings, two shapes of the same hazard. <c>0</c> is a provider that never names its quotes at all.
    /// <c>1</c> is the worse one and the one the audit describes: the pre-flight quote has an id, so the row is
    /// written with a plausible-looking handle, and then the prepare the send actually commits to has none —
    /// so the recorded id belongs to a quote that was never used and can never match.
    /// </para>
    /// </remarks>
    public int? NullProviderQuoteIdAfterPrepares { get; set; }

    private int _prepareCount;

    public List<CrossChainRouteQuery> CrossChainRouteQueries { get; } = [];
    public List<CrossChainCall> CrossChainQuoteCalls { get; } = [];
    public List<CrossChainCall> CrossChainSendCalls { get; } = [];

    /// <summary>Quotes handed to the caller's approval callback, in order.</summary>
    public List<SparkCrossChainQuote> ApprovedCrossChainQuotes { get; } = [];

    public Task<IReadOnlyList<SparkCrossChainRoute>> GetCrossChainRoutesAsync(
        string address,
        CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        CrossChainRouteQueries.Add(new CrossChainRouteQuery(address));
        _writeLog?.Record("sdk:cc-routes");

        if (FailCrossChainRoutesWith is not null)
            throw FailCrossChainRoutesWith;

        // The real client raises this from the same condition — an empty array — rather than the SDK raising
        // anything. Reproduced at this seam because the client is what is under test above it.
        if (!CrossChainConfigured)
            throw new SparkCrossChainNotConfiguredException(address);

        return Task.FromResult<IReadOnlyList<SparkCrossChainRoute>>(CrossChainRoutes.ToList());
    }

    public Task<SparkCrossChainQuote> QuoteCrossChainAsync(
        SparkCrossChainRoute route,
        string recipientAddress,
        SparkSendAmount amount,
        uint? maxSlippageBps,
        CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        CrossChainQuoteCalls.Add(new CrossChainCall(route, recipientAddress, amount, maxSlippageBps, null));
        _writeLog?.Record("sdk:cc-quote");
        return Task.FromResult(Prepare(route, recipientAddress, amount));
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
        ThrowIfConfigured();
        CrossChainSendCalls.Add(
            new CrossChainCall(route, recipientAddress, amount, maxSlippageBps, idempotencyKey));
        _writeLog?.Record($"sdk:cc-send:{idempotencyKey ?? "no-key"}");

        // The rejection the spike could not verify live but that three sources agree on, and the reason the
        // token path needs a different crash-safety story at all. Checked first, exactly as the real SDK's
        // validation is: it fails the send outright rather than ignoring the key.
        if (idempotencyKey is not null && amount is SparkSendAmount.Token)
        {
            throw new SdkException.InvalidInput(
                "@v1=Idempotency key is not supported for payments with a token transfer leg (direct token send "
                + "or AMM conversion).");
        }

        // A second prepare, deliberately: this is what the real client does, and it is why the committed quote
        // id differs from the pre-flight one.
        var quote = Prepare(route, recipientAddress, amount);
        ApprovedCrossChainQuotes.Add(quote);

        var rejection = await approveQuote(quote).ConfigureAwait(false);
        if (rejection is not null)
            return new SparkCrossChainSendResult(null, quote, rejection);

        // Deduplication, but only where the SDK offers it. A keyed replay returns the original payment and
        // spends nothing; a keyless one has nothing to deduplicate on and would genuinely send twice, which is
        // exactly why the engine must never retry that path.
        if (idempotencyKey is not null && PaymentsById.TryGetValue(idempotencyKey, out var existing))
            return new SparkCrossChainSendResult(existing, quote, null);

        if (ExpireNextCrossChainQuotes > 0)
        {
            ExpireNextCrossChainQuotes--;
            throw new SdkException.SparkException(
                "@v1=Service error: Cross-chain quote has expired. Please re-prepare.");
        }

        if (FailCrossChainSendWith is not null)
            throw FailCrossChainSendWith;

        if (amount is SparkSendAmount.Bitcoin bitcoin)
        {
            // Debited by amountIn, not by the amount asked for. A fake that debited the requested amount would
            // never reproduce the case where a sweep sized to the whole balance cannot be funded.
            if (quote.AmountInSats > BalanceSats)
                throw new SdkException.SparkException("@v1=Tree service error: insufficient funds");
            BalanceSats -= quote.AmountInSats;
        }

        var conversion = new SparkConversionState(
            route.Provider,
            SparkConversionStatus.Pending,
            quote.ProviderQuoteId,
            $"order-{quote.ProviderQuoteId}",
            // Null: the provider has not delivered yet, and there is no event that will say when it does.
            DeliveredAmount: null,
            recipientAddress,
            route.Chain,
            route.Asset,
            route.Decimals);

        var payment = new SparkPayment(
            // Keyed sends adopt the key as the payment id; keyless ones get an id the caller has never seen,
            // which is the whole reason the provider quote id has to be persisted before the send.
            idempotencyKey ?? $"sdk-{Guid.NewGuid()}",
            SparkPaymentDirection.Send,
            SparkPaymentStatus.Pending,
            // No cross-chain payment method exists. A sats-funded send is a Spark transfer to the provider's
            // deposit address; a token-funded one is a Token transfer.
            amount is SparkSendAmount.Token ? SparkPaymentMethod.Token : SparkPaymentMethod.Spark,
            amount is SparkSendAmount.Bitcoin sats ? sats.Sats : 0,
            0,
            DateTimeOffset.UtcNow,
            PaymentHash: null,
            Bolt11: null,
            Preimage: null,
            Description: $"cross-chain to {recipientAddress}",
            TxId: null,
            Conversion: conversion);

        PaymentsById[payment.SdkPaymentId] = payment;
        Payments.Add(payment);
        return new SparkCrossChainSendResult(payment, quote, null);
    }

    /// <summary>
    /// One cross-chain prepare, modelling the arithmetic and the two ways it refuses.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Boltz always fails here</b>, with the exact message every one of the spike's six prepare attempts
    /// returned across three chains and three amounts. That is not a contrivance: the provider is unusable
    /// today, its routes nevertheless appear in the route table, and a fake that let Boltz prepare would let a
    /// route filter that trusts the table pass its tests and then fail on mainnet.
    /// </para>
    /// <para>
    /// <b><c>amountIn</c> for a token-funded send is deliberately absurd.</b> The field's meaning was only ever
    /// observed for a sats-funded send, and it is a satoshi figure; what it contains for a token source is
    /// unverified. Returning a number larger than any balance means a caller that applies the sats-side balance
    /// check on the token path fails immediately, rather than passing here and being wrong on mainnet.
    /// </para>
    /// </remarks>
    private SparkCrossChainQuote Prepare(
        SparkCrossChainRoute route,
        string recipientAddress,
        SparkSendAmount amount)
    {
        if (route.Provider is SparkCrossChainProvider.Boltz)
        {
            throw new SdkException.NetworkException(
                "@v1=Boltz API: BTC/TBTC pair not found. Is referral header configured?");
        }

        if (amount is SparkSendAmount.Token && !route.SupportsToken)
            throw new SdkException.InvalidInput("@v1=This route does not support token sends.");

        if (FailCrossChainQuoteWith is not null)
            throw FailCrossChainQuoteWith;

        BigInteger assetAmountIn;
        long amountInSats;

        switch (amount)
        {
            case SparkSendAmount.Bitcoin bitcoin:
                if (bitcoin.Sats < CrossChainMinimumSats)
                {
                    // The provider's own floor, enforced server-side and discoverable only by asking. Arrives
                    // as a network exception carrying the provider's prose, with no typed variant and no code.
                    throw new SdkException.NetworkException("@v1=Amount too small (code: 400)");
                }

                // The source leg is overpaid to absorb the fee and slippage: max(50 bps, ~50 sats), as measured.
                amountInSats = bitcoin.Sats + Math.Max(50, bitcoin.Sats * CrossChainOverpayBps / 10_000);
                assetAmountIn = new BigInteger(amountInSats) * CrossChainRate.Numerator / CrossChainRate.Denominator;
                // The hazard knob, applied after the honest answer is computed so the default is unchanged.
                amountInSats = CrossChainAmountInSatsOverride ?? amountInSats;
                break;

            case SparkSendAmount.Token token:
                assetAmountIn = token.BaseUnits;
                // See the remarks: unverified for a token source, so made unmistakably unusable.
                amountInSats = long.MaxValue;
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(amount));
        }

        var fee = assetAmountIn * CrossChainFeeBps / 10_000;
        var estimatedOut = assetAmountIn - fee;

        // Rounded down to whole cents, as every observed quote was.
        var cent = BigInteger.Pow(10, (int)Math.Max(0, route.Decimals - 2));
        if (cent > BigInteger.One)
            estimatedOut = estimatedOut / cent * cent;

        WhenQuoted?.Invoke();

        // Counted before the id is chosen, so "the first prepare keeps its id" reads the way it is written.
        var prepareOrdinal = ++_prepareCount;
        var quoteId = NullProviderQuoteIdAfterPrepares is { } keepFirst && prepareOrdinal > keepFirst
            ? null
            : $"q_{route.Chain}_{Guid.NewGuid():N}";

        return new SparkCrossChainQuote(
            route,
            recipientAddress,
            amountInSats,
            assetAmountIn,
            estimatedOut,
            fee,
            // Two thirds of the fee, billed in a different asset — as observed, where a USDT route's service
            // fee came back denominated in USDC.
            fee * 2 / 3,
            "USDC",
            0,
            DateTimeOffset.UtcNow.AddSeconds(60),
            // A FRESH id per prepare, which is what Orchestra does — a quote is a per-request object.
            //
            // This is the single most important cooperative-fake fix in this file. It previously returned a
            // deterministic $"q_{chain}_{amount}", so a pre-flight quote and the send's own prepare produced the
            // same id by accident, and a caller that persisted the wrong one still matched on recovery. That is
            // exactly the shape of bug this project has shipped twice: the fake was more forgiving than the SDK,
            // so the suite could not see it.
            //
            // Or no id at all — see NullProviderQuoteIdAfterPrepares. The field is nullable on the SDK's own
            // quote type and a fake that always filled it was, again, more forgiving than the type it models.
            quoteId,
            "spark1pgssfakedepositaddress");
    }

    public sealed record CrossChainRouteQuery(string Address);

    public sealed record CrossChainCall(
        SparkCrossChainRoute Route,
        string RecipientAddress,
        SparkSendAmount Amount,
        uint? MaxSlippageBps,
        string? IdempotencyKey);

    #endregion

    #region Cross-chain receive

    /// <summary>
    /// The receive route table, in the shape the provider's live table had when this was written.
    /// </summary>
    /// <remarks>
    /// Chosen for what can go wrong with each. USDC and USDT on six-decimal EVM chains, Solana and Tron are the
    /// ordinary case. BSC is eighteen decimals, where a six-decimal assumption misprices every amount by 10^12.
    /// <c>arc</c> can only land a token, so it must not be offered to a store without Stable Balance. <c>USDT0</c>
    /// is a different token from <c>USDT</c>, and Boltz serves no receive at all.
    /// </remarks>
    public List<SparkCrossChainReceiveRoute> CrossChainReceiveRoutes { get; } =
    [
        ReceiveRoute("base", "8453", "USDC", "0x833589fCD6eDb6E08f4c7C32D4f71b54bdA02913", 6),
        ReceiveRoute("ethereum", "1", "USDC", "0xA0b86991c6218b36c1d19D4a2e9Eb0cE3606eB48", 6),
        ReceiveRoute("solana", "solana:5eykt4UsFv8P8NJdTREpY1vzqKqZKvdp", "USDC", "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v", 6),
        ReceiveRoute("bsc", "56", "USDC", "0x8AC76a51cc950d9822D68b83fE1Ad97B32Cd580d", 18),
        ReceiveRoute("arc", "5042", "USDC", "0x3600000000000000000000000000000000000000", 6, landsAsBitcoin: false),
        ReceiveRoute("tron", "728126428", "USDT", "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", 6),
        ReceiveRoute("ethereum", "1", "USDT", "0xdAC17F958D2ee523a2206206994597C13D831ec7", 6),
        ReceiveRoute("bsc", "56", "USDT", "0x55d398326f99059ff775485246999027b3197955", 18),
        ReceiveRoute("arbitrum", "42161", "USDT0", "0xFd086bC7CD5C481DCC9C85ebE478A1C0b69FCbb9", 6),
        ReceiveRoute("polygon", "137", "USDT", "0xc2132d05d31c914a87c6611c10748aeb04b58e8f", 6,
            provider: SparkCrossChainProvider.Boltz)
    ];

    public static SparkCrossChainReceiveRoute ReceiveRoute(
        string chain,
        string? chainId,
        string asset,
        string? contract,
        uint decimals,
        bool landsAsBitcoin = true,
        SparkCrossChainLimits? bitcoinLimits = null,
        SparkCrossChainProvider provider = SparkCrossChainProvider.Orchestra) =>
        new(provider, chain, chainId, asset, contract, decimals, landsAsBitcoin, LandsAsToken: true,
            bitcoinLimits, Handle: $"receive-route:{provider}:{chain}:{asset}");

    public Exception? FailCrossChainReceiveRoutesWith { get; set; }

    public Exception? FailCrossChainReceiveWith { get; set; }

    /// <summary>When set, a quote waits on this before answering — for a test to hold one mid-flight.</summary>
    public TaskCompletionSource? HoldCrossChainReceiveUntil { get; set; }

    /// <summary>BTC price used to size the sats a receive is expected to land, in USD.</summary>
    public long ReceiveBitcoinPriceUsd { get; set; } = 100_000;

    /// <summary>The provider's fixed fee on a receive, in USD millionths; it rides on the deposit.</summary>
    public long ReceiveFixedFeeMicroUsd { get; set; } = 50_000;

    /// <summary>The provider's proportional fee on a receive, in basis points of the amount.</summary>
    public long ReceiveFeeBps { get; set; } = 30;

    /// <summary>
    /// Base units added to every deposit: the unrounded tail the SDK's proportional sizing leaves on an 18-decimal
    /// route, below the six decimals a payer is asked at.
    /// </summary>
    public BigInteger ReceiveDepositDust { get; set; }

    /// <summary>Where a receive lands: sats, or the Stable Balance token when a test sets this.</summary>
    public bool ReceiveLandsAsToken { get; set; }

    /// <summary>How long the provider holds a receive quote's price: about two minutes, measured on mainnet.</summary>
    public TimeSpan ReceiveQuoteLifetime { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// When set, the expiry every receive quote carries instead of <see cref="ReceiveQuoteLifetime"/> from now — for
    /// the values the real client produces at its edges, such as the clamp to the last representable second.
    /// </summary>
    public DateTimeOffset? ReceiveQuoteExpiresAt { get; set; }

    /// <summary>
    /// When set, the fingerprint every receive quote carries whatever it is asked for — a provider whose price and
    /// fee did not move at all between quotes, for the service's give-up path.
    /// </summary>
    public (BigInteger Expected, BigInteger ServiceFee)? ReceiveFingerprint { get; set; }

    public List<CrossChainReceiveCall> CrossChainReceiveCalls { get; } = [];

    private int _receiveCount;

    public Task<IReadOnlyList<SparkCrossChainReceiveRoute>> GetCrossChainReceiveRoutesAsync(
        CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        _writeLog?.Record("sdk:cc-receive-routes");
        if (FailCrossChainReceiveRoutesWith is not null)
            throw FailCrossChainReceiveRoutesWith;
        return Task.FromResult<IReadOnlyList<SparkCrossChainReceiveRoute>>(CrossChainReceiveRoutes.ToList());
    }

    /// <summary>
    /// A receive quote sized the way the SDK sizes one on <c>FeesExcluded</c>: the payer's deposit is the amount
    /// plus the provider's fee, and the wallet expects the amount's worth of sats (or USDB). Each quote gets its own
    /// deposit address, as the provider's do.
    /// </summary>
    public async Task<SparkCrossChainReceiveQuote> ReceiveCrossChainAsync(
        SparkCrossChainReceiveRoute route,
        BigInteger amount,
        uint maxSlippageBps,
        CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        // Locked: the service asks for quotes concurrently, and a List loses an Add it is raced on.
        lock (CrossChainReceiveCalls)
            CrossChainReceiveCalls.Add(new CrossChainReceiveCall(route, amount, maxSlippageBps));
        _writeLog?.Record("sdk:cc-receive");

        if (HoldCrossChainReceiveUntil is { } hold)
            await hold.Task.ConfigureAwait(false);
        if (FailCrossChainReceiveWith is not null)
            throw FailCrossChainReceiveWith;
        if (route.Handle is null)
            throw new InvalidOperationException("The route did not come from the SDK's own route table.");

        var index = Interlocked.Increment(ref _receiveCount);
        var scale = BigInteger.Pow(10, (int)route.Decimals);
        var fixedFee = ReceiveFixedFeeMicroUsd * scale / 1_000_000;
        var proportional = amount * ReceiveFeeBps / 10_000;
        var deposit = amount + fixedFee + proportional + ReceiveDepositDust;

        // Sats for the amount at the configured price, floored to the sat; or USDB base units (6 dp) at par, floored
        // to the cent as the provider floors a USDB estimate, with the sub-cent remainder counted in the quote's
        // total fee as the provider's roundingFeeAmount is. Deterministic, as the real sizing is at a fixed rate: equal
        // targets quote identical fingerprints, and a target a millionth apart differs only in that remainder.
        BigInteger expected;
        var rounding = BigInteger.Zero;
        if (ReceiveLandsAsToken)
        {
            var usdb = amount * 1_000_000 / scale;
            expected = usdb - usdb % 10_000;
            rounding = (usdb - expected) * scale / 1_000_000;
        }
        else
        {
            expected = amount * 100_000_000 / (scale * ReceiveBitcoinPriceUsd);
        }

        var address = route.Chain switch
        {
            "tron" => $"TFake{index:D29}",
            "solana" => $"So1Fake{index:D37}",
            _ => "0x" + index.ToString("x40", System.Globalization.CultureInfo.InvariantCulture)
        };

        var serviceFee = fixedFee + proportional + rounding;
        if (ReceiveFingerprint is { } fixedFingerprint)
            (expected, serviceFee) = fixedFingerprint;

        return new SparkCrossChainReceiveQuote(
            route,
            address,
            deposit,
            expected,
            ReceiveLandsAsToken ? "USDB" : "BTC",
            ReceiveLandsAsToken ? Usdb.Value : null,
            serviceFee,
            route.Asset,
            ReceiveQuoteExpiresAt ?? DateTimeOffset.UtcNow + ReceiveQuoteLifetime,
            address);
    }

    /// <summary>
    /// The inbound payment the SDK reports once the provider delivers a quote: a Spark transfer (or a token one)
    /// carrying the provider's conversion details, frozen from the quote exactly as the real provider row does.
    /// </summary>
    /// <param name="paid">
    /// What the payer actually deposited, in route base units, as the provider's order reports it. Defaults to the
    /// SDK's quote-time deposit — which is also what the real SDK reports when the order carries no <c>amountIn</c>.
    /// </param>
    /// <param name="delivered">What reached the wallet, in the landing asset's units. Defaults to the quote's estimate.</param>
    /// <param name="withConversion">
    /// False reproduces the first report of a receive, before the provider's details arrive — a plain transfer
    /// with nothing to attribute it by.
    /// </param>
    public static SparkPayment CrossChainReceivePayment(
        SparkCrossChainReceiveQuote quote,
        string sdkPaymentId,
        BigInteger? paid = null,
        bool withConversion = true,
        SparkPaymentStatus status = SparkPaymentStatus.Completed,
        BigInteger? delivered = null,
        DateTimeOffset? at = null) =>
        new(
            sdkPaymentId,
            SparkPaymentDirection.Receive,
            status,
            quote.TokenIdentifier is null ? SparkPaymentMethod.Spark : SparkPaymentMethod.Token,
            (long)quote.ExpectedReceivedAmount,
            0,
            at ?? DateTimeOffset.UtcNow,
            PaymentHash: null,
            Bolt11: null,
            Preimage: null,
            Description: null,
            Conversion: withConversion
                ? new SparkConversionState(
                    SparkCrossChainProvider.Orchestra,
                    SparkConversionStatus.Completed,
                    ProviderQuoteId: $"orchestra-quote-{sdkPaymentId}",
                    ProviderOrderId: $"orchestra-order-{sdkPaymentId}",
                    DeliveredAmount: delivered ?? quote.ExpectedReceivedAmount,
                    RecipientAddress: "spark1pgssfakewalletaddress",
                    Chain: quote.Route.Chain,
                    Asset: quote.Route.Asset,
                    AssetDecimals: quote.Route.Decimals,
                    ChainId: quote.Route.ChainId,
                    AssetContract: quote.Route.ContractAddress,
                    AssetAmountIn: paid ?? quote.DepositAmount,
                    EstimatedOut: quote.ExpectedReceivedAmount,
                    ServiceFeeAmount: quote.ServiceFeeAmount,
                    ExternalTxHash: $"0xpayer{sdkPaymentId}")
                : null);

    public sealed record CrossChainReceiveCall(SparkCrossChainReceiveRoute Route, BigInteger Amount, uint MaxSlippageBps);

    #endregion

    #region Unilateral exit

    /// <summary>
    /// The leaves an automatic selection would pick, and their values.
    /// </summary>
    /// <remarks>
    /// Empty by default is <b>not</b> laziness. A unilateral-exit quote with <c>Auto</c> selection returns no
    /// leaves whenever nothing clears the requested fee rate, and that is a normal answer the caller has to
    /// report as "nothing worth exiting" rather than as a fault — so the fake's default state is the one that
    /// catches a caller treating an empty quote as success.
    /// </remarks>
    public List<SparkExitLeaf> ExitLeaves { get; } = [];

    /// <summary>Total fee the quote reports, in satoshi.</summary>
    public long ExitTotalFeeSat { get; set; } = 3_000;

    /// <summary>The fan-out's share of <see cref="ExitTotalFeeSat"/>.</summary>
    public long ExitFanoutFeeSat { get; set; } = 500;

    /// <summary>
    /// The single confirmed output the exit must be funded with, in satoshi.
    /// </summary>
    /// <remarks>
    /// Deliberately larger than <see cref="ExitTotalFeeSat"/>, as the real quote's is: the funding UTXO has to
    /// cover every fee plus the fan-out's own outputs, so a caller that funds against the fee total alone is
    /// under-funded and this default is what catches it.
    /// </remarks>
    public long ExitSingleUtxoFundingSat { get; set; } = 4_200;

    /// <summary>Every prepare this fake has been asked for, in order.</summary>
    public List<ExitQuoteCall> ExitQuoteCalls { get; } = [];

    /// <summary>Every build this fake has been asked for, in order.</summary>
    public List<ExitBuildCall> ExitBuildCalls { get; } = [];

    /// <summary>Every check this fake has been asked for, in order.</summary>
    public List<ExitCheckCall> ExitCheckCalls { get; } = [];

    /// <summary>Every export this fake has been asked for, in order.</summary>
    public List<string> ExitExportCalls { get; } = [];

    /// <summary>Every import this fake has been asked for, in order, with the blob it was handed.</summary>
    public List<string> ExitImportCalls { get; } = [];

    /// <summary>
    /// The status the build gives every transaction it hands back.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Defaults to <see cref="SparkExitTxReadiness.Ready"/>, not to a single "unconfirmed".</b> SDK 0.25
    /// replaced the flat status enum with a union because the useful question stopped being "is it mined" and
    /// became "may I broadcast it yet", so one status for the whole set is precisely the shape that cannot
    /// express the states the page and the service now have to handle. A test that wants a mixed set — some
    /// ready, some waiting on a timelock at a known height, some confirmed — sets this per case.
    /// </para>
    /// <para>
    /// The transaction whose readiness differs most usefully is the tree node: it is the one with a CSV timelock,
    /// so <see cref="ExitReadiness"/> set to <see cref="SparkExitTxReadiness.Waiting"/> with
    /// <see cref="ExitSpendableAtHeight"/> is what a real set looks like one block after the fan-out confirms.
    /// </para>
    /// </remarks>
    public SparkExitTxReadiness ExitReadiness { get; set; } = SparkExitTxReadiness.Ready;

    /// <summary>
    /// When set, the build returns the quote's leaves but <b>no transactions at all</b>.
    /// </summary>
    /// <remarks>
    /// This is a distinct state from an empty <em>quote</em>, and the difference is the whole point. An empty
    /// quote means the leaves the operator pinned are no longer in the wallet, which is a refusal. An empty
    /// transaction set means the leaves are still there and the SDK has already seen every step this exit
    /// planned confirm on chain — a resumed build with nothing left to do, which is a success. Reproducing it
    /// means keeping <see cref="ExitLeaves"/> populated while suppressing the set, so a caller cannot confuse
    /// the two.
    /// </remarks>
    public bool ExitBuildsNoTransactions { get; set; }

    /// <summary>Block height stamped on a <see cref="SparkExitTxReadiness.Confirmed"/> transaction.</summary>
    public uint? ExitConfirmedAtHeight { get; set; }

    /// <summary>Height stamped on a <see cref="SparkExitTxReadiness.Waiting"/> transaction.</summary>
    public uint? ExitSpendableAtHeight { get; set; }

    /// <summary>
    /// The verdict <see cref="CheckUnilateralExitAsync"/> reports, overriding <see cref="NextCheckVerdict"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="SparkExitVerdict.Valid"/> and deliberately <b>not</b> <see cref="SparkExitVerdict.Done"/>: a
    /// check whose default answer is "this exit is finished" would let a caller treat every refresh as success
    /// without ever reading the verdict, and no test would catch it. "On track" is the unremarkable answer; a
    /// test that wants Done asks for it.
    /// </remarks>
    public SparkExitVerdict CheckVerdict { get; set; } = SparkExitVerdict.Valid;

    /// <summary>
    /// Consumed once by the next <see cref="CheckUnilateralExitAsync"/>, then cleared, so a test can script
    /// Valid → Done across two refreshes of the same exit.
    /// </summary>
    public SparkExitVerdict? NextCheckVerdict { get; set; }

    /// <summary>Thrown by a check when set, instead of answering.</summary>
    public Exception? FailCheckWith { get; set; }

    /// <summary>Thrown by an export when set, instead of answering.</summary>
    public Exception? FailExportWith { get; set; }

    /// <summary>Thrown by an import when set, instead of answering.</summary>
    public Exception? FailImportWith { get; set; }

    /// <summary>
    /// When set, what an export returns instead of <see cref="ExitStateToExport"/> — for a test that needs the
    /// export to do something while it runs (an event arriving mid-export) or never to finish at all.
    /// </summary>
    public Func<Task<string>>? ExportOverride { get; set; }

    /// <summary>
    /// When set, what an import returns instead of <see cref="ExitStateImportResult"/> — for a test that needs
    /// an import that hangs, or that answers differently per blob.
    /// </summary>
    public Func<string, Task<SparkExitStateImport>>? ImportOverride { get; set; }

    /// <summary>
    /// The blob <see cref="ExportUnilateralExitStateAsync"/> hands back.
    /// </summary>
    /// <remarks>
    /// A short opaque string by default, because that is all any caller may do with it: the format is the SDK's
    /// own and nothing in the plugin may interpret it. A test that asserted on its shape would be pinning an
    /// encoding this side is not allowed to know.
    /// </remarks>
    public string ExitStateToExport { get; set; } = "exit-state-blob";

    /// <summary>
    /// What <see cref="ImportUnilateralExitStateAsync"/> reports having restored.
    /// </summary>
    /// <remarks>
    /// All zeros by default, so <see cref="SparkExitStateImport.RestoredNothing"/> is true for a test that did
    /// not configure it. That is the answer a caller must not render as "your backup is in place":
    /// <c>ImportUnilateralExitStateResponse</c> with nothing imported is a perfectly successful call that
    /// restored nothing, and a fake defaulting to a cheerful count would hide a caller that never read it.
    /// </remarks>
    public SparkExitStateImport ExitStateImportResult { get; set; } = new(0, 0, 0, 0);

    /// <summary>Thrown by a prepare when set, before any quote is produced.</summary>
    public Exception? FailExitQuoteWith { get; set; }

    /// <summary>Thrown by a build when set, <em>after</em> the quote has been approved.</summary>
    public Exception? FailExitBuildWith { get; set; }

    /// <summary>
    /// Run after each prepare, so a test can move the wallet's tree between the quote a page showed and the
    /// quote a build commits to.
    /// </summary>
    /// <remarks>
    /// The hazard this exists for is the sharpest one on the exit surface, and it is <em>not</em> the
    /// cooperative-exit one. A unilateral-exit quote never expires and carries no id, so a stale one is not
    /// rejected by anything — it simply describes a different set of leaves than the wallet now has, and a build
    /// against it commits to leaves the operator did not fund for. Mutating <see cref="ExitLeaves"/> from here
    /// is how a test proves the caller re-quotes inside the build.
    /// </remarks>
    public Action? WhenExitQuoted { get; set; }

    /// <summary>
    /// When set, every prepare, build and check waits on it before doing anything — and ignores the caller's
    /// token while it waits.
    /// </summary>
    /// <remarks>
    /// The binding's exit calls take no cancellation, and a prepare begins with a refresh from the Spark
    /// operators that can hang while they are unreachable. A fake that honoured the token would let a caller
    /// look bounded without bounding anything; this one waits exactly as long as the native call would, which is
    /// for as long as the test says.
    /// </remarks>
    public TaskCompletionSource? HoldExitCalls { get; set; }

    private Task HeldExitCall() => HoldExitCalls?.Task ?? Task.CompletedTask;

    public async Task<SparkExitQuote> PrepareUnilateralExitAsync(
        ulong feeRateSatPerVbyte,
        string destinationAddress,
        IReadOnlyList<string>? leafIds,
        CancellationToken cancellationToken = default)
    {
        await HeldExitCall();
        return await PrepareUnilateralExitCoreAsync(feeRateSatPerVbyte, destinationAddress, leafIds);
    }

    private Task<SparkExitQuote> PrepareUnilateralExitCoreAsync(
        ulong feeRateSatPerVbyte,
        string destinationAddress,
        IReadOnlyList<string>? leafIds)
    {
        ThrowIfConfigured();
        ExitQuoteCalls.Add(new ExitQuoteCall(feeRateSatPerVbyte, destinationAddress, leafIds?.ToList()));

        if (FailExitQuoteWith is not null)
            throw FailExitQuoteWith;

        var quote = BuildExitQuote(feeRateSatPerVbyte, destinationAddress, leafIds);
        WhenExitQuoted?.Invoke();
        return Task.FromResult(quote);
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
        await HeldExitCall();
        return await UnilateralExitCoreAsync(
            feeRateSatPerVbyte, destinationAddress, leafIds, fundingUtxos, fundingSecretKey, approveQuote);
    }

    private Task<SparkExitResult> UnilateralExitCoreAsync(
        ulong feeRateSatPerVbyte,
        string destinationAddress,
        IReadOnlyList<string>? leafIds,
        IReadOnlyList<SparkExitFundingUtxo> fundingUtxos,
        byte[]? fundingSecretKey,
        Func<SparkExitQuote, string?> approveQuote)
    {
        ThrowIfConfigured();
        ArgumentNullException.ThrowIfNull(fundingUtxos);
        ArgumentNullException.ThrowIfNull(approveQuote);

        // Quoted inside the build, exactly as the real client does, so the veto sees the fresh quote rather than
        // whatever the caller last looked at.
        ExitQuoteCalls.Add(new ExitQuoteCall(feeRateSatPerVbyte, destinationAddress, leafIds?.ToList()));
        if (FailExitQuoteWith is not null)
            throw FailExitQuoteWith;

        var quote = BuildExitQuote(feeRateSatPerVbyte, destinationAddress, leafIds);
        WhenExitQuoted?.Invoke();

        var rejection = approveQuote(quote);
        ExitBuildCalls.Add(new ExitBuildCall(
            feeRateSatPerVbyte,
            destinationAddress,
            leafIds?.ToList(),
            fundingUtxos.ToList(),
            fundingSecretKey?.Length ?? 0,
            rejection));

        if (rejection is not null)
            throw new SparkExitRefusedException(rejection);

        if (FailExitBuildWith is not null)
            throw FailExitBuildWith;

        // The funding check the real SDK makes, reproduced rather than stipulated: the shortfall is discovered at
        // build time and names the amount that would have worked — and it is judged on what the funding has
        // become, not on what was handed in, exactly as the SDK's resolve_funding does.
        // Only when this quote needs funding: an all-cooperative recovery is built with no funding inputs and no
        // signer, and judging it against the fan-out-sized requirement would fail a build the SDK would accept.
        var funded = FollowedFundingSat(fundingUtxos);
        if (quote.RequiresFunding && funded < ExitSingleUtxoFundingSat)
            throw new SparkExitFundingShortfallException(ExitSingleUtxoFundingSat);

        // Signed and inert. Nothing in this fake, and nothing in the real SDK, broadcasts any of it.
        //
        // The shape is the real one: a fan-out that goes out first and alone, one tree node per leaf carrying a
        // CPFP child and the CSV timelock, and a sweep that depends on every node. Each transaction's status is
        // derived from ExitReadiness rather than fixed, because a set where everything reports the same readiness
        // cannot express what the page has to render: at most the fan-out is broadcastable and everything below
        // it is waiting on a confirmation or a timelock.
        // A resumed build whose every planned step is already confirmed on chain hands back no transactions at all.
        // The leaves come back with the quote, so this is distinguishable from "the leaves are gone" — which is
        // the case the caller refuses on.
        if (ExitBuildsNoTransactions)
            return Task.FromResult(new SparkExitResult(
                quote.RecoverableValueSat,
                quote.TotalFeeSat,
                feeRateSatPerVbyte,
                destinationAddress,
                [],
                quote.Leaves,
                ExitRefusedLeaves.ToList()));

        var sweepDependsOn = quote.Leaves.Select(leaf => ExitTxid($"node:{leaf.LeafId}")).ToList();
        var transactions = new List<SparkExitTransaction>
        {
            new(SparkExitTxKind.Fanout, null, ExitTxid("fanout"), ExitHex("fanout"), null, null, [], ExitStatus())
        };

        transactions.AddRange(quote.Leaves.Select(leaf => new SparkExitTransaction(
            SparkExitTxKind.TreeNode,
            $"node:{leaf.LeafId}",
            ExitTxid($"node:{leaf.LeafId}"),
            ExitHex($"node:{leaf.LeafId}"),
            // A CPFP child, because a tree node pays no fee of its own and must go out as a package. A fake
            // that left this null would let a caller ship single-transaction broadcast instructions.
            ExitHex($"cpfp:{leaf.LeafId}"),
            1_008,
            [ExitTxid("fanout")],
            ExitStatus())));

        transactions.Add(new SparkExitTransaction(
            SparkExitTxKind.Sweep, null, ExitTxid("sweep"), ExitHex("sweep"), null, null, sweepDependsOn,
            ExitStatus()));

        // One cooperative recovery per cooperative leaf, and it is not an exit step: the operators co-sign it
        // against an output they already put on-chain, it pays its own fee, and it has no child, no timelock and
        // no dependency. Added after the unilateral chain so the set keeps the SDK's shape — the cooperative
        // ones are independent of it and can go out whenever the build returns.
        transactions.AddRange(quote.Leaves.Where(leaf => leaf.IsCooperative).Select(leaf =>
            new SparkExitTransaction(
                SparkExitTxKind.Cooperative,
                // The leaf id, as the SDK reports it for a cooperative recovery and a refund.
                leaf.LeafId,
                ExitTxid($"coop:{leaf.LeafId}"),
                ExitHex($"coop:{leaf.LeafId}"),
                null,
                null,
                [],
                new SparkExitTxStatus(SparkExitTxReadiness.Ready))));

        return Task.FromResult(new SparkExitResult(
            quote.RecoverableValueSat,
            quote.TotalFeeSat,
            feeRateSatPerVbyte,
            destinationAddress,
            transactions,
            quote.Leaves,
            ExitRefusedLeaves.ToList()));
    }

    /// <summary>
    /// Leaves the operators refuse to co-sign, reported in the build's <c>failed</c> list.
    /// </summary>
    /// <remarks>
    /// Empty by default: a refusal is the exception, not the shape. A build with one here still succeeds and
    /// still returns everything else, which is the property a caller has to survive — the failed leaf needs an
    /// attempt of its own and must not read as a failed exit.
    /// </remarks>
    public List<SparkExitFailedLeaf> ExitRefusedLeaves { get; } = [];

    /// <summary>
    /// The txid this fake gives the exit transaction it labels <paramref name="label"/>: 64 hex digits, stable.
    /// </summary>
    /// <remarks>
    /// Real-shaped rather than readable, because the service refuses a stored set whose txids and hex are not
    /// what Bitcoin would produce — the page turns them into a shell command — and a fake that handed back
    /// <c>"txid:fanout"</c> would have every build read back as unreadable. Tests name a transaction by passing
    /// the same label here.
    /// </remarks>
    public static string ExitTxid(string label) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(label))).ToLowerInvariant();

    /// <summary>Even-length hex standing in for a signed transaction, distinct per label.</summary>
    public static string ExitHex(string label) =>
        "02000000" + Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(label)).ToLowerInvariant();

    /// <summary>
    /// Funding outpoints an earlier attempt spent in a confirmed transaction, mapped to the outputs that spend
    /// produced on the same script.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The SDK's second-attempt contract, reproduced because it is the hazard: once a fan-out or a CPFP child
    /// has confirmed, the output the operator sent no longer exists, and what the money became is a handful of
    /// smaller outputs — each below a whole-exit requirement, and some of them possibly spent again. The real
    /// SDK walks a supplied outpoint to those descendants and funds from them; a caller that instead re-lists the
    /// address and picks the one biggest output asks the operator to fund the exit twice.
    /// </para>
    /// <para>
    /// An outpoint absent from this map is taken at face value, which covers both the unspent case and the SDK's
    /// "spent only by an unconfirmed transaction" rule: that spend is this exit's own in-flight child, which the
    /// rebuild replaces, so the outpoint is still the caller's to spend. Descendants are de-duplicated by
    /// outpoint, as the SDK does, so an output that is both passed in and reached by following counts once.
    /// </para>
    /// </remarks>
    public Dictionary<string, List<SparkExitFundingUtxo>> ExitFundingSpentInto { get; } = new(StringComparer.Ordinal);

    private long FollowedFundingSat(IReadOnlyList<SparkExitFundingUtxo> supplied)
    {
        var resolved = new Dictionary<string, long>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var frontier = new Stack<SparkExitFundingUtxo>(supplied);

        while (frontier.TryPop(out var input))
        {
            if (!visited.Add(input.OutPoint))
                continue;

            if (ExitFundingSpentInto.TryGetValue(input.OutPoint, out var became))
            {
                foreach (var descendant in became)
                    frontier.Push(descendant);
                continue;
            }

            resolved[input.OutPoint] = input.ValueSat;
        }

        return resolved.Values.Sum();
    }

    /// <summary>One transaction status, derived from the readiness this fake is configured with.</summary>
    /// <remarks>
    /// The two heights travel with the readiness exactly as the SDK reports them, and each is attached only to
    /// the case it belongs to — a <c>Confirmed</c> transaction with a <c>spendableAtHeight</c> or a waiting one
    /// with a block height is a shape the union cannot produce.
    /// </remarks>
    private SparkExitTxStatus ExitStatus() => ExitReadiness switch
    {
        SparkExitTxReadiness.Confirmed => new SparkExitTxStatus(
            SparkExitTxReadiness.Confirmed, BlockHeight: ExitConfirmedAtHeight),
        SparkExitTxReadiness.Waiting => new SparkExitTxStatus(
            SparkExitTxReadiness.Waiting, SpendableAtHeight: ExitSpendableAtHeight),
        _ => new SparkExitTxStatus(ExitReadiness)
    };

    public async Task<SparkExitProgress> CheckUnilateralExitAsync(
        SparkExitResult exit,
        CancellationToken cancellationToken = default)
    {
        await HeldExitCall();
        return await CheckUnilateralExitCoreAsync(exit);
    }

    private Task<SparkExitProgress> CheckUnilateralExitCoreAsync(SparkExitResult exit)
    {
        ThrowIfConfigured();
        ArgumentNullException.ThrowIfNull(exit);
        ExitCheckCalls.Add(new ExitCheckCall(exit));

        if (FailCheckWith is not null)
            throw FailCheckWith;

        // Consumed once, so a test can script Valid → Done across two refreshes rather than flipping the
        // memorable property and losing the first answer.
        var verdict = NextCheckVerdict ?? CheckVerdict;
        NextCheckVerdict = null;

        // The transactions are handed back with this fake's configured readiness rather than with the statuses
        // they came in with, which is what the SDK does: it reads the chain and replaces them. A check that
        // echoed its input would let a caller appear to refresh the stored set without the read ever happening.
        return Task.FromResult(new SparkExitProgress(
            verdict,
            exit.RecoverableValueSat,
            exit.TotalFeeSat,
            exit.Transactions
                .Select(transaction => transaction with { Status = ExitStatus() })
                .ToList()));
    }

    public Task<string> ExportUnilateralExitStateAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        lock (ExitExportCalls)
            ExitExportCalls.Add("export");

        if (ExportOverride is { } exportOverride)
            return exportOverride();

        return FailExportWith is not null
            ? Task.FromException<string>(FailExportWith)
            : Task.FromResult(ExitStateToExport);
    }

    public Task<SparkExitStateImport> ImportUnilateralExitStateAsync(
        string exitState,
        CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        lock (ExitImportCalls)
            ExitImportCalls.Add(exitState);

        if (ImportOverride is { } importOverride)
            return importOverride(exitState);

        return FailImportWith is not null
            ? Task.FromException<SparkExitStateImport>(FailImportWith)
            : Task.FromResult(ExitStateImportResult);
    }

    /// <remarks>
    /// A pinned selection is honoured by filtering, and an id that is no longer in the tree simply does not come
    /// back — which is how a test reproduces the case a resume has to survive: the operator funded for a leaf
    /// set that has since changed under them.
    /// </remarks>
    private SparkExitQuote BuildExitQuote(
        ulong feeRateSatPerVbyte,
        string destinationAddress,
        IReadOnlyList<string>? leafIds)
    {
        // A leaf whose exit is over on-chain is dropped whether it was named or not, and reported back — the
        // SDK's drop_finished_leaves. A named leaf that is simply not in ExitLeaves is dropped silently, which is
        // the SDK's "not in local storage" skip and the case a resuming caller has to refuse.
        var selected = (leafIds is null || leafIds.Count == 0
                ? ExitLeaves
                : ExitLeaves.Where(leaf => leafIds.Contains(leaf.LeafId)))
            .Where(leaf => !ExitFinishedLeafIds.Contains(leaf.LeafId))
            .ToList();

        // A recovery of nothing but cooperative leaves needs no funding at all, which is the SDK's absent
        // funding requirement rather than a zero-sized one — see SparkExitQuote.RequiresFunding. The fake has to
        // model it because the service has a separate path for it: no explorer, no selection, no signer.
        var requiresFunding = selected.Any(leaf => !leaf.IsCooperative);

        return new SparkExitQuote(
            selected.Sum(leaf => leaf.ValueSat),
            selected.Count == 0 ? 0 : ExitTotalFeeSat,
            requiresFunding ? ExitSingleUtxoFundingSat : 0,
            selected,
            requiresFunding ? ExitFanoutFeeSat : 0,
            requiresFunding
                ? selected
                    .Where(leaf => !leaf.IsCooperative)
                    .Select(leaf => new SparkExitBranchFunding(
                        leaf.LeafId, ExitSingleUtxoFundingSat / selected.Count))
                    .ToList()
                : [],
            feeRateSatPerVbyte,
            destinationAddress,
            ExitFinishedLeafIds.ToList(),
            RequiresFunding: requiresFunding,
            Skipped: ExitSkippedLeaves.ToList());
    }

    /// <summary>
    /// Leaves the quote looks at and leaves out, as the SDK's <c>skipped</c> list does.
    /// </summary>
    /// <remarks>
    /// Empty by default, because an ordinary quote skips nothing: every leaf in <see cref="ExitLeaves"/> either
    /// clears the fee rate or would not be there. A test that wants the "why is this list shorter than my
    /// balance" case adds one.
    /// </remarks>
    public List<SparkExitSkippedLeaf> ExitSkippedLeaves { get; } = [];

    /// <summary>
    /// Leaves the chain shows as finished — refund swept, or branch stopped — which every quote leaves out and
    /// reports in <see cref="SparkExitQuote.FinishedLeafIds"/>, as the SDK's <c>exit_chain_state</c> does.
    /// </summary>
    /// <remarks>
    /// Distinct from removing a leaf from <see cref="ExitLeaves"/>, and the distinction is the point: a finished
    /// leaf is a legitimate absence from a resumed quote, a missing one is a smaller exit than was funded.
    /// </remarks>
    public List<string> ExitFinishedLeafIds { get; } = [];

    public sealed record ExitQuoteCall(
        ulong FeeRateSatPerVbyte,
        string DestinationAddress,
        List<string>? LeafIds);

    public sealed record ExitBuildCall(
        ulong FeeRateSatPerVbyte,
        string DestinationAddress,
        List<string>? LeafIds,
        List<SparkExitFundingUtxo> FundingUtxos,
        int FundingSecretKeyLength,
        string? Rejection);

    /// <summary>One <see cref="CheckUnilateralExitAsync"/> call, with the whole exit it was handed.</summary>
    /// <remarks>
    /// The reconstruction, not just a count. What the SDK is handed is the plugin's own record rebuilt into the
    /// SDK's response, and "the check was called" says nothing about whether the thing it was asked to judge
    /// still had its transactions in it.
    /// </remarks>
    public sealed record ExitCheckCall(SparkExitResult Exit);

    #endregion

    public Task DisconnectAsync()
    {
        Disconnected = true;
        return Task.CompletedTask;
    }

    public void Dispose() => Disposed = true;

    /// <summary>
    /// A fresh handle onto the same wallet, as a reconnect produces.
    /// </summary>
    /// <remarks>
    /// State that belongs to the <em>wallet</em> is carried across — balances, payment history, the active
    /// stable-balance label, unclaimed deposits — because a reconnect does not change any of it. State that
    /// belongs to the <em>handle</em>, notably the recorded call lists, deliberately is not: a test asserting
    /// on calls made through a handle that has since been disposed should see them on that handle.
    /// </remarks>
    public FakeSparkSdkClient Reconnected()
    {
        var replacement = new FakeSparkSdkClient(_writeLog)
        {
            BalanceSats = BalanceSats,
            IdentityPubkey = IdentityPubkey,
            StableBalanceActiveLabel = StableBalanceActiveLabel,
            StableBalanceConfigured = StableBalanceConfigured,
            DepositAddress = DepositAddress,
            RecommendedFees = RecommendedFees,
            CrossChainConfigured = CrossChainConfigured,
            CrossChainFeeBps = CrossChainFeeBps,
            CrossChainOverpayBps = CrossChainOverpayBps,
            CrossChainMinimumSats = CrossChainMinimumSats,
            CrossChainRate = CrossChainRate,
            NullProviderQuoteIdAfterPrepares = NullProviderQuoteIdAfterPrepares,
            ConversionMinimumFromBitcoinSats = ConversionMinimumFromBitcoinSats,
            FailStableBalanceWith = FailStableBalanceWith,
            FailUserSettingsWith = FailUserSettingsWith
        };

        replacement.TokenBalances.AddRange(TokenBalances);
        replacement.UnclaimedDeposits.AddRange(UnclaimedDeposits);
        replacement.Payments.AddRange(Payments);
        foreach (var (key, value) in PaymentsById)
            replacement.PaymentsById[key] = value;

        return replacement;
    }

    /// <summary>Registers a payment so it is reachable both by id and through history queries.</summary>
    public FakeSparkSdkClient Seed(SparkPayment payment)
    {
        PaymentsById[payment.SdkPaymentId] = payment;
        Payments.Add(payment);
        return this;
    }

    private void ThrowIfConfigured()
    {
        if (FailWith is not null)
            throw FailWith;
    }

    public sealed record ReceiveCall(string Description, string? DescriptionHash, long? AmountSats, uint ExpirySecs);

    public sealed record SendCall(string Bolt11, long? AmountSats, string IdempotencyKey, TimeSpan? Timeout);

    public sealed record OnchainQuoteCall(string Address, long AmountSats, bool FeesIncluded);

    public sealed record OnchainSendCall(
        string Address,
        long AmountSats,
        SparkOnchainSpeed Speed,
        bool FeesIncluded,
        string IdempotencyKey);
}
