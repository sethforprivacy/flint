[← Docs index](README.md)

# Accepting USDC and USDT, received as bitcoin

Under **Plugins → Flint**, in the *USDC and USDT* section of the status page — or as optional step 3 of setup.
Off until a merchant turns it on, and **mainnet only**.

Turning it on lets a customer pay any of the store's invoices in **USDC or USDT**, from whichever network they hold
it on. The payment is converted on the way in: **the store's Spark wallet receives bitcoin, and the store never
holds the stablecoin.** A merchant who wants bitcoin, with customers who would rather pay in dollars, no longer has
to choose between them, run a second plugin, or keep a token they do not want.

> The one exception is a store that has chosen to hold its balance in dollars with
> [Stable Balance](stable-balance.md). There, a USDC or USDT payment lands as USDB with the rest of the balance.
> The status page says which of the two applies.

## What the customer sees

Two more payment methods beside Lightning, **USDC** and **USDT**. Choosing one lists the networks it can be sent
from, each with its icon; choosing a network fetches a quote from the conversion provider and shows:

- a QR code with the network's icon in the middle — on EVM chains a token-transfer (EIP-681) link, so a wallet that
  scans it fills in the token, the amount and the address, and the bare address on Solana and Tron — plus, on EVM
  chains, a *Pay in wallet* button with the same link. Clicking the QR copies only the bare deposit address, never
  the link: the link names the token contract first, and pasted where only an address is read, the contract would
  become the recipient. A scanner that does not understand token-transfer links has the same problem, so check the
  recipient your wallet shows against the address line;
- the exact amount to send, which includes that network's cost;
- the deposit address, labelled with the network and its icon.

The token contract is behind *More details*, with no copy button and a warning never to send to it. It is there so
a payer can check their wallet is sending the right token; pasted as the destination, it would burn the payment.

**Only networks the plugin can show an icon for are offered**: Ethereum, Solana, Tron, Base, Arbitrum, Polygon,
BNB Chain and Avalanche, wherever the provider serves that coin. The icon is the payer's check that they are
sending on the right network, which is the one mistake that loses a payment outright. The provider serves more —
Optimism, HyperCore, HyperEVM, Monad, Tempo, Plasma — and each can be added with its icon.

## What it costs, and who pays

The payer. The provider's cost for the chosen network is added to what the customer pays and shown as the
invoice's *Network Cost*, the way BTCPay shows an on-chain fee — so an invoice paid exactly settles exactly, and the
store receives the invoice's value. Measured on mainnet in September 2026:

| Invoice | Paid with | Network cost |
|---|---|---|
| $3 | USDC on Solana | 0.03 USDC (0.9%) |
| $3 | USDC on Base | 0.06 USDC (2.0%) |
| $10 | USDT on Tron | 3.12 USDT (31%) |
| $25 | USDT on Tron | 3.23 USDT (13%) |

Tron's cost is nearly all fixed, so a small invoice cannot be paid there at all (the provider refused $3). The
plugin also refuses any network whose cost is more than half of what is due. Either way the payer is told to choose
another network rather than shown the provider's error.

## Timing

- **A quote lasts about two minutes, and its address stops being offered 30 seconds before the provider's expiry.**
  That is a safety target, not a guarantee: it leaves most wallet transfers time to confirm and the provider time
  to create its order before the quote closes, but network congestion and exchange withdrawals can still miss it.
  The checkout shows a countdown based on the server's remaining seconds, anchored to both monotonic and wall
  clocks and rechecked when the page becomes visible, so neither a wrong payer clock nor a sleeping phone extends
  the offered window. It keeps the same address on screen while the quote is still offered, and reuses it for the
  same network and due; once the offered window ends, the old address is hidden, is not reused, and the payer is
  asked to fetch a fresh quote.
  **Do not send to an old address once it has been replaced or has expired** — the provider may not pick up a
  deposit sent after its quote closed. A wallet you control is more likely to land inside the window than an
  exchange withdrawal.
- **A payment takes a few minutes to show.** The payer's transaction has to confirm on its own chain, and the
  provider has to deliver on Spark, before the invoice is credited. If the quote expires while a sent payment is
  still in flight, the checkout says **Already sent it? Don't pay again** and keeps that message until the payment
  appears, rather than inviting a second payment.
- **A late payment is still credited if the provider delivers it.** The plugin keeps matching arrivals to a quote
  for 48 hours after its expiry, so a late delivery the provider does deliver — for instance one that lands after
  the invoice expired — is still recorded on its invoice, the way BTCPay records any late payment. A deposit sent
  after the quote closed may never get a provider order at all; that is why the checkout stops offering the address
  early. When a delivery settles after the provider's quote expiry, the plugin values it at the live BTC rate
  (within a 2% spread tolerance) because the SDK does not report the deposit confirmation time; a sharp price move
  between send and delivery can therefore read as a part-payment.
- **Greenfield's `destination` is not a payment instruction.** While a quote is offered, the invoice payment-methods
  endpoint's `paymentLink` is the current quote's payment request; once the quote expires or is withdrawn,
  `paymentLink` is an empty string (Greenfield serialises the null link as `""`, not JSON `null`) and
  `destination`/`additionalData.quote` may still show the last address for history. Integrators must test
  `paymentLink` for emptiness and pay only a non-empty `paymentLink`; never send to `destination` once it is empty.

BTCPay's **Reporting** page has a **Flint Stablecoin Payments** report on mainnet. It lists every USDC and USDT
payment with the payer's network and transaction, what reached the wallet, and the invoice-currency value, which
BTCPay's own Payments report does not show. It reads BTCPay's invoices, so it covers every payment ever made. On
BTCPay 2.4.5 and later it is also available over Greenfield with `view:Flint Stablecoin Payments`.

## How a payment finds its invoice

The provider pays every conversion into the same Spark wallet, and nothing in what arrives names an invoice. So the
plugin records every quote it shows, and matches each arrival to its quote by the figures the provider fixed when it
made that quote. No two open quotes on one network ever carry the same figures: where a new quote would match one
already open, the provider is asked again for a very slightly different amount until it does not. So an arrival is
attributed by what the provider fixed, not by the exact amount the payer typed — a payer or exchange rounding the
amount still credits the right invoice. Anything that still cannot be told apart (only quotes made before this
safeguard) is reported on the store's Flint page rather than guessed at.

What that asks of the payer: **send exactly the amount shown, in one transaction, on the network shown.** A
different amount is still credited, with what actually arrived, whenever its quote can be told apart from the
others. One that cannot — two identical quotes and an inexact payment, say — stays in the wallet and is reported
once in BTCPay's log for a human to reconcile, rather than guessed at.

"What actually arrived" is the deposit the provider measured, when it reports one. When it does not, what reached
the wallet is the evidence. A delivery within the quote's 1% slippage of its estimate credits the invoice in full. A
bitcoin delivery further short is valued at the store's own live mid-market BTC rate: worth the quote's due (within
2%, the provider's spread), it was a late deposit the provider repriced and credits in full; worth less, it is
credited in proportion. With no rate to be had, the credit waits for one, for up to a day, and is then credited in
proportion to the quote's own estimate, so a payer the price moved against reads as part-paid for the merchant to
settle, rather than a short payer reading as paid.

The invoice's page then lists each USDC/USDT payment with its network, the payer's own transaction hash (what a
merchant needs to chase a payment on the other chain), and what reached the wallet.

## Turning it on and off

The switch turns both coins on or off together. A store that wants only one can switch the other off in BTCPay's
own checkout settings, which the plugin respects. Turning it off stops new invoices offering them; every quote
already shown remains payable until its offered window ends and still settles if paid. The same switch is on the API:
[`GET`/`PUT /api/v1/stores/{storeId}/spark/stablecoins`](greenfield-api.md).

## Before you turn it on

- **The conversion provider holds the payer's coin while it converts.** See [Trust model](trust-model.md).
- **A custom rate script needs USDC and USDT rules.** The plugin registers default rules for exact pairs only —
  `USDC_USD = 1`, `USDT_USD = 1`, and `USDC_{FIAT}` / `USDT_{FIAT}` as `BTC_{FIAT} / BTC_USD` for 42 major fiat
  currencies — so they never reprice anything else (in particular `BTC_USDT` stays the store exchange's own
  market). Another fiat currency is priced by the store's catch-all rule. A store with its own rate script must
  carry equivalents, or the payment methods cannot be priced.
- **Money that lands on no invoice is shown on the store's Flint page.** A USDC/USDT arrival that cannot be matched
  to a quote, or a matched payment that could not be recorded on its invoice, is listed there for the store owner,
  not only in the server log.
- The rest is in [Known limitations](limitations.md).
