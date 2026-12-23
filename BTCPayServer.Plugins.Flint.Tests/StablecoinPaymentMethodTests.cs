using BTCPayServer.Data;
using BTCPayServer.Models.InvoicingModels;
using BTCPayServer.Plugins.Flint.Controllers;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Flint.Payments;
using BTCPayServer.Plugins.Flint.Sdk;
using BTCPayServer.Plugins.Flint.Services;
using BTCPayServer.Plugins.Flint.Tests.Fakes;
using BTCPayServer.Rating;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Flint.Tests;

/// <summary>
/// The BTCPay-facing surface of the USDC and USDT payment methods: the handler, what checkout is handed, the
/// payment link, and the rates they are priced at.
/// </summary>
public class StablecoinPaymentMethodTests
{
    private static StablecoinPaymentMethodHandler Handler(StablecoinAsset? asset = null, StablecoinHarness? harness = null) =>
        new(asset ?? StablecoinPayments.Usdc, () => (harness ?? new StablecoinHarness(RunningStore1())).Service);

    /// <summary>A runtime where <c>store-1</c>, the store every invoice here belongs to, runs <c>wallet-of-store-1</c>.</summary>
    private static FakeSparkStoreRuntime RunningStore1(string? walletTag = null)
    {
        var runtime = new FakeSparkStoreRuntime();
        runtime.Clients["store-1"] = new FakeSparkSdkClient();
        if (walletTag is not null)
            runtime.WalletTags["store-1"] = walletTag;
        return runtime;
    }

    [Fact]
    public void The_payment_method_ids_are_the_coin_and_the_plugin()
    {
        // Pinned, because every store configuration, invoice prompt and payment row written by this plugin is keyed
        // by these strings: a rename strands them all.
        Assert.Equal("USDC-FLINT", StablecoinPayments.Usdc.PaymentMethodId.ToString());
        Assert.Equal("USDT-FLINT", StablecoinPayments.Usdt.PaymentMethodId.ToString());
        Assert.Same(StablecoinPayments.Usdt, StablecoinPayments.For("usdt-flint"));
        Assert.Null(StablecoinPayments.For("BTC-LN"));
    }

    [Fact]
    public async Task A_prompt_is_denominated_in_the_coin_at_six_decimals()
    {
        var handler = Handler(StablecoinPayments.Usdt);
        var context = new PaymentMethodContext(
            new StoreData(), new StoreBlob(), new JObject(), handler,
            new InvoiceEntity { Currency = "USD" }, new BTCPayServer.Logging.InvoiceLogs(),
            // Only CreatePaymentPrompt's destination-conflict check reads the repository; this test never gets there.
            invoiceRepository: null!);
        var prompt = context.Prompt;
        prompt.PaymentMethodFee = 1m;

        await handler.BeforeFetchingRates(context);

        Assert.Equal("USDT", prompt.Currency);
        Assert.Equal(6, prompt.Divisibility);
        Assert.Equal(0m, prompt.PaymentMethodFee);
    }

    /// <remarks>
    /// The payment half only: a prompt's round trip is owned by the test below, which goes through the invoice
    /// blob BTCPay actually stores rather than through the handler's serializer alone.
    /// </remarks>
    [Fact]
    public void Payment_details_round_trip_through_the_handlers_serializer()
    {
        var handler = Handler();
        var payment = new StablecoinPaymentDetails
        {
            QuoteId = "q1", Chain = "tron", Asset = "USDT", DepositAddress = "Tdep", DestinationAsset = "BTC",
            SdkPaymentId = "spark-1", ExternalTxHash = "abc", DeliveredAmount = "9990"
        };
        var parsedPayment = (StablecoinPaymentDetails)handler.ParsePaymentDetails(JToken.FromObject(payment, handler.Serializer));
        Assert.Equal("spark-1", parsedPayment.SdkPaymentId);
        Assert.Equal("9990", parsedPayment.DeliveredAmount);
    }

    [Fact]
    public void A_quote_on_show_reads_back_from_the_invoice_blob_BTCPay_stores()
    {
        // The crash this pins, found on a live server: BTCPay stores a prompt with its invoice serializer, whose
        // NBitcoin converters write every date inside the prompt's details as Unix seconds. A handler serializer
        // without those converters wrote an ISO date, could not read back the integer BTCPay stored, and threw from
        // inside BTCPay's Greenfield invoice endpoint — which BTCPay 2.4 answers by disabling the plugin and
        // restarting the server. A round trip through the handler's serializer alone never saw it.
        var handler = Handler();
        var expires = DateTimeOffset.FromUnixTimeSeconds(1_790_267_071);
        var details = Details();
        details.Quote!.ExpiresAt = expires;
        var invoice = new InvoiceEntity { Id = "invoice-1", Currency = "USD" };
        invoice.SetPaymentPrompt(StablecoinPayments.Usdc.PaymentMethodId, new PaymentPrompt
        {
            Currency = "USDC",
            Divisibility = 6,
            Destination = "0xdep",
            Details = JToken.FromObject(details, handler.Serializer)
        });

        var stored = invoice.GetPaymentPrompt(StablecoinPayments.Usdc.PaymentMethodId)!;
        Assert.Equal(JTokenType.Integer, stored.Details["quote"]!["expiresAt"]!.Type);

        var parsed = (StablecoinPromptDetails)handler.ParsePaymentPromptDetails(stored.Details);
        Assert.Equal(expires, parsed.Quote!.ExpiresAt);
        Assert.Equal(10m, parsed.Quote.Due);
        Assert.Equal(0.08m, parsed.Quote.Fee);
        Assert.Equal(2, parsed.Networks.Count);
    }

    [Fact]
    public void Details_that_do_not_read_keep_their_networks_and_lose_their_quote()
    {
        var handler = Handler();
        var details = JObject.FromObject(Details(), handler.Serializer);
        details["quote"]!["expiresAt"] = "not a date";

        var parsed = (StablecoinPromptDetails)handler.ParsePaymentPromptDetails(details);

        Assert.Null(parsed.Quote);
        Assert.Equal(["ethereum", "base"], parsed.Networks.Select(n => n.Chain).ToArray());
    }

    public static TheoryData<string> Unreadable => new()
    {
        "null", "\"a string\"", "42", "[1, 2]", "{\"networks\": \"not a list\"}", "{\"sdkPaymentId\": {}}"
    };

    [Theory]
    [MemberData(nameof(Unreadable))]
    public void No_parse_BTCPay_calls_ever_throws(string json)
    {
        // Every one of these runs inside a BTCPay request, where an exception from plugin code disables the plugin
        // and restarts the server.
        var handler = Handler();
        var token = JToken.Parse(json);

        var prompt = Assert.IsType<StablecoinPromptDetails>(handler.ParsePaymentPromptDetails(token));
        Assert.Null(prompt.Quote);
        Assert.IsType<StablecoinPaymentMethodConfig>(handler.ParsePaymentMethodConfig(token));
        // Its chain may be empty, which the invoice page's partial takes as "nothing to add" rather than naming it.
        Assert.IsType<StablecoinPaymentDetails>(handler.ParsePaymentDetails(token));
    }

    #region Checkout

    private static (CheckoutModel Model, JObject Data) Checkout(
        StablecoinPromptDetails details,
        string? destination,
        decimal netDue = 10m,
        IUrlHelper? url = null,
        FakeSparkStoreRuntime? runtime = null)
    {
        var handler = Handler(harness: new StablecoinHarness(runtime ?? RunningStore1()));
        var invoice = new InvoiceEntity { Id = "invoice-1", Currency = "USD", StoreId = "store-1" };
        invoice.AddRate(new CurrencyPair("USDC", "USD"), 1m);
        // Through BTCPay's own invoice storage, so checkout reads the details back in the shape BTCPay stores them
        // in, which is not the shape the handler wrote them in (see
        // A_quote_on_show_reads_back_from_the_invoice_blob_BTCPay_stores).
        invoice.SetPaymentPrompt(StablecoinPayments.Usdc.PaymentMethodId, new PaymentPrompt
        {
            Currency = "USDC",
            Divisibility = 6,
            Destination = destination,
            Details = JToken.FromObject(details, handler.Serializer)
        });
        var prompt = invoice.GetPaymentPrompt(StablecoinPayments.Usdc.PaymentMethodId)!;
        invoice.NetDue = netDue;
        var model = new CheckoutModel();

        new StablecoinCheckoutModelExtension(StablecoinPayments.Usdc).ModifyCheckoutModel(
            new CheckoutModelContext(model, new StoreData(), new StoreBlob(), invoice, url ?? new RouteEchoUrlHelper(),
                prompt, handler));

        return (model, (JObject)model.AdditionalData[StablecoinCheckoutModelExtension.ModelKey]);
    }

    private static StablecoinPromptDetails Details(decimal quoteDue = 10m) => new()
    {
        Networks =
        [
            new StablecoinNetworkOption { Chain = "ethereum", Name = "Ethereum" },
            new StablecoinNetworkOption { Chain = "base", Name = "Base", ContractAddress = "0xabc" }
        ],
        Quote = new StablecoinActiveQuote
        {
            QuoteId = "q1", Asset = "USDC", Chain = "base", ChainName = "Base", DepositAddress = "0xdep", Amount = "10.08",
            PaymentRequest = "ethereum:0xabc@8453/transfer?address=0xdep&uint256=10080000",
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10), Due = quoteDue, Fee = 0.08m,
            WalletTag = "wallet-of-store-1"
        }
    };

    [Fact]
    public void Checkout_is_handed_the_networks_and_the_quote_on_show()
    {
        var (model, data) = Checkout(Details(), destination: "0xdep");

        Assert.Equal(StablecoinCheckoutModelExtension.CheckoutBodyComponentName, model.CheckoutBodyComponentName);
        Assert.Equal("USDC", (string?)data["asset"]);
        Assert.Equal(["ethereum", "base"], data["networks"]!.Select(n => (string)n["chain"]!).ToArray());
        Assert.Equal("10.08", (string?)data["quote"]!["amount"]);
        Assert.Equal("0xdep", (string?)data["quote"]!["address"]);
        Assert.Equal("USDC", (string?)data["quote"]!["asset"]);
        Assert.Equal("ethereum:0xabc@8453/transfer?address=0xdep&uint256=10080000", model.InvoiceBitcoinUrl);
        // The QR code is the payment request too, so a scanning wallet fills in the amount.
        Assert.Equal("ethereum:0xabc@8453/transfer?address=0xdep&uint256=10080000", model.InvoiceBitcoinUrlQR);
        Assert.Equal("UIStablecoinCheckout/Quote?invoiceId=invoice-1&paymentMethodId=USDC-FLINT", (string?)data["quoteUrl"]);
        Assert.Equal("UIInvoice/GetStatus?invoiceId=invoice-1", (string?)data["statusUrl"]);
        Assert.InRange((long)data["quote"]!["offeredSecondsRemaining"]!, 500L, 600L);
    }

    /// <summary>An <see cref="IUrlHelper"/> that spells out the action it was asked for, for asserting on.</summary>
    private sealed class RouteEchoUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; } = new();

        public string? Action(UrlActionContext actionContext)
        {
            var values = new Microsoft.AspNetCore.Routing.RouteValueDictionary(actionContext.Values);
            return $"{actionContext.Controller}/{actionContext.Action}?"
                   + string.Join("&", values.Select(v => $"{v.Key}={v.Value}"));
        }

        public string? Content(string? contentPath) => contentPath;
        public bool IsLocalUrl(string? url) => true;
        public string? Link(string? routeName, object? values) => null;
        public string? RouteUrl(UrlRouteContext routeContext) => null;
    }

    [Fact]
    public void A_quote_made_for_a_different_due_is_not_offered_for_payment()
    {
        // The invoice was part-paid since: the quote would ask for the whole original amount.
        var (model, data) = Checkout(Details(quoteDue: 10m), destination: "0xdep", netDue: 4m);

        Assert.Equal(JTokenType.Null, data["quote"]!.Type);
        Assert.Null(model.InvoiceBitcoinUrl);
        Assert.Equal(2, data["networks"]!.Count());
        // Named, so a page still holding it from its own quote request stops showing it (the component drops a
        // local copy the model withdraws) and sends the payer for a fresh address for what is left.
        Assert.Equal("q1", (string?)data["withdrawn"]!["id"]);
        Assert.Equal("base", (string?)data["withdrawn"]!["chain"]);
        Assert.Equal("paid", (string?)data["withdrawn"]!["reason"]);
    }

    public static TheoryData<string, string?, bool> QuotesNotFromTheRunningWallet => new()
    {
        // The store's recovery phrase was replaced: the address pays the old wallet.
        { "replaced", "wallet-of-store-1", true },
        // Shown before quotes carried a tag: nothing says which wallet the address pays.
        { "untagged", null, true },
        // The store runs no wallet at all.
        { "stopped", "wallet-of-store-1", false }
    };

    [Theory]
    [MemberData(nameof(QuotesNotFromTheRunningWallet))]
    public void A_quote_that_does_not_pay_the_running_wallet_is_withdrawn(string why, string? quoteTag, bool running)
    {
        var details = Details();
        details.Quote!.WalletTag = quoteTag;
        var runtime = running ? RunningStore1(why == "replaced" ? "wallet-of-store-1-new" : null) : new FakeSparkStoreRuntime();

        var (model, data) = Checkout(details, destination: "0xdep", runtime: runtime);

        Assert.Equal(JTokenType.Null, data["quote"]!.Type);
        Assert.Null(model.InvoiceBitcoinUrl);
        Assert.Null(model.InvoiceBitcoinUrlQR);
        // Named, so a page still holding it drops it and asks the running wallet for a fresh address — and not
        // explained to the payer as a part payment, which it is not.
        Assert.Equal("q1", (string?)data["withdrawn"]!["id"]);
        Assert.Equal("wallet", (string?)data["withdrawn"]!["reason"]);
    }

    [Fact]
    public void A_current_quote_is_not_reported_as_withdrawn()
    {
        var (_, data) = Checkout(Details(), destination: "0xdep");

        Assert.Equal(JTokenType.Null, data["withdrawn"]!.Type);
    }

    [Fact]
    public void The_checkout_component_lets_go_of_a_quote_the_invoice_withdrew()
    {
        // The component is the other half of the rule above, and it is script in a Razor view with no test runner of
        // its own: this pins the pieces it cannot work without. It once fell back to its own copy of a quote the
        // invoice had stopped offering — after a short payment settled that quote — and kept a payer sending to it.
        var view = File.ReadAllText(Path.Combine(
            RepoPaths.Plugin, "Views", "Shared", "Spark", "StablecoinCheckout.cshtml"));

        Assert.Contains("local.id !== this.withdrawnId", view);
        Assert.Contains("id !== this.localBasis", view);
        Assert.Contains("id=\"FlintStablecoinWithdrawn\"", view);
    }

    [Fact]
    public void The_checkout_component_discards_a_quote_answer_that_crossed_a_coin_switch()
    {
        // One component serves USDC and USDT, and a fetch still in flight when the payer switched between
        // them used to resolve into the other coin's quote stamped with this one's basis — a USDC address
        // shown under USDT labels, with the amount, QR and wallet link of the USDC quote. Script in a Razor
        // view has no test runner of its own, so this pins the pieces it cannot work without: the sequence
        // number that retires a stale answer on both the switch and the resolve, and the coin check on the
        // copy that is shown.
        var view = File.ReadAllText(Path.Combine(
            RepoPaths.Plugin, "Views", "Shared", "Spark", "StablecoinCheckout.cshtml"));

        // The switch retires whatever is in flight...
        Assert.Contains("'model.paymentMethodId' () {", view);
        Assert.Contains("this.requestSeq++", view);
        // ...the answer checks itself against the counter before it is allowed to land...
        Assert.Contains("const request = ++this.requestSeq", view);
        Assert.Contains("if (request !== this.requestSeq)", view);
        // ...and the local copy is only shown for this coin, whatever network it names.
        Assert.Contains("local.asset === this.asset", view);
    }

    [Fact]
    public void The_pay_in_wallet_link_accepts_only_the_eip681_request_as_its_href()
    {
        // The link is an href a payer may click, and the payment request is the provider's answer: on an
        // EVM chain it is EIP-681, elsewhere the bare deposit address, and nothing says a misbehaving
        // provider cannot answer "javascript:…" or "https://phish…". Containing a colon used to be the
        // only check, which turned either into an executable link. Starts-with is the whole contract.
        var view = File.ReadAllText(Path.Combine(
            RepoPaths.Plugin, "Views", "Shared", "Spark", "StablecoinCheckout.cshtml"));

        Assert.Contains("this.quote.paymentRequest.indexOf('ethereum:') === 0", view);
        Assert.DoesNotContain("indexOf(':') !== -1", view);
    }

    [Fact]
    public void The_checkout_qr_code_carries_the_payment_request_but_its_copy_button_only_the_deposit_address()
    {
        // The QR is the EIP-681 request so a scanning wallet fills in the amount. The clipboard must never be: the
        // URI names the token contract first, and pasted where only an address is read, the contract becomes the
        // recipient and the payment is gone.
        var view = File.ReadAllText(Path.Combine(
            RepoPaths.Plugin, "Views", "Shared", "Spark", "StablecoinCheckout.cshtml"));
        var qr = System.Text.RegularExpressions.Regex.Match(
            view, "<div class=\"qr-container[^>]*>\\s*<div>\\s*<qrcode[^>]*>", System.Text.RegularExpressions.RegexOptions.Singleline);

        Assert.True(qr.Success);
        Assert.Contains(":data-qr-value=\"quote.paymentRequest\"", qr.Value);
        Assert.Contains("<qrcode :value=\"quote.paymentRequest\"", qr.Value);
        Assert.Contains(":data-clipboard=\"quote.address\"", qr.Value);
        Assert.DoesNotContain(":data-clipboard=\"quote.paymentRequest\"", view);
    }

    [Fact]
    public void Before_a_network_is_picked_checkout_shows_the_picker_alone()
    {
        var details = Details();
        details.Quote = null;

        var (model, data) = Checkout(details, destination: null);

        Assert.Equal(JTokenType.Null, data["quote"]!.Type);
        Assert.Null(model.InvoiceBitcoinUrlQR);
    }

    [Fact]
    public void Checkout_offers_only_networks_it_can_show_and_stops_offering_an_address_before_the_provider_expiry()
    {
        var details = Details();
        details.Networks.Add(new StablecoinNetworkOption { Chain = "optimism", Name = "Optimism" });

        var (_, data) = Checkout(details, destination: "0xdep");

        Assert.Equal(["ethereum", "base"], data["networks"]!.Select(n => (string)n["chain"]!).ToArray());
        Assert.Null(data["networks"]![0]!["contract"]);
        Assert.Equal(
            StablecoinPayments.OfferedUntil(details.Quote!.ExpiresAt).ToUnixTimeSeconds(),
            (long)data["quote"]!["offeredUntil"]!);
        Assert.True(StablecoinPayments.OfferedUntil(details.Quote!.ExpiresAt) < details.Quote!.ExpiresAt);
    }

    [Fact]
    public void A_quote_past_its_offered_cutoff_is_withdrawn_without_showing_the_old_address()
    {
        // Stop offering shortly before the provider expiry, hiding the old address so a payer cannot copy or keep
        // sending to an address whose provider quote is about to close.
        var details = Details();
        details.Quote!.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(5); // cutoff is 25 seconds in the past

        var (model, data) = Checkout(details, destination: "0xdep");

        Assert.Equal(JTokenType.Null, data["quote"]!.Type);
        Assert.Null(model.InvoiceBitcoinUrl);
        Assert.Null(model.InvoiceBitcoinUrlQR);
        Assert.Equal("q1", (string?)data["withdrawn"]!["id"]);
        Assert.Equal("base", (string?)data["withdrawn"]!["chain"]);
        Assert.Equal("expired", (string?)data["withdrawn"]!["reason"]);
    }

    [Fact]
    public void The_checkout_hides_an_expired_address_and_leads_with_the_already_sent_reassurance()
    {
        // The expired branch must precede the quote branch so the old address is never rendered while expired, and
        // both the local-expiry and server-withdrawn branches must reassure a payer who has already sent before
        // offering a fresh quote.
        var view = File.ReadAllText(Path.Combine(
            RepoPaths.Plugin, "Views", "Shared", "Spark", "StablecoinCheckout.cshtml"));
        var expiredBranch = view.IndexOf("id=\"FlintStablecoinExpired\"", StringComparison.Ordinal);
        var quoteBranch = view.IndexOf("<template v-else-if=\"quote && !picking\">", StringComparison.Ordinal);

        Assert.True(expiredBranch >= 0);
        Assert.True(quoteBranch > expiredBranch, "the expired warning must be checked before the address is rendered");
        Assert.DoesNotContain("<p v-if=\"expired\"", view);
        Assert.Contains("Do not send anything to it.", view);
        Assert.Contains("data.withdrawn.reason === 'expired'", view);
        Assert.Contains("Exchange withdrawals can take", view);
        Assert.Contains("do not send to the old one", view);
        Assert.Contains("v-on:click=\"requestQuote\"", view);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(
            view, "Already sent it\\? Don't pay again — it can take a few minutes to show here\\.").Count);
        Assert.Contains("id=\"FlintStablecoinCountdown\"", view);
        Assert.Contains("{{ remainingTimeText }}", view);
        Assert.Contains("quoteDeadlineWall", view);
        Assert.Contains("document.addEventListener('visibilitychange'", view);
        Assert.Contains("window.addEventListener('pageshow'", view);
    }

    [Fact]
    public void Every_icon_the_checkout_names_is_served_from_the_plugin_and_is_inert()
    {
        // BTCPay serves each plugin's embedded Resources/** from its web root through an EmbeddedFileProvider over
        // the plugin's assembly; this asks the same provider for the same paths the checkout writes.
        var files = new Microsoft.Extensions.FileProviders.EmbeddedFileProvider(typeof(SparkPlugin).Assembly);
        var paths = StablecoinPayments.NetworkIconPaths.Values
            .Concat(StablecoinPayments.Assets.Select(StablecoinPayments.TokenIcon))
            .ToList();

        Assert.Equal(8 + 2, paths.Count);
        foreach (var path in paths)
        {
            var file = files.GetFileInfo(path);
            Assert.True(file.Exists, $"{path} is not embedded");
            using var reader = new StreamReader(file.CreateReadStream());
            var svg = reader.ReadToEnd();
            Assert.StartsWith("<svg", svg);
            Assert.DoesNotContain("<script", svg, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("href=\"http", svg, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal("Resources/img/networks/bsc.svg", StablecoinPayments.NetworkIcon("BSC"));
        Assert.Null(StablecoinPayments.NetworkIcon("optimism"));
    }

    [Fact]
    public void A_checkout_that_cannot_be_prepared_shows_the_method_as_unavailable_instead_of_throwing()
    {
        // The public checkout is BTCPay's request, and an exception from here would disable the plugin and restart
        // the server for anyone holding an invoice link.
        var (model, data) = Checkout(Details(), destination: "0xdep", url: new ThrowingUrlHelper());

        Assert.Equal(StablecoinCheckoutModelExtension.CheckoutBodyComponentName, model.CheckoutBodyComponentName);
        Assert.Empty(data["networks"]!);
        Assert.Null(data["quote"]);
        Assert.Null(model.InvoiceBitcoinUrl);
    }

    private sealed class ThrowingUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; } = new();
        public string? Action(UrlActionContext actionContext) => throw new InvalidOperationException("no router");
        public string? Content(string? contentPath) => throw new InvalidOperationException("no router");
        public bool IsLocalUrl(string? url) => false;
        public string? Link(string? routeName, object? values) => throw new InvalidOperationException("no router");
        public string? RouteUrl(UrlRouteContext routeContext) => throw new InvalidOperationException("no router");
    }

    [Fact]
    public void The_payment_link_is_the_quote_on_show_and_nothing_before_one()
    {
        var handler = Handler();
        var link = new StablecoinPaymentLinkExtension(handler);
        var details = Details();

        PaymentPrompt Prompt(string? destination, decimal netDue)
        {
            var invoice = new InvoiceEntity { Id = "invoice-1", Currency = "USD", StoreId = "store-1" };
            invoice.AddRate(new CurrencyPair("USDC", "USD"), 1m);
            invoice.SetPaymentPrompt(StablecoinPayments.Usdc.PaymentMethodId, new PaymentPrompt
            {
                Currency = "USDC",
                Divisibility = 6,
                Destination = destination,
                Details = JToken.FromObject(details, handler.Serializer)
            });
            invoice.NetDue = netDue;
            return invoice.GetPaymentPrompt(StablecoinPayments.Usdc.PaymentMethodId)!;
        }

        Assert.Equal(details.Quote!.PaymentRequest, link.GetPaymentLink(Prompt("0xdep", 10m), null));
        // Withdrawn by a part payment, as at checkout.
        Assert.Null(link.GetPaymentLink(Prompt("0xdep", 4m), null));
        // And by a replaced wallet: the link would pay the old one.
        details.Quote!.WalletTag = "wallet-of-store-1-old";
        Assert.Null(link.GetPaymentLink(Prompt("0xdep", 10m), null));
        // And once its offered window has ended: the link must not hand out an expired provider quote.
        details.Quote!.WalletTag = "wallet-of-store-1";
        details.Quote!.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(5);
        Assert.Null(link.GetPaymentLink(Prompt("0xdep", 10m), null));

        details.Quote = null;
        Assert.Null(link.GetPaymentLink(Prompt(null, 10m), null));
    }

    #endregion

    #region The quote endpoint

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_quote_that_fails_unexpectedly_answers_503_rather_than_throwing()
    {
        // Anonymous, and BTCPay turns an exception from plugin code into a disabled plugin and a restarted server.
        var harness = new StablecoinHarness(new FakeSparkStoreRuntime());
        harness.Invoices.FailLookupsWith = new InvalidOperationException("the database is down");
        var controller = new UIStablecoinCheckoutController(
            harness.Service, NullLogger<UIStablecoinCheckoutController>.Instance);

        var result = await controller.Quote("invoice-1", "USDC-FLINT", "base", Ct);

        var error = Assert.IsType<ObjectResult>(result);
        Assert.Equal(503, error.StatusCode);
    }

    [Fact]
    public async Task A_payer_who_went_away_is_answered_rather_than_thrown_at()
    {
        var harness = new StablecoinHarness(new FakeSparkStoreRuntime());
        harness.Invoices.FailLookupsWith = new OperationCanceledException();
        var controller = new UIStablecoinCheckoutController(
            harness.Service, NullLogger<UIStablecoinCheckoutController>.Instance);

        var result = await controller.Quote("invoice-1", "USDC-FLINT", "base", new CancellationToken(canceled: true));

        Assert.IsType<EmptyResult>(result);
    }

    [Fact]
    public async Task A_quote_expiring_at_the_end_of_the_calendar_is_answered_not_thrown()
    {
        // SparkSdkClient.FromUnixSeconds clamps an absurd provider expiry to the last representable second; the
        // checkout still has to compute its cutoff without overflowing on the anonymous endpoint, where an escaped
        // exception restarts the server.
        var sdk = new FakeSparkSdkClient { ReceiveQuoteExpiresAt = DateTimeOffset.MaxValue };
        var runtime = new FakeSparkStoreRuntime();
        runtime.Clients["store-1"] = sdk;
        var harness = new StablecoinHarness(runtime);
        harness.Invoices.Add("invoice-1", "store-1", 10m, (StablecoinPayments.Usdc, ["base"]));
        harness.Invoices.SetContracts("invoice-1", StablecoinPayments.Usdc, sdk.CrossChainReceiveRoutes);
        var controller = new UIStablecoinCheckoutController(
            harness.Service, NullLogger<UIStablecoinCheckoutController>.Instance);

        var result = await controller.Quote("invoice-1", "USDC-FLINT", "base", Ct);

        var ok = Assert.IsType<OkObjectResult>(result);
        var body = JObject.FromObject(ok.Value!);
        Assert.Equal(
            StablecoinPayments.OfferedUntil(DateTimeOffset.MaxValue).ToUnixTimeSeconds(),
            (long)body["quote"]!["offeredUntil"]!);
        Assert.True((long)body["quote"]!["offeredSecondsRemaining"]! > 0);
    }

    [Fact]
    public void The_time_a_quote_is_offered_for_saturates_at_the_start_of_the_calendar()
    {
        Assert.Equal(DateTimeOffset.MinValue, StablecoinPayments.OfferedUntil(DateTimeOffset.MinValue));
        Assert.Equal(DateTimeOffset.MinValue,
            StablecoinPayments.OfferedUntil(DateTimeOffset.MinValue + TimeSpan.FromSeconds(10)));
        // An offset that puts the local clock nearer the start than the instant is must not underflow either.
        var nearStart = new DateTimeOffset(DateTime.MinValue.AddHours(2), TimeSpan.Zero).ToOffset(TimeSpan.FromHours(-1.5));
        Assert.Equal(nearStart.UtcDateTime - StablecoinPayments.OfferSafetyMargin,
            StablecoinPayments.OfferedUntil(nearStart).UtcDateTime);

        var ordinary = new DateTimeOffset(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(ordinary - StablecoinPayments.OfferSafetyMargin, StablecoinPayments.OfferedUntil(ordinary));
        Assert.True(StablecoinPayments.IsOffered(ordinary, ordinary - StablecoinPayments.OfferSafetyMargin - TimeSpan.FromSeconds(1)));
        Assert.False(StablecoinPayments.IsOffered(ordinary, ordinary - StablecoinPayments.OfferSafetyMargin));
        Assert.Equal(30, StablecoinPayments.OfferedSecondsRemaining(ordinary, ordinary - StablecoinPayments.OfferSafetyMargin - TimeSpan.FromSeconds(30)));
        Assert.Equal(1, StablecoinPayments.OfferedSecondsRemaining(ordinary, ordinary - StablecoinPayments.OfferSafetyMargin - TimeSpan.FromMilliseconds(1)));
        Assert.Equal(0, StablecoinPayments.OfferedSecondsRemaining(ordinary, ordinary - StablecoinPayments.OfferSafetyMargin));
        Assert.Equal(0, StablecoinPayments.OfferedSecondsRemaining(ordinary, ordinary));
    }

    #endregion

    #region Rates

    /// <summary>
    /// A store's rules as BTCPay builds them for a store on a preferred exchange: its catch-all first, then every
    /// default rule on the server — here BTCPay's own recommendation and the plugin's, exactly as registered.
    /// </summary>
    private static RateRules StoreRules(string exchange, params DefaultRules[] defaults)
    {
        var collection = new DefaultRulesCollection(defaults.Length > 0
            ? defaults
            : [StablecoinRateRules.For(StablecoinPayments.Usdc), StablecoinRateRules.For(StablecoinPayments.Usdt),
                new DefaultRules.Recommendation("USD", "kraken") { Order = DefaultRules.HardcodedRecommendedExchangeOrder }]);
        return new StoreBlob.RateSettings { PreferredExchange = exchange }.GetRateRules(collection, 0m);
    }

    [Theory]
    [InlineData("USDC")]
    [InlineData("USDT")]
    public void A_dollar_invoice_asks_for_exactly_its_price(string symbol)
    {
        // The exact pair outranks the store's catch-all, so there is no bid/ask spread's worth of extra to pay.
        var rule = StoreRules("kraken").GetRuleFor(new CurrencyPair(symbol, "USD"));

        Assert.True(rule.Reevaluate());
        Assert.Equal(1m, rule.BidAsk!.Bid);
        Assert.Empty(rule.ExchangeRates);
    }

    [Fact]
    public void Any_other_fiat_is_crossed_through_bitcoin_at_dollar_parity()
    {
        var rule = StoreRules("kraken").GetRuleFor(new CurrencyPair("USDC", "EUR"));
        rule.ExchangeRates.SetRate("kraken", new CurrencyPair("BTC", "USD"), new BidAsk(100_000m));
        rule.ExchangeRates.SetRate("kraken", new CurrencyPair("BTC", "EUR"), new BidAsk(90_000m));

        Assert.True(rule.Reevaluate());
        Assert.Equal(0.9m, rule.BidAsk!.Bid);
    }

    [Fact]
    public void A_fiat_the_plugin_does_not_list_is_priced_by_the_stores_exchange()
    {
        var rule = StoreRules("coingecko").GetRuleFor(new CurrencyPair("USDT", "ISK"));

        Assert.Equal(["coingecko USDT_ISK"], rule.ExchangeRates.Select(r => $"{r.Exchange} {r.CurrencyPair}").ToArray());
    }

    [Theory]
    [InlineData("USDT")]
    [InlineData("USDC")]
    public void A_store_priced_in_a_stablecoin_on_an_exchange_without_btc_usd_still_gets_its_rate(string symbol)
    {
        // A store that never enabled USDC or USDT, pricing in USDT on Binance, which lists BTC/USDT and no BTC/USD.
        // The rules this plugin used to register included USDT_BTC = 1 / BTC_USD, which BTCPay takes as the inverse
        // of BTC_USDT ahead of the store's own catch-all: bitcoin priced at BTC_USD, and on Binance no rate at all.
        var pair = new CurrencyPair("BTC", symbol);

        var rule = StoreRules("binance").GetRuleFor(pair);
        Assert.Equal([$"binance {pair}"], rule.ExchangeRates.Select(r => $"{r.Exchange} {r.CurrencyPair}").ToArray());
        rule.ExchangeRates.SetRate("binance", pair, new BidAsk(100_050m));
        Assert.True(rule.Reevaluate());
        Assert.Equal(100_050m, rule.BidAsk!.Bid);

        var before = StoreRules("binance", new DefaultRules(
            [$"{symbol}_USD = 1", $"{symbol}_X = {symbol}_BTC * BTC_X", $"{symbol}_BTC = 1 / BTC_USD"])).GetRuleFor(pair);
        before.ExchangeRates.SetRate("binance", pair, new BidAsk(100_050m));
        Assert.False(before.Reevaluate());
    }

    [Fact]
    public void A_bitcoin_denominated_invoice_is_priced_at_the_stores_own_market_for_the_coin()
    {
        // No rule names USDT_BTC any more (it is BTC_USDT's inverse), so the store's catch-all prices it, and the
        // exchange's BTC/USDT market answers for its inverse.
        var rule = StoreRules("binance").GetRuleFor(new CurrencyPair("USDT", "BTC"));
        rule.ExchangeRates.SetRate("binance", new CurrencyPair("BTC", "USDT"), new BidAsk(100_000m));

        Assert.True(rule.Reevaluate());
        Assert.Equal(0.00001m, rule.BidAsk!.Bid);
    }

    [Fact]
    public void The_plugins_rules_are_exact_pairs_for_its_own_coins_and_nothing_else()
    {
        var lines = StablecoinPayments.Assets
            .SelectMany(asset => StablecoinRateRules.Lines(asset.Symbol, StablecoinRateRules.FiatCurrencies))
            .ToList();

        Assert.Contains("USDT_USD = 1;", lines);
        Assert.Contains("USDC_EUR = BTC_EUR / BTC_USD;", lines);
        Assert.Equal(2 * StablecoinRateRules.FiatCurrencies.Count, lines.Count);
        Assert.All(lines, line =>
        {
            var pair = line[..line.IndexOf(' ')];
            Assert.Matches("^(USDC|USDT)_[A-Z0-9]+$", pair);
            Assert.False(pair.EndsWith("_X", StringComparison.Ordinal), pair);
            Assert.NotEqual("USDC_BTC", pair);
            Assert.NotEqual("USDT_BTC", pair);
        });
        Assert.Equal(StablecoinRateRules.Order, StablecoinRateRules.For(StablecoinPayments.Usdt).Order);
    }

    #endregion
}

