# Changelog

All notable changes to this plugin are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.5.1] — 2026-12-23

Fixes a phone-sleep gap in v1.5.0's stablecoin quote countdown. The v1.5.0 tag and release stay as
published; production should move to 1.5.1.

Validated before shipping:
- Local unit suite (2,044 total, 1,895 passed, 149 opt-in skips), including the Node-executed checkout
  component test with skewed wall clocks and a sleeping-phone case where `performance.now()` freezes
  while wall time advances. CI's build, store, live integration and funded regtest jobs pass; the
  local Spark stack remains the known fixture protocol-ceiling advisory.
- The 1.5.1 build was deployed to the mainnet dev host with balances unchanged, and the served
  checkout page carries the dual-clock countdown and `visibilitychange`/`pageshow` wake handlers.
- No server-side crediting or matching logic changed; the v1.5.0 mainnet Lightning and USDT
  validation still applies.

### Fixed

- **The stablecoin quote countdown no longer pauses with a sleeping phone.** `performance.now()` can
  stop advancing while a phone sleeps while wall time continues, so the countdown could resume with
  time left well past the provider's expiry. Quotes now anchor both `performance.now()` and
  `Date.now()` when they arrive and drive the countdown from whichever clock shows more elapsed time;
  a wall clock that is simply set wrong cancels out of the difference. The checkout also recomputes
  and refetches BTCPay's status on `visibilitychange` and `pageshow`, so waking the page hides the
  expired address and refetches once at the cutoff.
- **`docs/stablecoin-payments.md` now states that Greenfield returns `paymentLink` as an empty string
  (`""`), not JSON `null`, for an expired or withdrawn quote.** Integrators must test it for
  emptiness and pay only a non-empty `paymentLink`, never `destination`.

## [1.5.0] — 2026-12-23

Breez Spark SDK 0.32.0 and BTCPay Server 2.5.1, strict LUD-06 description-hash invoices for LNURL and
Lightning addresses, and a shorter safe-to-send window for USDC/USDT quote addresses. The supported
BTCPay Server range is unchanged: 2.4.1 or newer.

Validated before shipping:
- Local unit suite (2,044 total, 1,895 passed, 149 opt-in skips), the Postgres store suite (135/135)
  and the live Lightspark regtest integration suite (2/2, including a real description-hash invoice)
  pass on SDK 0.32.0. CI's build, store, live integration and funded regtest jobs pass on this tree;
  the local Spark stack remains on the known fixture protocol ceiling from 1.4.0 and is advisory.
  The checkout component's real script is also executed under Node with skewed wall clocks and a fake
  monotonic clock, pinning the countdown and one-per-cutoff status refetch behaviour.
- Locked-mode restore passes for both projects.
- The packaged 1.5.0 release candidate ran on the mainnet dev host after that host moved from BTCPay
  Server 2.4.6 / NBXplorer 2.6.21 to BTCPay Server 2.5.1 / NBXplorer 2.6.27. All three store wallets
  started and synced with their balances and identities unchanged (0 / 0 / 838 sat at deployment),
  plugin 1.5.0 loaded, and no Flint error lines were logged. SDK storage stayed at schema 48, so
  rolling back the plugin is the previous directory alone (the BTCPay Server upgrade has its own
  Postgres dump).
- Two 100-sat mainnet Lightning invoices settled end to end: one paid from another Flint store
  (sender 838 → 736 sat, receiver 0 → 100 sat, matching preimage) and one paid by an external wallet.
- A $2 USDT invoice on Ethereum settled end to end on the dev host: quote created 01:57:46Z with
  provider expiry 01:59:46Z and the new safe cutoff 01:59:16Z; the payer's transaction confirmed
  01:58:35Z (41s before the cutoff and 71s before provider expiry), the provider swept the deposit,
  Spark delivery arrived 02:02:47Z (after the quote's own life) and the invoice credited at
  02:03:18Z: `Settled`, paid 2.00 USD, payment 2.078846 USDT with 0.078846 network cost. The
  post-quote-life delivery still credited in full via the live-price path.
- A mainnet description-hash-only invoice created through Greenfield decoded with
  `h = sha256(metadata)` and no `d` tag. An old quote past its cutoff rendered `quote=null`,
  `withdrawn.reason=expired`, and an empty Greenfield `paymentLink`; a fresh quote inside the window
  was reused, and a fresh request after the cutoff minted a new one.

### Fixed

- **LNURL and Lightning-address invoices are now strictly LUD-06 conformant.** SDK 0.32 splits the
  BOLT11 description into a `Bolt11InvoiceDescription` union with a `Memo` and a `Hash` arm. When
  BTCPay sets `DescriptionHashOnly` — which its LNURL and Lightning-address endpoints always do —
  Flint now puts `sha256(metadata)` in the BOLT11 `h` tag and omits the `d` tag, instead of putting
  the plain metadata in `d` with no `h` tag. Strict wallets that reject the old shape now accept
  these invoices. The live regtest suite parses a real description-hash invoice to pin both tags.
- **USDC and USDT addresses are no longer offered after the provider's quote closes.** The provider's
  quote lasts about two minutes, and a deposit sent after it may never get an order at all — the
  production incident that left a late Ethereum USDC deposit at the deposit address. The checkout now
  targets stopping an address `OfferSafetyMargin` (30 seconds) before the provider's expiry, hides the
  old address rather than keeping it on screen, and asks the payer for a fresh quote. That margin is a
  target, not a guarantee: congestion and exchange withdrawals can still miss it. Quote reuse, the
  store's open-quote cap and the Greenfield payment link all use the same cutoff; a fresh quote inside
  the offered window is still reused, and the per-invoice quote cap is raised from 10 to 20 so routine
  page loads do not burn through it (it is still finite). The 48-hour match window and late crediting
  are unchanged: a deposit the provider does deliver late still credits its invoice once.
- **A payer who already sent is told not to pay again.** When a quote expires while a sent payment is
  still in flight, both the local-expiry and server-withdrawn messages lead with “Already sent it?
  Don't pay again — it can take a few minutes to show here,” and offer a fresh quote only to someone who
  has not sent.
- **The quote countdown no longer trusts the payer's wall clock.** The server sends the seconds
  remaining alongside `offeredUntil`; the checkout counts down from `performance.now()` and refetches
  BTCPay's status once at the cutoff, because the core websocket does not send an event for a quote
  expiring. A slow or fast browser clock can no longer keep an expired address on screen or hide a live
  one, and the absolute `offeredUntil` stays for Cake Pay/integrators. The visibility timer ticks every
  250ms and the countdown is shown to the payer.
- **Checkout text warns that a fresh quote replaces the old address and that exchange withdrawals can
  miss the window.** The old address is never shown once expired or withdrawn.
- **A conversion amount refusal now reaches the merchant in the plugin's words** instead of the
  synthesised SDK exception message.

### Changed

- **Breez Spark SDK 0.28.6 → 0.32.0.** The BOLT11 receive description is wrapped in `Memo` or `Hash`
  as above; the plugin does not expose the SDK's new bridging, Mt Pelerin or description-hash input
  surfaces beyond what BTCPay asks for. Unreachable operators and the Lightning service provider now
  surface as `NetworkException` rather than `SparkException`; Flint already treated both as an
  unknown/retryable failure rather than a definite refusal, and keeps that classification. The new
  optional `fixedSats` on the deposit claim fee cap remains unset, preserving the existing on-chain
  ceiling policy.
- **BTCPay Server submodule v2.4.7 → v2.5.1.** `BuiltAgainstBTCPayServerVersion` follows the
  submodule; `MinBTCPayServerVersion` stays at 2.4.1. The end-to-end BTCPay image pin moves to 2.5.1
  by multi-arch digest, with its paired NBXplorer at 2.6.27, so CI exercises the server version the
  plugin is compiled against. BTCPay derives `DescriptionHash` for description-hash-only invoices
  across the supported range (2.4.1 already does; 2.5.1 exposes it read-only and removes the obsolete
  constructor); Flint uses that value and falls back to hashing the full description if it is absent.
- **USDC/USDT quote lifetime constants reworked for the short window.** `StablecoinPayments.OfferedPastExpiry`
  (one hour past expiry) is replaced by `OfferSafetyMargin` (30 seconds before expiry), quote reuse
  keeps a 15-second margin before the cutoff instead of two minutes, and `MaxQuotesPerInvoice` increases
  from 10 to 20. `docs/stablecoin-payments.md` and `docs/limitations.md` now describe the offered
  window, the warning around old addresses, the unchanged late-crediting behaviour and the
  integrator rule to pay only `paymentLink`.
- **xunit.v3 4.0.3 → 4.0.4** for the test project.

## [1.4.1] — 2026-12-01

A hardening release from an external deep review of the plugin's whole surface. Every headline claim was
verified against the code before anything was acted on — two of the review's sharpest claims did not
survive that, and are not in here — and what held up is shipped below, each fix with its own regression
tests, four of them confirmed failing against the previous code before the fix was trusted. Nothing changed
for a store that is not affected by a fixed bug: no new setting, no new surface, no database migration, and
the same Breez Spark SDK 0.28.6 on the same BTCPay Server 2.4.7 build as 1.4.0.

Validated before shipping:
- The unit suite (2,038 tests, 1,889 executed) passes, as do CI's store suite (135 tests against real
  Postgres), its live regtest suite and its funded regtest suite (the last moving real money through the
  plugin on Lightspark's regtest).
- The packaged release candidate ran on the mainnet dev host, on the same BTCPay Server build. All three
  stores' wallets started and synced with their balances unchanged (736 / 0 / 0 sat, identical before and
  after, same identities), the plugin's pages were exercised by the operator on a build carrying these
  fixes, and nothing was logged above warning.
- The plugin adds no database migration, so its schema is untouched by this release and rolling back is
  the previous plugin directory alone.

### Fixed

- **The setup page's sweeping and USDC/USDT opt-ins never bound.** Both setup steps held the view model in
  a local — an extension partial must tolerate any model — and `asp-for` against a local names the field
  after the whole expression, `setup.EnableSweeping`, which the action's plain view-model parameter never
  read: a merchant who ticked auto-sweep in setup posted a field nothing saw, left with sweeping off and
  no error. The names are written out now, and a test renders the real compiled partials with the real
  tag-helper machinery to pin what a browser would post.
- **One Vue checkout component serves USDC and USDT, and a quote answer that crossed a switch between them
  was stamped with the other coin's basis.** Only the network was compared, so a USDC address rendered
  under USDT labels with USDC's amount, QR and wallet link. Every request and every coin switch now carries
  a sequence the answer must still hold, and the local quote is only shown for the coin it was asked for.
  A quote another tab withdrew no longer leaves an empty box either — the network picker comes back — and
  the "Pay in wallet" link accepts only the EIP-681 request as its href, never a provider answer that
  merely contains a colon.
- **A part-payment was charged the quote's whole network cost on top of its share of it.** A proportional
  credit is a share of the ask — the cost included in it — so recording the full fee took the cost twice
  on the shortfall: half a $10 invoice grossed 5.04 and netted 4.96, where half the due is 5.00. The fee
  is the same share of the cost now; a payment the provider measured keeps the flat fee, and a degenerate
  zero reported as the deposit no longer zeroes out a delivery the wallet really received.
- **A payer could settle an invoice in full by waiting out the quote's life.** The provider reprices a late
  deposit at the price of its arrival, so after a price fall fewer tokens still delivered the estimated
  sats — and a delivery inside the quote's slippage budget was credited as the quote honoured, whatever
  the payer had actually sent. Past the quote's life the delivery's worth at the live price decides now,
  the same judgement that has always governed short deliveries; within the life nothing changed, and an
  ordinary settlement never consults the rate provider at all. The life is judged at settlement, so an
  on-time payment is not made "late" by a dropped completion event or a retried credit.
- **A refused sweep burned a fresh deposit address every pass.** The wallet's next address was reserved
  before the pre-flight quote and the fee guard, so a store parked on a fee-above-limit refusal consumed
  one every couple of minutes — thirty an hour, past the twenty-address BIP44/84 gap limit in well under a
  day, breaking external and hardware wallet recovery discovery. The destination is peeked for the quote
  now and reserved only for a send that has passed every guard.
- **The cross-chain value guard approved the one quote it exists to catch.** A debit side of zero or less
  read as "nothing to check" and waved the sweep through; it is refused as unverifiable now, like a value
  the guard cannot express — and a route claiming more than 28 decimals, or a negative base amount, is
  refused rather than converted against a wrong scale.
- **A transient database failure could read as a durably recorded payout attempt.** The attempt store
  swallowed every save failure as if it were the one race an insert can lose, synthesised a record that
  looked durable, and the payment went out with nothing to refuse a second payout on the same invoice. Only
  the unique violation is treated as that race now; anything else propagates and the send refuses to start.
  A claim's right-to-report stamp is also written where an HTTP caller hanging up mid-request cannot lose
  it.
- **A repeat Lightning payout was answerable as paid for real by the payment of another.** The "did an
  earlier attempt already send this?" probe answers by idempotency key, which a Lightning send's opaque
  payment id does not match, so the provider's own BOLT11 deduplication could hand back the earlier payment
  and a second payout answered Ok — two payouts Completed off one payment. Under a claim, a scan by
  payment hash — the one identity a payment cannot hide — refuses the repeat before anything is sent;
  the payment an attempt makes on its own round trip under a stale claim is still reported as its own, so
  an indeterminate attempt that never sent cannot brick the invoice either.
- **A cancelled request answered as a timeout.** The deadline that bounds SDK waits reported a caller's
  cancellation as `null`/`false` plus the caller's own timeout log, so a shutdown pass kept looping over
  stores and starting SDK calls against a token already cancelled — the rethrow handlers written for it
  were dead code. Cancellation propagates now, including out of the one call site whose abandoned work
  owns a claim, and the event consumer lets teardown cancel it without an error line per drained event.
- **A controller exception cost the whole server its plugin.** BTCPay answers an unhandled exception whose
  stack touches the plugin assembly by disabling it and restarting the server — including the
  `OperationCanceledException` of a browser tab closed mid-request. A class-level filter now answers for
  every controller: a cancelled request answers nothing, everything else is logged with its full stack and
  answered with a retryable 503, and a response already half-written is ended rather than thrown over. The
  navigation partial, which renders inside the layout of every store page, no longer throws out of its
  service read.
- **An `.onion` explorer without Tor dialed clearnet.** The SOCKS-named client sets no proxy when no SOCKS
  endpoint is configured, so an onion explorer leaked its DNS query to whatever clearnet resolver answered
  and reached anything planted in the server's own hosts file — with none of the connect-time address
  filtering the direct client carries. It is refused before any client is created now, and the filter
  gained the spellings it missed: the unspecified network as a whole, the metadata service's unique-local
  IPv6 address on AWS, and its IPv4 address behind NAT64 and the obsolete IPv4-compatible form.
- **A cross-chain receive promising to land nothing was accepted.** A zero expected-received amount is
  refused at the SDK boundary like the other degenerate shapes: it slips past a fee-share check downstream
  and can credit nothing as full.


## [1.4.0] — 2026-11-16

Breez Spark SDK 0.28.4, which renames its unilateral-exit API into a *recovery* that covers both ways a
leaf comes back, and a build against BTCPay Server 2.4.7. The rename buys merchants one real thing: a leaf
the Spark operators have already moved on-chain is now recovered **cooperatively** — one transaction they
co-sign, paying its own fee out of the value it recovers — so a recovery made entirely of such leaves asks
for no Bitcoin of yours and builds straight away. A recovery that still has to walk a leaf's pre-signed tree
is unchanged in every respect that matters: it needs the same funding UTXO, the same manual broadcasts, and
the same multi-day timelocks. The supported range is unchanged: BTCPay Server 2.4.1 or newer.

Validated before shipping:
- The unit suite (1,990 tests, 1,841 executed) passes, as do CI's store suite (135 tests against real
  Postgres) and its live regtest suite, all on SDK 0.28.4 and BTCPay 2.4.7.
- **The local Spark stack did not run, and cannot on this SDK.** SDK 0.27 added four tree-node status values
  (`Consolidated`, `WatchtowerExited`, `WatchtowerExitRecovered`, `Returned`) and submits them in the status
  filters it sends the operators; the fixture's operators are pinned to an August `spark` build that answers
  `invalid transfer status: unknown tree node status: 16`, so the fixture's wallet is never funded and the
  suite fails in its own setup. Measured on one fixture: 0.26.1 passes these suites in seconds, 0.28.4 cannot
  start. The `local-regtest` job is therefore advisory from this release, with the reason in the workflow
  and in [CI, releases & upstream updates](docs/ci-and-releases.md); it goes green by itself when the
  fixture ships current operators.
- The packaged release candidate ran on the mainnet `btcpay-dev` host, on BTCPay 2.4.6. All three stores'
  wallets started and synced with their balances unchanged (679 / 0 / 0 sat, identical before and after), a
  Spark BOLT11 invoice was minted afterwards, and nothing was logged above warning.
- The plugin adds no database migration, so its schema is untouched by this release.

**Rolling back is not free, and it is not the plugin's schema that costs.** On first start SDK 0.28.4
migrated each store's own local storage (its SQLite `storage.sql`) from schema 44 to 48, adding six tables.
A 1.3.1 build reads the earlier schema, so downgrading needs those files restored — a copy of each is kept
beside the host's pre-upgrade state — as well as the previous plugin directory. Without that, roll back by
re-entering the store's recovery phrase into a fresh install rather than by swapping the binary back.

### Added

- **Cooperative recovery, for leaves the operators have already taken on-chain.** SDK 0.28's `RecoverFunds`
  picks each leaf's route from what it finds on-chain: a leaf still in Spark is walked out through its
  pre-signed tree, and a leaf the operators already moved on-chain is paid out by a single transaction they
  co-sign. The exit page builds both, labels each transaction with its kind, and gives the right broadcast
  instruction for each — the cooperative ones go out alone, through any node, as soon as they are ready,
  because they pay their own fee and wait for nothing. Every leaf is labelled with the method the SDK will
  use, so the quote explains why it does or does not ask for funding.
- **A recovery that needs no funding says so, instead of asking for zero sats.** When every selected leaf is
  cooperative the SDK reports no funding requirement at all; the page now says "None — nothing needs
  funding", keeps the build button, and the build goes straight through with no funding output, no signing
  key and no explorer lookup. That last part is not cosmetic: a store with no esplora API configured can
  recover these leaves, where before the build would have refused for want of an explorer it did not need.
- **A quote now says which leaves it looked at and left out, and why.** SDK 0.28 reports the skipped set
  with a reason per leaf, several of them actionable — "recovering it would cost more than it is worth at
  this fee rate" is answered by a lower rate, "the operators could not be reached to locate its funds" by
  trying again — where before a shorter list than expected had no explanation at all. The reasons appear in
  the answer to the press that quoted them, and in the log.
- **A cooperative leaf the operators refuse is shown beside the set, not swallowed.** A build co-signs
  cooperative leaves one at a time and does not fail when one is refused: the SDK builds the rest and lists
  the refusals. The page now carries that list, with the SDK's reason and the fee rate a replacement would
  need, and says plainly that the transactions below it are a complete recovery of everything else and that
  the refused leaf needs an attempt of its own. It is stored with the transaction set, so it survives a
  reload days later rather than existing only in the message from one press.

### Changed

- **Breez Spark SDK 0.26.1 → 0.28.4.** The unilateral-exit calls became the recovery calls, the response
  grew the cooperative half described above, and the leaves a selection covers are now reported whether
  recovered or skipped. Three smaller renames came with it, none of which change behaviour here: a BOLT11
  receive can carry a preimage (the plugin still lets the service provider hold it, as before, so its
  invoices are not hold invoices), the deposit claim fee cap is a wrapper around an on-chain part plus an
  optional share of the amount (the plugin sets the on-chain part and leaves the share unset, which is the
  shape its own ceiling has always had), and a deposit claim that exceeds the cap no longer reports the rate
  it would have needed — only the fee in sats, which is the figure the operator acts on.
- **This release can only talk to Spark operators that speak the 0.27 protocol.** The four tree-node status
  values that arrived in 0.27 are sent in the SDK's status filters, and an older operator rejects them
  outright, so a wallet on such a network fails every sync rather than degrading. Lightspark's operators —
  what a store uses unless it has been pointed at a private network — are current, and the mainnet test host
  synced normally; a self-hosted Spark deployment on August-era operators would need to be upgraded before
  this plugin version can serve it.
- **Recovery selection is `All`, deliberately.** The SDK now offers "only the leaves that already left the
  balance" and "every leaf worth recovering". An emergency exit of a live balance is the second, so an
  automatic selection asks for it by name; picking the narrower one would quietly report "nothing worth
  recovering" for exactly the funds this feature exists to rescue. A resumed exit still pins its leaf ids
  with `Specific`, unchanged.
- **BTCPay Server submodule v2.4.6 → v2.4.7.** The declared support floor stays at 2.4.1 — raising it is a
  support decision and lowering it an engineering claim, and a build against a newer server is neither. The
  end-to-end BTCPay image moved with it, by multi-arch digest, so CI exercises the same server version the
  plugin is compiled against rather than one behind it.
- **SSH.NET 2026.0.0 → 2026.0.1**, the transitive-vulnerability pin, and **xunit.v3 4.0.2 → 4.0.3** for the
  test project. CI's own actions moved to `actions/setup-dotnet` 6.1.0, `docker/login-action` 4.8.0 and
  `docker/bake-action` 7.5.0.

### Fixed

- **Completing an exit no longer assumes there is a sweep.** Completion asks whether every transaction in the
  set is in a block; a set recovered entirely cooperatively has no sweep, so the old wording and the old
  confirmation rule described a transaction that would never exist.

## [1.3.1] — 2026-10-14

Two fixes to USDC/USDT payments from the 1.3.1 security review, Breez Spark SDK 0.26.1, and a README without its
"still in development" warning.

Validated before shipping:
- The unit suite (1,982 tests) passes, and so do CI's store, live regtest, funded regtest and local Spark stack
  suites on SDK 0.26.1.
- The packaged release candidate ran on both mainnet test hosts. Every wallet started and synced with its balance
  unchanged, including a USDB Stable Balance, with no errors logged and no warnings beyond the SDK's usual one at
  shutdown. Invoices got Spark
  BOLT11 and LNURL prompts and rendered checkout, and a $20 invoice listed the USDC and USDT networks. A live USDC
  quote on Base recorded the running wallet's tag, rendered at checkout, and stayed payable through checkout and
  the Greenfield payment link, including across a server restart.

This release adds no database migration, and SDK 0.26.1 adds no storage migration over 0.26.0, so it can be rolled
back to 1.3.0 or 1.2.x. A rollback brings both defects below back.

### Security

- **An under-paid USDC/USDT deposit could settle its invoice in full.** When the provider does not report how much
  was deposited, the plugin judges the payment by what reached the wallet. A bitcoin delivery up to 10% short of the
  quote's estimate was read as a price move and credited as the full ask, so a payer could send up to a tenth less
  and settle the invoice. A delivery more than the quote's 1% slippage short is now valued at the store's own live
  BTC rate (the mid-market rate, so the store's spread setting doesn't count against the payer). If it is worth the
  quote's due (within 2%), it was a late deposit the provider repriced and is credited in full; if it is worth less,
  it is credited in proportion. With no live rate, the credit waits for one and is retried each reconciliation pass
  for up to a day. After that it is credited in proportion to the quote's estimate, so a late payer the price moved
  against reads as part-paid for the merchant to settle, never a short payer as paid. A repriced deposit now credits in full however far the price moved, where before a move of
  more than 10% left it part-paid. Deposits the provider measures are credited as measured, as before.
- **A quote from a replaced wallet stayed payable at checkout.** Replacing a store's recovery phrase stopped the
  plugin reusing the old wallet's quotes, but the checkout, its status poll and the Greenfield payment link went on
  offering a quote already on show, for up to an hour. A payer could then send money to the old wallet, whose
  phrase may have been replaced because someone else holds it. A shown quote now records which wallet it pays, and
  any quote that does not pay the wallet the store runs now is withdrawn: the checkout says the address is no
  longer offered and sends the payer for a fresh one. That includes quotes shown before this release, once, at the
  upgrade, and every quote while the store's wallet is stopped or restarting. The same wallet's quotes come back
  once it is running again. A payment already sent to an old quote still goes to the old wallet (see
  [Known limitations](docs/limitations.md)).

### Changed

- **Breez Spark SDK 0.26.1**, up from 0.26.0. Upstream, this release only makes the native library smaller: it
  is now built with link-time optimisation and with a bundled SQLite that leaves out extensions the SDK never
  used. The C# bindings are unchanged, and the release package is about 4.5 MB (10%) smaller. The SDK now
  parses its log filter with its own parser instead of `tracing`'s `EnvFilter`. Flint passes a bare `info`,
  which both read the same way.
- **The README no longer opens with a warning** that Flint is still in development and thinly proven in
  production. The [trust model](docs/trust-model.md), [known limitations](docs/limitations.md) and the advice
  to start with amounts you can afford to lose are unchanged.

### Documentation

- [Accepting USDC and USDT](docs/stablecoin-payments.md) says how a payment is credited when the provider does not
  report the deposit, and [Known limitations](docs/limitations.md) what replacing a phrase still strands.

### Maintenance

- The weekly Breez SDK bump workflow now regenerates `packages.lock.json`. The 0.26.1 bump PR failed CI's
  locked-mode restore without it.
- Test and CI dependencies: xunit.v3 4.0.2 and actions/upload-artifact 7.0.2.

## [1.3.0] — 2026-10-06

Two reports on BTCPay's **Reporting** page, and a build against BTCPay Server 2.4.5. Merchants get their
sweeps and their USDC/USDT conversions in the place they already filter, chart and export CSV. On BTCPay 2.4.5
the same reports are also readable over Greenfield. The supported range is unchanged: BTCPay 2.4.1 or newer.

Validated before shipping:
- The unit suite (1,971 tests) passes.
- The released 1.2.1 build ran unchanged on a mainnet test host upgraded to BTCPay 2.4.5. It loaded, created
  invoices with all six payment methods, minted LNURL invoices and rendered checkout.
- This release's code ran on the same host. Both reports were listed on every store, and the stablecoin report
  returned the host's real USDC payments.

This release adds no database migration and keeps Breez Spark SDK 0.26, so it can be rolled back to 1.2.1.

### Added

- **Flint Sweeps report.** Lists every sweep that moved money or may have (unresolved, sent, confirmed or
  failed, in the sweep history's own words), with:
  - what left the wallet;
  - the fee;
  - what arrived: bitcoin for a sweep to an address, and for a sweep to a stablecoin on another chain, the
    delivered (or still estimated) amount;
  - the destination and its transaction, linked to the block explorer for a sweep to a bitcoin address.

  Refusals are left out: a store under its fee ceiling records one every pass, and the sweep page already
  shows them.
- **Flint Stablecoin Payments report** (mainnet). Lists every USDC and USDT payment with:
  - the payer's network and transaction;
  - the coin paid;
  - what reached the wallet (bitcoin or USDB);
  - the invoice-currency value.

  BTCPay's own Payments report shows none of the conversion. It reads BTCPay's invoices rather than the
  plugin's quote records, which are deleted a month after crediting, so it covers every payment ever taken.
- On BTCPay 2.4.5 and later, both reports are available over Greenfield through `POST
  /api/v1/stores/{storeId}/reports`, for example with `{"search": "view:Flint Sweeps,daterange:last30d,timezone:UTC"}`.

### Changed

- **Built against BTCPay Server 2.4.5**, up from 2.4.4. The support floor stays at 2.4.1. On a 2.4.5 host:
  - Invoices are created a little faster. Core no longer asks the Lightning client for node details on every
    invoice, a question Flint, being nodeless, always declined.
  - A store owner who is not a server admin can no longer paste a `type=flint` connection string into core's
    own Lightning setup page or Greenfield's payment-method `PUT`. Core 2.4.5 now reserves strings without
    `server=` for admins. Flint's setup and repair write the configuration themselves, so nothing a merchant
    does through Flint changes.

### Documentation

- [Trust model](docs/trust-model.md) describes the barrier BTCPay 2.4.5 adds in front of the plugin's
  cross-store protections, and why those protections stay.
- [Sweeping](docs/sweeping.md) and [Accepting USDC and USDT](docs/stablecoin-payments.md) point at the new
  reports.

## [1.2.1] — 2026-09-28

The unilateral exit stops being an experiment behind a server switch and becomes a supported feature on every
server. Nothing about what it is changes — it is still a manual last resort that the plugin never broadcasts —
but every store can now reach it, and the machinery that makes it work when Spark's operators are gone (the
automatic exit-state backup and its import) now runs on every host, not only on those that opted in.

### Changed

- **The unilateral exit is available on every server, without an environment variable.**
  `FLINT_EXPERIMENTAL_UNILATERAL_EXIT` is no longer read: setting it does nothing, and it can be removed from
  BTCPay's environment. The exit page is linked from every store's Advanced page, and quoting and building are
  still refused until someone with store-settings rights has read and accepted what an exit costs. On a host
  that never set the variable, this newly means:
  - **Automatic exit-state backups are written for every running store**, under
    `<DataDir>/Plugins/Flint/exit-state/<storeId>.txt`, owner-only: once after each wallet start, when money
    moves or the SDK reports its exit data changed (debounced to two minutes), and at least hourly, rewritten
    only when the content changed. A file can run to several megabytes. It discloses the wallet's balance, how
    it is split and its history, and a copy on the server's own disk does not survive that disk — download it
    from the Advanced page and keep it off the server, encrypted. A wallet that starts with empty storage
    imports its stored backup back, and a pasted backup is imported at once or queued until it can be.
  - **Flint's own sweeps pause while a store has an exit quoted or built**, refused with `ExitInProgress` in
    the sweep history until the exit is completed or abandoned. Every sweep and preview makes one indexed
    lookup for this; if the lookup fails the sweep is refused and retried rather than run blind.
  - **The block explorer (mempool.space by default on mainnet) is contacted only from the exit page, and only
    once the disclosure has been accepted**: for a suggested fee rate while the quote form is shown, for the
    funding address's balance each time the page is opened while an exit awaits funding, and for its outputs
    when an exit is built. Opening the page only to read the disclosure contacts no explorer — in 1.2.0 it
    fetched a fee rate even then — and neither do quoting, checking progress, the Advanced page, the backups or
    any background task. The last two lookups disclose the funding address; a server administrator can point
    the page at an own esplora instance instead.

  Every limit the exit carried is unchanged: the plugin never broadcasts; packages go out by hand through
  Bitcoin Core 29 or later; the fees come from an on-chain output the operator funds first; settlement waits
  on multi-day CSV timelocks, with about eight hours after each step becomes ready before Spark's watchtowers
  can broadcast their own version at the leaf's expense; and only leaves whose exit data was collected while
  the operators were reachable, or restored from a backup, can be exited. See
  [Known limitations](docs/limitations.md) and [Trust model](docs/trust-model.md).

## [1.2.0] — 2026-09-28

The first feature release since 1.0. Customers can pay in **USDC or USDT** from eight networks while the store
receives and keeps bitcoin; the Breez Spark SDK moves from 0.23 to 0.26; and an **experimental unilateral exit**,
absent unless the server sets `FLINT_EXPERIMENTAL_UNILATERAL_EXIT`, gives an operator a way to take a store's
balance on chain without Spark's operators. **Read "Upgrading" first: this release cannot be rolled back to
1.1.0.** Validated before shipping: the unit suite (1,797 tests) and the Postgres store contract (128 tests)
green, the funded, live-regtest and local Spark stack suites green in CI, and a mainnet test host running this
build on BTCPay Server 2.4.4 with every store's balance unchanged across each deploy and two real USDC payments
settled on their invoices — one of them paid with a rounded amount.

### Upgrading — read before installing

- **This release cannot be rolled back to 1.1.0 or earlier.** Breez Spark SDK 0.26 migrates every wallet's
  local storage forward (four new storage migrations), and the SDK inside 1.1.0 refuses storage that is ahead
  of it: after such a downgrade every store's wallet fails to start with `DatabaseTooFarAhead` and Lightning
  is unavailable server-wide until this version or newer is installed again. Funds are not affected — they
  are on Spark, and reinstalling this version brings every wallet back. This was seen on a test host, not
  predicted: an automatic job reinstalled 1.1.0 over a 0.26 build and every store stayed down for three days.
  If you want a real rollback path, snapshot `<DataDir>/Plugins/Flint` (the per-store SDK storage) before
  upgrading; putting back an older plugin without that snapshot does not work.
- **Disabling the plugin now affects more than Lightning on open invoices.** An invoice created while USDC and
  USDT were switched on carries those two payment methods, and BTCPay cannot render the checkout of an invoice
  whose payment method has no handler — so while Flint is disabled, removed or rolled back, those invoices'
  checkout pages fail entirely, Lightning included, until it is back. BTCPay disables a plugin on its own after
  an unhandled error, so this is worth knowing even if you never disable it by hand.

### Security

- **A header credential on any line but the last is now redacted.** The scrubber's
  `Authorization`/`Bearer`/`Cookie`/`Set-Cookie` pattern ends in `$` without `Multiline`, which means the end
  of the text, so it only ever matched on the last line: `authorization: Bearer …` followed by any other line —
  even a second trailing newline — reached the operator's log, and any merchant-facing error relaying such
  text, token and all. A new pass, run last, redacts from the name to the end of whichever line it is on, so
  the lines around it survive; a line that ends in one of those names carries on into the next line,
  deliberately, because a folded header puts the value there (`authorization: Bearer`, then the token indented
  below it). It is appended rather than folded into the existing pattern because every pass after that one
  works on what it leaves: redacting whole lines there let 328 of a million random inputs through with a
  secret the old pipeline caught. Appended, it can only hide more — over the same million inputs it never
  showed a secret the old pipeline hid, and text without a line feed scrubs exactly as before. Found while
  fixing the timeout flake below.

### Added

- **Accept USDC and USDT at checkout, received as bitcoin.** One switch on the Flint page (or optional step 3 of
  setup) adds USDC and USDT beside Lightning on every new invoice. The customer picks the coin and the network they
  hold it on — Ethereum, Solana, Tron, Base, Arbitrum, Polygon, BNB Chain or Avalanche, wherever the provider serves
  that coin — and sends it to the quote's deposit address; the provider converts it on the way in, so **the store's
  Spark wallet receives and keeps bitcoin and never holds the stablecoin** (or USDB, for a store holding its balance
  in dollars through Stable Balance). The network's cost is shown as the invoice's network cost and paid by the
  customer, so an exactly paid invoice settles exactly. Each network is shown with its icon — on its button, in the
  middle of the QR code and on the address line — as the payer's check that they are on the right network; only
  networks the plugin has an icon for are offered. Mainnet only; built on Breez Spark SDK 0.26's cross-chain
  receive through Orchestra. Payments are matched to invoices by the figures the provider fixed for each quote,
  and no two open quotes on a network are allowed to share them — so a payer or exchange rounding the amount still
  credits the right invoice, and anything that cannot be told apart is left for a person rather than guessed. On EVM
  networks the QR code is a token-transfer (EIP-681) link, so a scanning wallet fills in the amount, but clicking it
  copies only the bare deposit address — the link names the token contract first, and pasted where only an address
  is read, the contract would become the recipient. After a partial payment
  the checkout stops offering the old address and asks for a new one for the rest. Payments are credited exactly
  once through the same reconciliation discipline as Lightning, and money that reaches the wallet but lands on no
  invoice is listed on the store's Flint page. The plugin's default USDC/USDT rate rules cover exact pairs only,
  so they never reprice another store's `BTC_USDT`. See
  [Accepting USDC and USDT](docs/stablecoin-payments.md), and the new provider in the
  [trust model](docs/trust-model.md).
- **`GET`/`PUT /api/v1/stores/{storeId}/spark/stablecoins`**, the same switch through the Greenfield API.
- **Experimental: a unilateral exit, behind `FLINT_EXPERIMENTAL_UNILATERAL_EXIT`.** With the environment
  variable set to `1`, the Advanced page gains a way to take a store's balance on chain *without* Spark's
  operators — the recovery path for operators that refuse or are gone. It is built on the SDK's exit API: an
  exit is quoted and built from data the SDK holds locally, so it works without the operators, but only for
  leaves whose data was collected while they were still reachable (which is what the exit-state backup below
  is for). The plugin quotes, funds and signs; it **never broadcasts** — the operator pushes every
  transaction by hand through a node with package relay. Fees are paid from a separate on-chain output the
  operator funds, on an address derived from the store's seed at `m/84'/{coin}'/4607060'/0/{index}` (a
  hardened account no wallet uses, so it cannot collide with BTCPay's own hot wallet). Funding discovery and
  the default fee rate come from a block explorer (mempool.space on mainnet unless a server administrator sets
  another), which learns the funding address. While an exit is in progress Flint refuses its own sweeps for that
  store (`ExitInProgress` in the sweep history), and a build refuses rather than silently shrinking when the
  leaves it was quoted for have moved. Packages need Bitcoin Core 29 or later. With the variable unset nothing of this runs, and every exit route answers 404. See
  [Known limitations](docs/limitations.md).
- **An exit-state backup, on the Advanced page** (with the exit enabled). The SDK can now export the wallet's unilateral-exit data
  and import it back, and an exit built from an exported copy is the only kind that survives the loss of the
  wallet's own storage while the operators are gone. Flint keeps an automatic copy per store, refreshed when the
  SDK reports the wallet's exit data changed, and the page downloads it. A pasted or uploaded backup (several
  megabytes is normal) is imported into the running wallet at once, with the result shown; one that has not
  imported yet waits in its own slot, is retried at every start, and is never overwritten by the automatic copy.
  The automatic copy is imported back only when a wallet starts with empty storage, since importing an
  out-of-date one makes spent leaves look spendable until the next sync. Backups are set aside, not deleted, when
  a store is removed or moves to a new phrase. The blob is sensitive — it discloses the balance, how it is split
  and the history — so it is never logged or rendered on the page.
- **A "Check progress" control on the exit page.** Asks the chain how far a built exit has got and refreshes
  every transaction's status. It reports whether the set is on track, finished (with a pointer to marking it
  completed), or can no longer finish — in which case it says plainly that the money is not lost and that the
  fix is to build again from the same leaves. It broadcasts and signs nothing; it needs the store's wallet
  running, and the page shows when statuses were last read. Marking an exit completed follows Spark's own "done"
  verdict, unless the operator explicitly confirms the sweep themselves. Building again hands Spark the funding
  earlier builds committed (so a retry never needs a second full funding) and may raise the fee rate, which is
  how a stalled exit is sped up.
- **A "send these now" list above the transaction table**, naming exactly which transactions can be
  broadcast at this moment and the command to run for each, so an operator opening the page a day later does
  not have to read the whole set to find the actionable row.

- **The exit page now warns that leaving a step unbroadcast costs money.** About 50 blocks (~8 hours) after
  a step becomes valid, Spark's watchtowers can broadcast their own version of that step; its fee is taken
  out of the leaf rather than paid by the funding UTXO, so a step left unsent for more than those ~8 hours pays part of
  its own cost out of the money being recovered. Each transaction row still reports its CSV timelock, but the
  page now also reports readiness directly — "broadcast it now", "valid from block N", or "confirmed" — and
  tells the operator that following the Status column is what matters, since broadcasting an already-sent
  transaction is harmless.

### Changed

- **Breez Spark SDK 0.26.0**, up from 0.23.0 (0.24.x were tag-only; this supersedes the automated
  0.25.0 bump). The API changes the plugin meets are absorbed at the SDK seam: a manual deposit
  claim now reports one of three outcomes — settled, submitted (settles asynchronously) or deferred,
  which is reported as a failure with its reason — the network-status probe takes a request, and a
  cross-chain route describes its Spark side as accepted assets carrying amount limits. The new
  `PaymentMetadataUpdated` event is consumed rather than dropped.
- **An on-chain deposit can be credited before its third confirmation.** SDK 0.26 unifies early and
  mature claiming under the one claim ceiling the plugin already configures: when the service
  provider's spread for crediting a deposit early fits that ceiling, the SDK takes it. It never costs
  more than an ordinary claim would be allowed to. A deposit credited early stays in the SDK's
  unclaimed list until the provider spends its output; the plugin no longer shows it as unclaimed,
  so it cannot read as stuck and invite a second claim.
- **A wallet whose storage a newer plugin already migrated is reported as that.** The start failure used to say
  the store's configuration needed correcting; it now says the wallet's storage was written by a newer version,
  that installing that version or newer fixes it, and that the funds are not affected.

### Fixed

- **A busy server no longer swaps a merchant's error for "could not be shown safely", or drops SDK log
  lines.** Every pattern the scrubber runs over merchant-facing error text and forwarded SDK log lines
  carried a 50 ms match timeout, and .NET measures that in elapsed time rather than work: a thread
  descheduled or paused for a garbage collection in the middle of a microsecond match timed out anyway, and
  the fail-closed catch replaced the whole text with its fallback — about one call in two hundred thousand
  with six runnable threads per core, never without contention. The patterns are now bounded by their
  engine instead of a clock. Four are linear on the backtracking engine as written and simply lost the
  timeout; the `Authorization`/`Cookie` pattern, quadratic on that engine for multi-line text (which is why
  its timeout was doing real work), runs on `NonBacktracking`, checked match for match against the old
  engine over some sixteen million inputs. That engine is not used everywhere because on .NET 10 it returns
  a late match for the name-and-value pattern, which would leave the start of a secret in place. Redaction
  is otherwise unchanged — a million random lines scrubbed identically before and after — and still fails
  closed on anything unexpected; a line built to backtrack quadratically is now scrubbed instead of dropped.
  The unit test that flaked on this is backed by a new contention test that failed ten runs out of ten
  before the change.

## [1.1.0] — 2026-09-07

A compatibility and CI-hardening release. No plugin source changed between 1.0.4 and this: the
compiled assembly is the same code, rebuilt against BTCPay Server 2.4.4, and everything else
lives in the automation that keeps the plugin watching upstream for the right changes.

### Changed

- **The plugin is built against BTCPay Server 2.4.4**, up from 2.4.2. Upstream tagged v2.4.3
  hours before v2.4.4, and the bump to it was superseded the same day, so nothing shipped against
  2.4.3. This is the release the plugin is compiled and tested against, not a new requirement: the
  declared support floor is unchanged at 2.4.1, so every host that can run 1.0.4 can run this.
  Validated before shipping: both committed `packages.lock.json` regenerated against the new graph
  and proven by a locked-mode restore, a clean Release build, the unit suite green (1228 tests,
  including the view-component compatibility guard) and the Postgres store contract green (102
  tests on CI's digest-pinned postgres:17-alpine).
- **The btcpayserver bump automation can no longer fail its own PRs.** Until now the bump step
  edited the submodule but never the committed `packages.lock.json` files, so every bump PR failed
  CI at Restore (locked mode) with `NU1004` — the v2.4.3 bump died exactly that way, hours before
  this shipped. The bump step now restores against the new graph, re-verifies the locks under
  locked mode as CI does, and commits them with the bump.
- **Tag-only Breez SDK bumps can no longer get past the release gate.** Bump PRs for the Spark SDK
  ship only from `.github/workflows/breez-sdk-update.yml`, which proposes a version only when
  upstream has a *published GitHub Release* for it — but that policy rested on Dependabot's ignore,
  which held while the pin was a plain version and silently stopped working once the pin became an
  exact-version bracket: Dependabot proposed tag-only 0.24.1 (PR #65) the morning after the pin
  format changed, and the leak was closed by hand. The ignore is hardened with a wildcard version
  pattern, and a new `breez-dependabot-guard` workflow closes (and branch-deletes) any Dependabot
  PR that names `Breez.Sdk.Spark` before a human sees it; human-made PRs, including the deliberate
  hand-applied tag-only bumps, are untouched. The release gate is now enforced, not assumed.

## [1.0.4] — 2026-09-02

### Security

- **A store owner can no longer read another store's connection string through the setup page's
  extension points.** The two Spark setup-tab partials resolved everything from the form-bound
  `Model.StoreId`, and BTCPay's Lightning-setup POST never overwrites the view model's store id — so
  a user holding `canmodifystoresettings` on store A could make the page re-render with store B's
  `type=flint;store-id=…;key=…` bearer spend credential embedded in it (the attacker reaches the
  partial on every validation-failure re-render, and there are six). Both partials now resolve the
  store the request was authorised for (`HttpContext.GetStoreDataOrNull()`, populated by core's
  authorisation on GET and POST alike) and render nothing when there is none or it disagrees; the
  connection-string lookup takes only the authorised id and documents that as a caller contract.
  Regression tests render the actual compiled partials for all three cases (and the tests were
  shown to fail when the guard is bypassed). Verified end to end against a live BTCPay v2.4.2 host:
  the forged re-render shows nothing, the owner's own view is unchanged. Core-side companion:
  [btcpayserver#7544](https://github.com/btcpayserver/btcpayserver/issues/7544).
- **A Spark SDK connect that throws rather than hangs no longer leaves the store's wallet locked
  out of its own storage.** `StartInstanceAsync` handed the `FileShare.None` storage lock over only
  on its timeout and success paths; a throw (bad Breez API key, corrupt SQLite store, unsupported
  target, listener setup failing) escaped both and every later reconfigure of that store failed with
  the misleading "Another process is already using this store's storage" refusal until a server
  restart. The region now releases the lock — and any SDK client it connected but never adopted —
  on every exit; a factory test proves the second save for the same store is not refused. The
  SDK's abandoned event channel is completed along the same path.
- **The funded-regtest CI artifacts can no longer publish the one thing the suite exists to catch.**
  `forwarded.log` was written before any gate and `preimage-audit.md` printed every 64-hex run
  verbatim into a 14-day downloadable artifact even when `sdk.log` was withheld for carrying the
  seed, a payment preimage or the provider session token. The same withholding gate now covers the
  scrubbed stream, preimages print one-way fingerprints everywhere (including the assertion the
  suite makes into the public job log), occurrence counts and classifications survive, and a
  `<file>.WITHHELD.txt` marker names what was withheld and why.
- **The dependency graph is pinned and hash-verified at restore.** Committed `packages.lock.json`
  for the plugin and test projects (covering the ~200 MB native payload by content hash), an exact
  `[0.23.0]` pin for `Breez.Sdk.Spark` on the comment that always claimed it, a root
  `NuGet.config` restricted to api.nuget.org with `packageSourceMapping` pinning every package id
  to that source, locked-mode restores that fail the build on any graph drift, and the release
  packaging no longer restores from a prefix-matched NuGet cache. The Breez update automation
  (check script and bump workflow) survives the bracketed pin and preserves it when bumping.
- **SDK exception text shown to merchants is scrubbed at the single choke point.** `SparkErrors.
  Describe` relays Breez error payloads (with their `@v1=` prefix stripped) into banners, Greenfield
  4xx bodies, sweep errors and claim outcomes; its output now passes through the log scrubber, so a
  secret-shaped payload in an SDK exception cannot reach a merchant's screen, the API or the
  database verbatim. The fail-closed replacement text is merchant-phrased rather than a redaction
  marker.
- **Rejected imports no longer land in any cache.** `SparkController` sets `ResponseCache(NoStore)`
  at class level: a rejected seed-import re-render carries the submitted recovery phrase back to the
  merchant, and nothing set cache headers before.

### Changed

- **The shipped native payload set drops win-x86.** The Breez SDK's 32-bit Windows library (~15 MB,
  15% of the pre-prune payload) is deleted at packaging and the packaged RID set is asserted to be
  exactly `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64` and `win-x64` — no BTCPay host loads
  32-bit plugins. This is a support change: instances pinned to a 32-bit runtime were already
  unable to run any of the plugin's IL, and the 64-bit payloads were and are unchanged.
- **The cross-store configuration sweep runs at startup plus every half hour, and classifies each
  store from the store rows it already loaded.** The backstop rode the reconciliation's one-minute
  cadence and, per store, re-fetched the store by id to then parse the same two JSONB columns it had
  just materialised and thrown away — 1+N round trips and 2N parses per pass over every store on
  the server, to find a condition save-time validation refuses on every HTTP path. It now runs from
  one loaded store table, on a 30-minute schedule whose launcher-fired first pass is the startup
  sweep. Remediation semantics (clearing the cross-store config and rotating the victim's payment
  key) are unchanged.

### Performance

- **The settleable-invoice walk now seeks a partial covering index instead of walking a store's
  whole invoice history.** `ListForReconciliationAsync` ordered by creation, so a store's abandoned
  checkouts — unpaid and never pruned — sat permanently at the front of every pass: on a seeded
  500k-row history the planner walked and discarded 491k rows per pass (~62 ms, ~9.5k buffers). The
  walk now orders by expiry over `IX_InvoiceRecords_StoreId_ExpiresAt_Settleable`
  (`(StoreId, ExpiresAt)`, partial on non-paid invoices), turns the same query into an indexed range
  seek at both the 500-row and 500k-row shapes, and keeps keyset resume, per-pass caps and the
  settleability of recently-expired invoices exactly as they were. A Postgres contract test pins the
  planner's use of the index.
- **The payment-hash prompt recording stops writing for stores that do not use Flint, and its table
  retains rows for 14 days.** The indexer previously subscribed to every BTCPay Lightning prompt
  mint (the LNURL path writes one per payer request) and nothing ever deleted: its rows are only
  read within the credit walk's 7-day retry horizon plus 7-day reporting grace. Recording is now
  gated on any Flint store being provisioned (re-read live per event, so provisioning re-arms it
  without a restart), and an hourly task deletes rows past the walk's own listing floor via a single
  indexed `ExecuteDeleteAsync` — see `docs/limitations.md` for the window and its one stated edge.

### Fixed

- **A platform-refused storage claim no longer tells the merchant where the storage is.** The
  lock-refusal path for `UnauthorizedAccessException` echoed the exception message (an absolute
  path) to `canviewstoresettings` users; it now returns the same fixed merchant wording the
  permission failure already used, and the OS detail goes to the operator log as a structured field.
- **The cross-chain catalog client no longer follows redirects**, so a moved or hijacked catalog
  source surfaces as a fetch failure (treated as "no routes this round") rather than being silently
  trusted wherever it pointed.
- **The strip script's docker fallback now actually strips the Mach-O payloads it handles.** The
  fallback installed llvm but copied the file and verified the untouched copy, printing a false
  "already stripped" no-op; the `llvm-strip -x` step now sits between the copy and the signature
  verification, and the fallback was exercised end to end (page-hash verification and dlopen probe
  on arm64 macOS).
- **`plugin-register.sh` writes valid dev settings for any path.** The JSON was printf-interpolated
  into the file (broken by quotes/backslashes, silently truncated if jq was missing); it is now
  emitted with `jq -n --arg` behind an availability guard, and `docs/building.md` lists jq as a
  prerequisite.
- **The Postgres test harness truncates all four plugin tables**, including `InvoicePaymentHashes`
  (rows previously leaked across tests and could mask a credit-gateway fallback regression).

### Documentation

- `docs/trust-model.md` enforces the three-layer enumeration (save-time refusal, render-time
  authorised-store match, periodic sweep) and states the sweep's cadence.
- `docs/testing.md`'s artifact table states the withholding conditions for both artifact files and
  the fingerprinting behaviour.
- `docs/limitations.md` documents the 14-day payment-hash retention window and the one edge a
  payment minted near the window's floor can still meet.
- `docs/ci-and-releases.md` documents the shipped RID set and the packaging prune step.


## [1.0.3] — 2026-08-28

### Changed

- **The osx native payload is now stripped from CI builds too, and the strip runs in a pinned
  container.** The 1.0.2 strip covered the linux `.so` files; the osx dylibs shipped as-is from the
  linux runner because "GNU/LLVM strip cannot rewrite Mach-O" — the LLVM half of that claim was
  wrong. `llvm-strip` rewrites Mach-O fine, and for these payloads the rewrite preserves the code
  signature: the stripped arm64 dylib passes `codesign -v --strict` and `dlopen`s on a real arm64
  macOS, verified on both the runner's llvm-18 and a current brew llvm. Because that validity is an
  observed property rather than a contract, the script now reads each dylib's CodeDirectory before
  stripping (only unsigned and ad-hoc/linker-signed payloads are rewritten; a Developer ID-signed
  one is skipped, as the macOS path already did) and re-verifies every page hash after stripping,
  discarding the result if any hash fails — a fat artifact is a size regression, an invalid
  signature is a broken plugin. Net effect: the packed `.btcpay` drops from ~51.7 MB to ~31 MB.
  The strip step itself moved off the mutable runner image and into the digest-pinned
  `ubuntu:24.04` container (apt-verified llvm-18), so the toolchain that rewrites the attested
  bytes is pinned like everything else on the release path.
- **The strip script no longer risks leaving probe or backup files inside the packaged artifact.**
  The ELF probe (and the new Mach-O copies) are created outside the build output directory; a
  leaked 60 MB probe file previously could have been zipped into the `.btcpay` by a crash at the
  wrong moment.

### Fixed

- **`SSH.NET` is pinned to 2026.0.0**, clearing NU1903 (CVE-2026-48798, GHSA-q939-rpr3-3284, high:
  `ScpClient` recursive download could write outside the target directory on a malicious server).
  The pin forces the resolved dependency graph to the fixed version while `ExcludeAssets` keeps
  SSH.NET and its BouncyCastle dependency out of the plugin's build output — the plugin never
  calls SSH.NET, so nothing about the shipped artifact changes. Drop the pin once the pinned
  btcpayserver submodule carries a fixed SSH.NET on its own.
- **All GitHub Actions are pinned by commit SHA** (`checkout`, `setup-dotnet`, `cache`,
  `upload-artifact`, `attest-build-provenance`) with Dependabot continuing to move the pins.
  Mutable major tags on the workflow that mints the release attestation were the same class of
  supply-chain risk the docker fallback image was already pinned against.
- **The Postgres service image in CI is digest-pinned**, and **`SHA256SUMS` contents are verified
  against the packed artifacts before attestation** — the sums file is what release consumers
  trust, so CI now proves it lists exactly the shipped files with the hashes they carry.
- **The weekly update workflows' discovery jobs run with read-only permissions** — the write
  powers the bump jobs need no longer leak into the scheduled checks.
- **`global.json` pins the .NET SDK** (`10.0.400`, `rollForward: latestFeature`) so local and CI
  builds resolve the same compiler.

### Performance

- **`InvoiceRecords` gained a partial index for the credit sweep.** The every-minute cross-store
  query behind `ListStoreIdsAwaitingCreditAsync` (Paid, uncredited, settled in the window,
  `DISTINCT StoreId`) had no usable index and scanned the whole table each pass; the new partial
  index on `(StoreId, SettledAt)` filtered to exactly that predicate makes both it and the
  per-store `ListUncreditedAsync` index-only over roughly the unsettled tail of the table.


## [1.0.2] — 2026-08-27

### Changed

- **The packaged plugin is ~23% smaller: linux native libraries are stripped at packaging time.**
  Breez ships its Rust `.so` files with ~28 MB of DWARF debug info apiece — sections that are never
  mapped at run time, but that nonetheless travel inside every `.btcpay`. Packaging now runs
  `scripts/strip-native-payloads.sh` between the build and PluginPacker: 196 MB of runtimes become
  ~100 MB, and the artifact from 67.4 MB to 51.7 MB. The osx dylibs are additionally stripped when
  packaging happens on a macOS host (GNU strip cannot rewrite Mach-O; the step warns and ships them
  as-is on linux runners), and the Windows DLLs are untouched — they carry no strippable debug
  data. The costs are stated where the fix lives: symbolised native backtraces on linux are lost
  (Rust panic *messages* survive), and the shipped hashes no longer match Breez's upstream
  byte-for-byte — the script prints each pre-strip upstream sha256, MIT permits the modification,
  and the Sigstore attestation still binds the artifact to this repository and commit.
- **A store's reconciliation pass shares one Spark payment-history scan across an invoice page.**
  Each invoice with no recorded SDK payment id previously ran its own paged history scan — up to
  ten pages — every pass. A quiet store with five waiting invoices and no traffic paid five full
  scans per minute to find nothing. The pass now runs one scan per page anchored to its oldest
  unpaid invoice and settles records from a payment-hash index; a miss counts as unpaid only when
  the shared scan reached the end of its window, and anything else (a capped or failed scan, a
  record with a recorded id) keeps its own scan, bit-for-bit the path it took before. Settlement
  coverage is unchanged; the number of SDK calls per idle store per minute drops from one per
  unpaid invoice to one.
- **The Spark network status is read once per process, not once per store per request.** It is a
  process-global provider status; every configured store's status page and every Greenfield status
  call re-struck the identical third-party request. Successful reads are now reused for 45 seconds
  and failed reads back off for 10, with concurrent first callers folded into one round trip. The
  cached value is diagnostic only — no settlement, sweep or credit decision reads it.
- **SDK log lines below the operator's effective log level no longer pay for redaction.** The
  scrubber's five regex passes run only on lines that will actually be emitted. Lines that are
  emitted scrub exactly as before.

## [1.0.1] — 2026-08-26

### Changed

- **The setup page now tells a tenant whose store is not on their own server who holds their seed.**
  On a shared or public-registration instance, the store's Spark recovery phrase is stored encrypted
  on the server, and whoever operates the server can decrypt it and spend the store's Lightning
  funds. The setup page previously framed the stored copy as a recovery fact ("unreadable without
  this server's data-protection keys") — the wrong side of the truth about an operator — and now says
  plainly, before a seed is created or imported, that the server operator is a custodian, with a
  stronger warning for a store manager who is not a server admin. The same disclosure is on the
  Greenfield provisioning endpoint and in SECURITY.md, the README trust model and the trust-model
  document.

## [1.0.0] — 2026-08-26

### Security

- **The payment-hash → invoice association no longer depends on LUD-21.** BTCPay writes an LNURL
  prompt's payment hash into its payment-hash index only while LUD-21 is enabled, so a merchant who
  disables LUD-21 by hand removes the LNURL half of the association from core's tables, and a late
  payment to a superseded LNURL bolt11 after a restart reaches the Spark wallet with no BTCPay
  invoice credited. The plugin now keeps its own copy of the mint-time association from every
  prompt-mint event — which BTCPay publishes whether or not LUD-21 is on — and the credit gateway
  falls back to it whenever core's own index has no row. The one case left unattributable is a
  prompt minted while the plugin itself was not running.

### Changed

- **Breez.Sdk.Spark bumped to 0.23.0** (~200 MB of native libraries rebuilt against the new SDK).
  0.23.0's only breaking binding change is a new `receiverIdentityPublicKey` field on
  `ReceivePaymentMethod.Bolt11Invoice` (bolt11 invoices for external Spark recipients); the plugin
  passes a null receiver to preserve the pre-0.23.0 behaviour of crediting the connected wallet,
  which is what every LNURL receive here needs. The rest is additive — instant deposit claims and
  the new `DepositInfo` fields are default-off / ignored. Verified on mainnet against a live
  Lightspark service provider on the test servers; the SDK's own storage schema migrates to
  version 40 on startup.

## [0.1.5.5] — 2026-08-25

### Security

- **A superseded bolt11 paid after a restart now reaches its BTCPay invoice.** Recording the settlement
  was only half the job. BTCPay's Lightning listener matches a notification against a set built from each
  invoice's *current* payment prompt, so once bolt11 X has been replaced by Y and the server has
  restarted, only Y is watched — X stays payable on the service provider, and a payment to it settled in
  this plugin's records while the merchant's BTCPay invoice stayed unpaid, with the funds already in their
  Spark wallet. The plugin no longer relies on that listener: every settlement is also written directly
  onto the BTCPay invoice its bolt11 was minted for, found through BTCPay's own payment-hash index (which
  keeps the mint-time association permanently), and each settlement now records whether that credit
  landed so the reconciliation pass can retry it until it does. That retry also closes three smaller
  holes of the same shape — a payment that arrived while the server was down, a listening session
  saturated past its retry allowance, and a crash between recording the settlement and notifying BTCPay.
  The merchant cannot be credited twice: the credit is keyed on the payment hash, the same id BTCPay's own
  listener uses, so the two collide on BTCPay's payments primary key and exactly one of them records the
  money. Crediting an invoice that belongs to a different store than the wallet the money arrived in is
  refused outright and logged. The retry needs no Spark connection — crediting touches only BTCPay's own
  tables — so a store whose wallet is disconnected, its key rotated or its configuration removed still has
  money it already received routed onto the right invoice. LNURL proof-of-payment keeps working too: the
  preimage is written onto the invoice's payment prompt, which is where LUD-21 `verify` reads it from, and
  is deliberately not written when the prompt has since moved on to a replacement bolt11.
- **A settlement that can never be credited is now reported, once, instead of going quiet.** A payment
  whose hash BTCPay has no invoice for — a bolt11 minted through the plugin's own API, say — is retried
  for seven days. After that the next reconciliation pass logs it once at warning level with its amount
  and payment hash and marks it abandoned, which is recorded separately from "credited": the plugin's
  records keep saying that this money never reached a BTCPay invoice, so a merchant's wallet balance can
  be reconciled against them. The same applies to a BTCPay invoice with no payment prompt able to hold the
  payment. Nothing is reported twice and nothing is retried forever.

## [0.1.5.4] — 2026-08-24

### Security

- **A late payment of a superseded or cancelled invoice now credits the BTCPay invoice it was minted
  for.** The Spark SDK has no way to withdraw an invoice from the service provider, so a bolt11 that
  BTCPay replaced (a sequential request to a public TopUp LNURL callback, for example) remains
  payable. Previously the plugin marked the invoice cancelled locally and refused the later
  server-confirmed settlement, leaving the funds unattributed in the merchant's Spark balance while
  the BTCPay invoice stayed unpaid. Now the settlement is recorded and published like any other: the
  payment's hash names the invoice it pays, and that invoice is the one BTCPay credits. A cancelled
  invoice is also reported as unpaid rather than expired until it settles, so BTCPay's listener does
  not drop it before a late payment can arrive.
- **A store can no longer save another store's Lightning connection string, and existing
  cross-store configurations are swept.** The connection string is a bearer credential for the
  wallet it names, and the connection-string handler is never told which store is being configured,
  so a store could previously be pointed at another store's wallet. Saving one now fails validation
  on every HTTP path with a generic error, and a startup-plus-periodic sweep clears any cross-store
  configuration (with the victim's payment key rotated, so previously leaked copies of the victim's
  string stop resolving).

## [0.1.5.2] — 2026-08-22

### Changed

- **The Advanced page no longer displays the stored Breez API key.** The key is not a secret in Breez's
  model, but nobody else should be using a store's key either, so the page has no reason to print it into
  the DOM. The form now shows only whether an override is set; a new key replaces the current one, and an
  explicit "use the built-in key" button clears it — an empty field is what an untouched form looks like,
  so it no longer means "clear" and is refused instead.

## [0.1.5.1] — 2026-08-22

### Added

- **A store can use its own Breez API key.** The Advanced page gains a field for it, with a link to
  Breez's request form. The plugin's built-in key is shared by every install; on Breez's own suggestion,
  a merchant holding their own key loses nothing if the shared key is ever revoked or rate-limited.
  Saving restarts the store's wallet so the key takes effect immediately, and a key Spark refuses to
  start with is rolled back rather than left stored in front of a dead wallet. Leaving the field empty
  returns the store to the built-in key. (The setting itself predates this release; it was previously
  reachable only by editing the store's settings blob.)

## [0.1.5] — 2026-08-21

### Security

Findings from a third external review pass, each verified against the source before fixing:

- **Provider-supplied fees can no longer wrap negative past every fee ceiling.** Two fee sums cast the
  SDK's u64 components to `long` raw (Lightning) or clamped each component but added them unchecked
  (cooperative exits); a wrapped-negative fee would have passed every `<=` limit, including the 50% hard
  backstop. All conversions now saturate at `long.MaxValue`, and both fee approvers additionally refuse a
  negative fee outright as a backstop.
- **The setup page's sweeping opt-in works again.** A `[BindNever]` attribute intended for the
  `AlreadyConfigured` flag had drifted onto `EnableSweeping` when the property moved — attributes attach to
  the next declaration, comments notwithstanding — so a merchant who ticked "sweep automatically" at setup
  got a success message and no sweeping, while the flag it was written for was overpostable. A reflection
  test now pins the placement.
- **A token-funded write-off is gated on the token balance, exactly as a sats write-off is gated on sats.**
  Writing off a token row unblocks the same pass to plan a fresh keyless bridge send — nothing at the
  provider can dedupe a second one — so a held balance below what the row says was sent now keeps the row
  blocking, bounded by the same one-hour escalation as the sats gate.
- **The packaged `.btcpay` now carries NOTICE and LICENSE.** The artifact redistributes Breez's
  MIT-licensed binaries and their notices did not travel with it; the build output now includes both files
  and the packaging workflow refuses to ship an artifact without them.

### Fixed

- **Cross-chain `Sent` rows with an undecided conversion no longer age out of the recovery poll.** The
  conversion's outcome has no event and is learned only from that poll, so the 24-hour cutoff could strand
  a slow conversion silently, with a needed refund never requested. Undecided conversions are now exempt
  from the cutoff; terminal ones age out as before.
- **Invoice reconciliation resumes where the previous pass stopped** instead of re-examining the same
  oldest 1,000 invoices every pass, which starved everything behind them on a large backlog.
- **Switching the Stable Balance token is refused while the previous token still holds a balance**, which
  would otherwise become invisible to the plugin — only the configured token is converted, displayed and
  swept.
- **The bridge provider's order id is persisted.** It was set on the in-memory record but absent from the
  durable resolution, so restarting BTCPay lost the one handle a stuck-delivery investigation quotes at
  the provider.
- **An extreme requested invoice amount can no longer wrap into an amountless invoice.** The
  millisatoshi-to-satoshi ceiling used the `+999` idiom, which wraps negative near `long.MaxValue` and
  read downstream as "no amount".
- **The release tag guard rejects a three-part tag on a four-part build** (`v0.1.4` for a 0.1.4.1
  artifact), which would have published a release page disagreeing with its own artifact.
- **A dropped settlement push is retried instead of lost.** A listener that falls behind has its push
  held back and re-delivered on a short timer once it catches up — bounded by a per-subscription
  allowance and a delivery deadline, after which the log names the truth (the payment reaches BTCPay
  when it next reads the invoice, typically after a restart). This replaces a log line that credited a
  BTCPay one-minute invoice poll that does not exist, and a reconciliation task that only scans unpaid
  rows.
- **The funded regtest suite fails hard when the wallet seed appears in any log surface**, instead of
  quietly withholding the artifact; and its Postgres race test only counts a unique-key violation as
  losing the race, so an unrelated error can no longer masquerade as the loser.

### Documentation

- The connection-string example is `type=flint` (not the pre-rename `breezspark`), the storage path is
  `<DataDir>/Plugins/Flint/` throughout, the registry entry to search for is **Flint**, the built-against
  BTCPay version reads 2.4.2, the clone instructions `cd` into the right directory, and the
  connection-string handler's remarks reflect the 0.1.4.1 key rotation.

## [0.1.4.1] — 2026-08-21

### Security

Findings from the v0.1.4 external security review (a three-model quorum over the release tag), each verified
against the source before fixing:

- **A sweep write-off can no longer unblock a re-sweep on stale storage.** After the five-minute grace, a
  pending sweep the SDK had no payment for was written off as never sent — but that lookup ran before the
  pass's forced sync, and an SSP-accepted exit the SDK had not replayed locally yet looks exactly like
  "never sent". The write-off now forces an explicit wallet sync and repeats the lookup first, and for
  sats-funded rows it additionally refuses to close the row while the synced balance no longer holds the
  amount the sweep would have sent — the shape that suggests the exit actually happened. A row the gate
  refuses keeps blocking new sweeps, which is the safe direction.
- **A cross-chain send now checks the provider's echoed recipient against the requested destination.** The
  prepared payment's recipient is an echo from the provider, and every guard downstream is amount-shaped —
  none of them would have noticed the money going to the right chain at the wrong address. A mismatch
  refuses the send.
- **The cross-chain value guard refuses amounts too large to value, instead of skipping itself.** The
  base-unit-to-dollar conversion reported an overflowing value as zero, and the guard read zero as "already
  refused upstream" — so the most absurdly sized quotes were exactly the ones that bypassed the value check.
  Overflow is now an explicit refusal.
- **The payment key is rotated on every provision.** The connection string is a bearer spend credential;
  re-provisioning previously carried the old key over, so every previously issued copy of the string could
  drive the new wallet. Setting Spark up again now mints a fresh key and rewrites the store's Lightning
  configuration with it in the same operation — which also makes re-running setup the way to revoke a
  leaked string.
- **A wallet that has not reported its identity yet bypasses the deposit-address cache.** The cache was
  keyed on an empty identity like any other, so after a seed change a request racing the new wallet's first
  sync could be handed the previous wallet's deposit address. An unknown identity now always fetches a live
  address and caches nothing.
- **The plugin's directories are owner-only from the instant they exist.** Storage and log directories were
  created at the process umask (0755) and restricted to 0700 afterwards, leaving a window in which what
  landed there was world-readable; the mode is now passed to the creation itself, and the storage lock file
  is created owner-only too.

Two follow-ups from the quorum's review of the fixes themselves:

- **The write-off shortfall gate is bounded, not absolute.** The gate's observation — funds missing with no
  payment record — is also produced by a Lightning payout or a Stable Balance conversion landing near a
  sweep that genuinely never went out, and sweeps are close enough to the whole balance that any spend trips
  it. Unbounded, that coincidence would wedge the store's sweeping permanently with no operator escape; the
  gate now blocks for an hour of synced re-checks and then writes the row off with a reason stating exactly
  what was observed and what to verify.
- **A provisioning rollback now also covers a throwing Lightning-configuration write.** With the key
  rotating, settings carrying a new key beside a configuration still holding the old string is a store whose
  checkout fails; a throw out of the wiring write now restores the previous settings the same way a refused
  write always did. A process crash inside that window is still detectable and repairable from the status
  page, which inspects the wiring against the stored key.

### Changed

- **The Spark SDK is now 0.22.3**, up from 0.22.2, on the review's recommendation: the one upstream change
  ("stop cross-chain sends claiming their own outgoing transfer") is an accounting fix directly on the
  cross-chain rail this plugin uses.

## [0.1.4] — 2026-08-21

### Changed

- **The Spark SDK is now 0.22.2**, up from 0.22.0. A patch-range bump with, as with the last bump, no
  release notes published upstream. No API surface change reached this plugin: the build and every test
  suite — including the live and funded regtest suites against the real SSP — passed without a single
  call-site change, and the build ran on both test servers before this release was cut.
- **Sweep labels validate the provider's transaction id before writing it to the wallet.** The txid that
  labels a sweep comes from the Spark provider's payment data, so it is now checked as a well-formed Bitcoin
  transaction id (64 hex characters) — the same guard the plugin already applies to externally-supplied
  payment hashes — before it becomes a wallet object and a rendered `flint-sweep` label. A malformed id is
  skipped and logged, never thrown, keeping the labeler's best-effort contract total: a bad provider value
  cannot abort a reconciliation pass or attach a false "swept from this store's Spark wallet" provenance
  label to an unrelated transaction in the store's wallet. Cross-chain deliveries remain unlabelled and skip
  this check entirely.

## [0.1.3] — 2026-08-17

### Added

- **Sweeps are labelled in the store's Bitcoin wallet.** Once a sweep's transaction id is known — at send,
  or when crash reconciliation resolves it — the plugin writes a `flint-sweep` label onto the transaction in
  the store's BTCPay wallet, the same way core labels payouts and invoices. The wallet's transactions list
  then says where the money came from, with a tooltip, filterable like any other label. Cross-chain sweeps
  are not labelled, because their delivery never appears in a Bitcoin wallet.

### Changed

- **Deposits moved off the navigation, behind Advanced.** A Spark wallet is funded by customers paying
  invoices — no merchant needs to send their own funds in for the plugin to work — so the deposits page is
  now reached from the Advanced page instead of carrying a top-level entry. The status page still flags a
  stuck deposit loudly and links straight to the page that fixes it.

## [0.1.2] — 2026-08-17

A UI pass ahead of publicising the plugin: fewer words, and a page for the things most stores never touch.

### Changed

- **The navigation gained *Deposits* and *Advanced* entries, and now collapses.** The sub-entries render
  only while you are inside the Flint section, the way core's own store-settings menu behaves, instead of
  following you around the rest of the store. The status page's "Advanced" accordion is gone — it was not
  obviously expandable, and it was carrying real pages.
- **A new Advanced page** holds the recovery phrase's provenance, seed replacement, the Spark identity,
  the SDK storage path, wallet removal, and the two sweep settings almost nobody should change: the
  reserve ("Leave behind") and the fee policy ("Take the exit fee out of the swept amount"). All of it
  moved off the status and sweep pages; nothing changed in what is stored or in the Greenfield API.
- **The status page now leads with the balance** and the stuck-deposit alert links straight to the
  Deposits page. The recovery-phrase row, the wallet-details accordion and the removal button moved to
  Advanced, and the "indicative balance" footnote is gone.
- **The deposits page stopped printing its title twice** and is reachable from the navigation.
- **Form notes were cut back across the plugin.** The confirmation-speed field now shows roughly what
  each tier pays in sat/vB right now, read from the same mempool feed the deposits page uses, instead of
  a sentence about tiers.

## [0.1.1] — 2026-08-14

A dependency-only release. No plugin source changed between 0.1.0 and this; the packaged artifact
differs from 0.1.0 only in the Spark SDK's bundled native libraries. Upgrading is an ordinary plugin
update — the identifier, the settings key, the Postgres schema, the SDK storage directory and the
data-protection purpose are all untouched, so **no recovery phrase needs re-importing** and no
balance has to be swept out first. The 0.1.0 migration warning applies to arriving from the
predecessor plugin, not to this step.

### Changed

- **The Spark SDK is now 0.22.0**, up from the 0.19.2 that 0.1.0 shipped. Breez published no release
  notes across that range, so the bump was reviewed by reading the diff of the surface instead: it is
  additive — batch sends, CPFP, prepared unilateral exit, passkeys, none of which this plugin calls —
  with one breaking change that reached us. `SdkException.InsufficientFunds` stopped being a
  payload-free variant and now carries the identifier of whichever balance was short, which broke two
  test call sites and no production code. `SparkErrors.IsInsufficientFunds` classifies a token
  shortfall the same as a sat shortfall, because the plugin only ever spends sats and would otherwise
  report a token error as "state unknown" — the classification that makes a sweep unsafe to retry.
  The reason to ship a bump with no known fix in it is that the SDK is pre-1.0 and releases roughly
  monthly: staying near the tip keeps each upgrade a small step that can be read in an afternoon,
  rather than a large one taken later under pressure.
- **The plugin is built against BTCPay Server 2.4.2**, up from 2.4.1. This is the release it is
  compiled and tested against, not a new requirement: the declared support floor is unchanged at
  2.4.1, so every host that can run 0.1.0 can run this.

## [0.1.0] — 2026-08-08

The first release under the name **Flint**, and the first from this repository.

The code is not new. It was built and independently audited under a previous name and owner, and this
release is that work with the branding, licence and plugin identity changed. The sections under
*Earlier development* below record what happened before the rename; their version numbers were never
released and do not correspond to anything published here.

> **Migrating from the predecessor plugin?** The plugin identifier changed, so BTCPay treats this as a
> different plugin: uninstall the old one and install this. **You must re-import your store's recovery
> phrase.** Every constant that keys stored data moved with the rename — the settings key, the Postgres
> schema, the SDK storage directory, the Lightning connection-string type, and the data-protection
> purpose the phrase is encrypted under. Re-importing restores the wallet and its balance from the
> network; it does not restore local payment, payout or sweep history, which stays with the orphaned
> schema. Sweep everything out and settle any in-flight payment before you switch, because the
> idempotency records that stop a sweep being sent twice do not survive either.


### Added

- **Spark has sections in the store navigation** instead of a single entry. *Sweeps* and *Stable
  Balance* (mainnet only) are reachable directly, rather than by finding the right button on the status
  page. Deposits and removal deliberately stay off the nav: a Spark wallet is funded by customers paying
  invoices, so a merchant depositing by hand is the exception, and removal is destructive and belongs
  next to the state it destroys. Sub-entries appear only once the store has a wallet, because before
  that both destinations redirect to setup and would be three ways of reaching one page.
- **Setup can turn sweeping on.** Step 2 used to be a paragraph about sweeping and an assurance you
  could configure it afterwards, which put the safest configuration — not leaving a growing balance on
  a second layer — behind an extra trip to another page. It now asks the only two questions that decide
  whether sweeping happens at all: on or off, and the threshold. Destination, fee limits, minimum and
  confirmation speed keep their defaults on the sweep page. It is applied after provisioning and never
  before, and a failure there does not fail setup — the wallet is up and the usual cause is a store with
  no on-chain wallet to sweep into. But it is not silent: the reason rides along in the success message,
  so nobody reads "Spark is now set up" and believes a balance is being swept when none is.

### Changed

- **The plugin identifier is now `BTCPayServer.Plugins.Flint`.** ⚠️ **Operators must uninstall the
  old plugin, install this one, and re-import the store's recovery phrase** — BTCPay keys an install by
  the identifier, so it sees this as a different plugin, and every constant that keys stored data moved
  too. The migration warning at the top of this release is the authoritative list of what carries over
  (the wallet and its balance, from the network) and what does not (local history and idempotency
  records).
  The reason for the change is that a third party had already registered `BTCPayServer.Plugins.Spark` on
  the official plugin registry, and BTCPay joins an installed plugin to a registry entry by identifier
  alone: their repository was credited as this plugin's author, the card's "Sources" and "Details" links
  pointed at their code, and their build would have been offered as an update to this one as soon as
  their version passed ours. It also meant this plugin could never be listed under its own name.
- **The plugin's own page no longer prints its title twice.** `vc:title-header` renders a breadcrumb
  trail and then the title, and synthesises a trail from the title when a page sets none — so the status
  page showed "Flint" above "Flint". The status page is the plugin's root and has no parent to
  point at, so it renders the heading alone; the Sweeps, Stable Balance and removal pages now set a trail
  back to it, which is where a breadcrumb earns its place.
- **The plugin is called "Flint".** It is built and maintained by Seth For Privacy (see `LICENSE`), and
  a plugin calling itself plain "Spark" implies it comes from Spark or from Breez. The name appears in
  the manifest, the nav entry, the status page and the Lightning connection's label. Mentions of the
  Spark *network* — "Spark wallet", "Spark balance", "Spark sweeps" — are still correct and are
  unchanged: that is the network the plugin connects to, not what the plugin is called.
- **The nav entry carried the previous owner's logomark with a Spark asterisk**, instead of BTCPay's
  generic plugin symbol. (The mark has since been replaced by the Flint mark; the mechanics are
  unchanged.) It is an inline `<svg>` because `<vc:icon>` can only address symbols in core's own
  sprite, and it inherits `currentColor` so it survives dark themes and the nav's hover and active states.
- **The README and registry logo became a real mark**, in the same composition as the nav icon,
  replacing the placeholder drawn for the repository. It is a raster on backgrounds nobody controls
  rather than themed markup, so it carries its own colours instead of inheriting one. (That mark
  belonged to the previous owner and has since been replaced by the Flint mark.)
- **Cross-chain sweep destinations are read from the provider at runtime** instead of a hardcoded list of
  six chains and USDT. The provider carries thirteen EVM chains reachable from Spark and USDC on eleven
  of them, and says in as many words not to hardcode this. What the static list was missing was not a
  rounding error: `base`, `avalanche`, `monad`, `hyperevm` and `sei` were absent entirely, and USDC — the
  most widely carried asset in the table — was absent from every chain that was present. The catalogue is
  cached rather than fetched per render (six hours after a success, five minutes after a failure), no
  render ever waits on the network, and at most one fetch happens per interval however many requests
  arrive.
- **The chain and asset fields on the sweep page are pickers, not free text.** The two fields that decide
  which chain a store's money lands on were the two you could typo — the chain was free text with a
  datalist of suggestions, and the asset was free text with nothing at all. The asset list is derived
  from the selected chain. Nothing in the picker authorises a route: `CrossChainRouteResolver` re-reads
  the live table before every send.
- **The status page leads with the balance**, as two figures rather than a table row: sats always, and
  the stablecoin holding beside it when Stable Balance is on. Those are two different assets rather than
  two views of one, and setting them side by side is what makes that legible. Deliberately not a chart —
  the plugin stores no balance history, and the figure is read live from the SDK each time, so anything
  time-shaped would be invented rather than measured.
- **Spark identity, the SDK storage path and the on-chain deposit address moved into a collapsed
  Advanced section** on the status page, and the Spark network section is gone. The uncredited-deposit
  alert stays on the page unconditionally: that one is money the merchant sent that did not arrive.
  Merchant-facing copy also loses every "on regtest we measured" aside — those were notes to ourselves
  about how the numbers were obtained, and the substance survives where it changes a decision.
- **The plugin-list description is about 300 characters, down from 613.** It read like the README's opening
  section, which is the wrong job for a line sitting in a list beside a dozen other plugins, and it now
  describes Spark as a non-custodial layer two rather than naming the operator threshold. The operator
  count goes stale as operators are added, and a plugin-list entry is the worst place to carry a fact
  with a shelf life; the README, trust model and Stable Balance page still name the specifics, which is
  where someone goes to check them.

### Fixed

- **The seed-leak guards no longer fail at random.** Both tests that prove recovery-phrase material never
  leaves the server compared the phrase word by word against text that is ordinary English, so they
  collided with it. One matched `"word"` against raw JSON and could not tell a key from a value, so a
  generated phrase containing "history" hit `SparkSweepConfigurationData`'s own `history` property. The
  other matched `" word "` against the operator log, whose success line ends "…configured from a generate
  seed" — and "seed" is a BIP39 word, so roughly one provisioning in a hundred and seventy failed a test
  with no leak in it. Both now look for two *consecutive* words, which prose does not produce by accident
  and no real leak can avoid. This matters more than an ordinary flake: a security guard that fires at
  random teaches everyone to re-run it, so the first true failure gets dismissed as the flake.

## Earlier development

The two sections below predate the rename and were never released under any name. They are kept
because they are the honest provenance of this code, including the security audit and its fixes.

### Audit fixes (previously numbered 0.2.0)

Fixes from an independent security audit of `90bf6ee` (2026-08-07). Two of these move money, so this
supersedes 0.1.0 outright — do not ship 0.1.0.

### Fixed

- **A sweep whose SDK handle was disposed mid-send could be swept twice.** `IsProvablyNotSent` never
  mentioned `ObjectDisposedException`, but it tested `InvalidOperationException`, which disposal derives
  from — so a disposed handle was classified as "nothing was sent", the record resolved `Failed`, and the
  store was free to sweep the same balance again on the next pass while the first send may already have
  left the wallet. Disposal races a send on every reconfigure and shutdown. The generic catch's own
  comment always named a disposed handle as a genuinely unknown outcome; now it actually reaches it.
- **Two concurrent payments of one invoice both reported success.** `Pay` probes the SDK for an earlier
  send and then sends, with nothing serialising the two, so two callers — the automated payout processor
  ticking while someone confirms by hand, or two Greenfield pay calls — could both pass the probe and
  both send under the same idempotency key, marking two payouts `Completed` against one payment. The
  probe and send are now one critical section per invoice.
- **A blip before anything was sent got the payout cancelled.** Failures in the idempotency probe and in
  `PrepareSendPayment` both ran before `SendPayment` and provably spent nothing, but were reported as
  `Unknown`; BTCPay then marked the payout `InProgress` and cancelled it ten minutes later. They are now
  reported as a definite error, which returns the payout for an immediate, safe retry.
- **A hung SDK `Disconnect` wedged the whole plugin.** Teardown runs inside the process-wide instance
  lock, so an unbounded await there blocked every later setup save, every store deletion and host
  shutdown itself until the process was killed. It is now bounded like the connect already was, and the
  handle is disposed either way.
- **A permanently hung connect locked a store out of its own wallet until BTCPay restarted.** The
  abandoned connect held the store's storage lock while awaiting a task nothing can cancel, and the
  store's next attempt then failed with a message blaming another process for a hold this one was doing
  to itself. The lock is now released after a grace period.

### Changed

- **A settlement for less than the invoiced amount is now logged as a warning.** Nothing compared the
  arrived amount to the invoiced one, and the record settles once and never revises upward. This is a
  loud warning rather than a refusal on purpose: refusing on an amount the SDK reported slightly low
  would stop legitimate invoices settling, which is worse than the unproven Spark-rail case it would
  defend against.

### Documentation

- **The Lightning connection string is documented as a bearer spend credential**, in
  `docs/trust-model.md` and in `SparkConnectionStringHandler`'s own remarks. The previous claim that
  store binding "closes the cross-store wallet-hijack hole" was too strong: it closes the
  key-without-a-store-id case, but copying a whole string onto another store on the same server still
  drives the original's wallet — confirmed live by the audit. The key is also never rotated.
- **The status page no longer claims checkout will fail** when a store points at another store's Spark
  wallet. Checkout succeeds and the money goes to the other store, which is the thing worth saying.

### Initial implementation (previously numbered 0.1.0)

First release. Nothing shipped before it, so this is a description of what exists rather than a
diff, and it is deliberately as long on limitations as it is on features.

### What it does

- **Nodeless Lightning receive.** Registers a `breezspark` Lightning connection-string handler and a
  per-store `ILightningClient` backed by the [Breez Spark SDK](https://sdk-doc-spark.breez.technology/)
  running in-process. A store receives Lightning payments with no Lightning node, no channels and no
  inbound-liquidity management.
- **One-page setup, no connection string to copy.** Under *Plugins → Spark*, or from the store's
  *Connect to a Lightning node* screen. The plugin writes the store's `BTC-LN` and `BTC-LNURL`
  payment-method configuration itself, so LNURL and Lightning addresses work through BTCPay core as
  soon as setup finishes. Seed choice is: generate a new BIP39 phrase (default), reuse the store's
  hot-wallet phrase (offered only when BTCPay actually holds one, with the passphrase caveat spelled
  out on the page), or import an existing phrase. All three sit behind BTCPay's hot-wallet gate.
- **Seeds encrypted at rest and never rendered back.** The phrase is protected with `IDataProtector`
  before storage; there is no reveal-seed feature and no API that reads one out. A generated phrase
  is shown exactly once.
- **Settlement that does not trust the event stream.** The SDK's stream has been observed dropping a
  completion and firing a duplicate 57 ms apart on two threads, and BTCPay does not re-poll pending
  invoices. So the plugin runs its own reconciliation pass (at startup and once a minute) over every
  unpaid invoice, oldest first, and keeps looking for one hour past expiry because the service
  provider still accepts late payments. Settlement is a database compare-and-set, so a duplicated
  event, a `GetInvoice` lookup and a reconciliation pass racing each other produce exactly one credit.
- **Auto-sweep to Bitcoin, by cooperative exit only.** Threshold-triggered (checked every two
  minutes) or on demand via *Sweep now*, which goes through the identical engine with the identical
  server-side guards. Destinations: a fresh labelled address reserved from the store's own BTC
  derivation scheme and rotated per sweep, or one fixed address validated against this server's
  chain on save and again before every send.
- **A fee guard that cannot be switched off.** Percentage-based rather than flat, because a flat cap
  set today refuses every sweep the first time mainnet broadcast fees rise past it. Clearing it falls
  back to the default; whatever is configured, the plugin will not pay more than half of what a sweep
  delivers.
- **Crash-safe sweeps.** A `SweepRecord` with a fresh UUID is written *before* the SDK call, and the
  SDK adopts that UUID as the payment id, so the next pass can ask `GetPayment(key)` for a definitive
  answer. Nothing is retried blind, and no new sweep starts while an earlier one's fate is unknown.
- **Refusals are recorded, not just logged.** The history page answers "why has nothing swept?".
  Recurring automatic refusals fold onto one row keyed on the *kind* of refusal, with a count and a
  last-seen time, bounded to a day so a condition that stopped and came back reads as two episodes.
- **On-chain deposits that actually arrive.** The wallet's static deposit address, plus the three
  things that keep a top-up from silently stranding: a claim-fee ceiling expressed as the
  network-recommended rate plus a leeway rather than Spark's fixed 1 sat/vB default, a display of
  what is stuck and what fee it needs, and a one-click manual claim guarded by a per-store ceiling
  and by a backstop that refuses to spend more than half a deposit on claiming it. That last guard
  binds on the manual path only — see the maturity note below on automatic claiming.
- **Stable Balance (mainnet only).** Optionally hold the store's balance in USDB between sweeps.
  Off by default, gated behind an explicit acknowledgement of the freezability disclosure, and
  refused outright on non-mainnet rather than accepted and silently never converted.
- **Cross-chain sweeps (mainnet only).** A third destination: a stablecoin delivered to an address
  you control on an EVM chain, through a bridge provider, still as an ordinary cooperative Spark
  transfer at the point money leaves the wallet. EIP-55 checksums are verified where present, the
  asset is matched exactly (`USDT0` is not substituted for `USDT`), and the provider's quote is
  sanity-checked against the store's own exchange rates — a sweep losing more than 10% of its value
  is refused, as is one that cannot be checked at all.
- **A Greenfield API covering everything the pages do**, over ten endpoints under
  `/api/v1/stores/{storeId}/spark`, scoped to the usual store view/modify permissions and documented
  in the server's own `/docs` and `swagger.json`. It is a second surface over the same services, not
  a second implementation.
- **Operational hardening.** Per-store SDK state and the SDK log directory are created `0700` and
  re-hardened on every start; an exclusive claim on each store's storage directory refuses to start a
  second wallet on it rather than putting two writers on one SQLite file; the SDK's Rust log is
  scrubbed of credential-shaped values on its way into BTCPay's log, and a `trace` filter — at which
  the provider's session token is logged in full — is refused.
- **Its own Postgres schema and migrations**, applied from a startup task, with design-time tooling
  behind an opt-in MSBuild flag so no packaged plugin carries it.

### Maturity — read this before putting money through it

This release is **thinly proven**. It is feature-complete for what it sets out to do and it has been
run on mainnet, but "run on mainnet" means something narrower than it sounds:

- **One mainnet happy-path run per money path, and no more.** A real store delivered one full
  BTC → USDB → USDT → Arbitrum cross-chain sweep whose on-chain amount matched the plugin's recorded
  figure exactly, one cooperative-exit sweep to Bitcoin, and one on-chain deposit auto-claim at live
  fee rates. Single-digit dollar amounts, one operator, one happy path each. That establishes that
  the plumbing connects and that the figures the plugin reports are truthful. It establishes nothing
  about volume, concurrency, or any adverse condition.
- **Every recovery path is unexercised against the real provider.** A crashed cross-chain send, a
  stuck conversion, a refund, an expired fee quote mid-send — all of these are covered only by unit
  tests against a fake SDK deliberately built to model the real one's hazards. None has been made to
  happen for real.
- **Neither post-MVP feature can be tested off mainnet at all.** Cross-chain sending is hard-gated
  (the SDK throws at connect on any other network) and Stable Balance is accepted on regtest and then
  never converts, because USDB does not exist there. So neither has CI coverage against a live
  service, on any network.
- **The Orchestra bridge provider is a single point of failure for cross-chain sweeps.** It is the
  only provider that works today: every Boltz route currently fails when the send is prepared, so the
  plugin filters them out and reports a Boltz-only destination as having no route. If Orchestra stops
  routing, cross-chain sweeping stops, with no fallback.
- **USDB is issuer-freezable.** Holding the store's balance in USDB means holding a token whose
  metadata says its regulated issuer can freeze it. If they do, this plugin cannot move it, sweep it
  or convert it back. That is a named counterparty in a jurisdiction, *in addition to* the Spark
  operators, not instead of them.
- **Automatic deposit claiming is bounded by fee *rate*, not by a share of the deposit.** The
  "refuses to spend more than half a deposit on claiming it" backstop above binds on the *manual*
  claim path only. Automatic claiming is the SDK's own background worker: there is no per-deposit
  hook and no callback the plugin could refuse from, and the whole of the plugin's influence is the
  single `maxDepositClaimFee` handed over at connect — whose three available shapes (flat sat cap,
  flat rate, recommendation plus leeway) are all amount-blind. So a small deposit that matures during
  a fee spike can still lose a large share of itself to its own claim. Closing this properly means
  taking automatic claiming away from the SDK and claiming every matured deposit from the plugin
  through the guarded path, which is a real design but not one to ship without a mainnet run behind
  it — a mistake there strands every deposit rather than overpaying on one.
- **All cooperative-exit fee defaults are regtest measurements** from a chain at 1 sat/vB. Every real
  decision uses a live quote, but the shipped defaults will very likely refuse every sweep on
  mainnet until the threshold and minimum are raised by an order of magnitude. That is the intended
  failure direction — refuse rather than overpay — but it means the defaults are a starting point,
  not a recommendation.
- **Funds on Spark are not in your sole custody.** Spark is a 2-of-3 statechain operated by
  Lightspark, Breez and Flashnet, and this plugin performs cooperative exits only — it offers no
  unilateral-exit path anywhere in its UI or its code. If the operators became unavailable, recovery
  would mean taking the store's recovery phrase to another Spark wallet implementation. Sweeping is
  the only thing that reduces this exposure.

See **[Known limitations](docs/limitations.md)** for the full list, including the LUD-06
description-hash gap, unsupported platforms (`linux-musl`, `win-arm64`) and networks (testnet,
signet), the unrotated `sdk.log`, and the one SDK error classification with no automated coverage.

### Requirements

- BTCPay Server **2.4.1** or newer (declared support floor; the plugin is compiled against 2.4.1).
- A host on `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`, `win-x64` or `win-x86`. Standard
  Debian-based BTCPay Docker images are fine; Alpine is not, and neither is `win-arm64`.
- Mainnet or regtest. Testnet and signet are not supported by the SDK.
- Server-admin rights, or the *Non-admins can create Hot Wallets for their Store* policy, since
  Spark keeps keys on the server.

[0.1.0]: https://github.com/sethforprivacy/flint/releases/tag/v0.1.0
[1.0.0]: https://github.com/sethforprivacy/flint/releases/tag/v1.0.0
[1.0.1]: https://github.com/sethforprivacy/flint/releases/tag/v1.0.1
[1.0.2]: https://github.com/sethforprivacy/flint/releases/tag/v1.0.2
[1.0.3]: https://github.com/sethforprivacy/flint/releases/tag/v1.0.3
[1.0.4]: https://github.com/sethforprivacy/flint/releases/tag/v1.0.4
[1.1.0]: https://github.com/sethforprivacy/flint/releases/tag/v1.1.0
[1.2.0]: https://github.com/sethforprivacy/flint/releases/tag/v1.2.0
[1.2.1]: https://github.com/sethforprivacy/flint/releases/tag/v1.2.1
[1.3.0]: https://github.com/sethforprivacy/flint/releases/tag/v1.3.0
[1.3.1]: https://github.com/sethforprivacy/flint/releases/tag/v1.3.1
