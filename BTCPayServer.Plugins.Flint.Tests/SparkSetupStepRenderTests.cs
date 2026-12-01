using System;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Flint.Models;
using BTCPayServer.Plugins.Flint.Services;
using BTCPayServer.Plugins.Flint.Tests.Fakes;
using Xunit;

namespace BTCPayServer.Plugins.Flint.Tests;

/// <summary>
/// The form-field names the two setup-step partials emit, rendered out of the compiled plugin assembly.
/// </summary>
/// <remarks>
/// <para>
/// Both partials post inside the seed form, and the action binds a plain <c>SparkSetupViewModel vm</c>\n/// parameter: a field binds only when the partial emits exactly the property's name. The partials hold the\n/// view model in a local (<c>Model as SparkSetupViewModel</c>) because an extension partial must tolerate\n/// any model, and <c>asp-for</c> against a local names the field after the whole expression —\n/// <c>setup.EnableSweeping</c> — which nothing binds. That exact slip shipped: a merchant who ticked\n/// auto-sweep in setup posted a field the action never read, and left with sweeping off and no error. The\n/// names are written out in the markup now, and this file pins them to the properties they must reach.\n/// </para>
/// <para>
/// Each render runs the real compiled page with the real tag-helper machinery behind it, so what is\n/// asserted is what a browser would post, not a transcription of the markup.\n/// </para>
/// </remarks>
public class SparkSetupStepRenderTests
{
    [Fact]
    public async Task The_sweep_step_emits_field_names_the_setup_action_binds()
    {
        var html = await SetupTabViewRenderer.RenderSetupStepAsync(
            SetupTabViewRenderer.SweepSetupStepItemPath,
            new SparkSetupViewModel { EnableSweeping = true, SweepBalanceThresholdSats = 123_456 });

        Assert.Contains("name=\"EnableSweeping\"", html);
        Assert.Contains("checked=\"checked\"", html);
        Assert.Contains("name=\"SweepBalanceThresholdSats\"", html);
        Assert.Contains("value=\"123456\"", html);
        Assert.Contains("data-valmsg-for=\"SweepBalanceThresholdSats\"", html);

        // The old shape, named after the local: the action's `vm` parameter binds neither of these.
        Assert.DoesNotContain("setup.EnableSweeping", html, StringComparison.Ordinal);
        Assert.DoesNotContain("setup.SweepBalanceThresholdSats", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unticked_sweep_opt_in_posts_false_rather_than_nothing()
    {
        var html = await SetupTabViewRenderer.RenderSetupStepAsync(
            SetupTabViewRenderer.SweepSetupStepItemPath,
            new SparkSetupViewModel { EnableSweeping = false });

        // The hidden companion is what makes an unticked checkbox post `false` instead of leaving the
        // property absent — absent binds to the default too, but the companion is the standard shape and
        // what a test reading the form's contract should see.
        Assert.Contains("name=\"EnableSweeping\" type=\"hidden\" value=\"false\"", html);
        Assert.DoesNotContain("checked", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_stablecoin_step_emits_field_names_the_setup_action_binds()
    {
        var html = await SetupTabViewRenderer.RenderSetupStepAsync(
            SetupTabViewRenderer.StablecoinSetupStepItemPath,
            new SparkSetupViewModel { EnableStablecoins = true },
            new StablecoinHarness(new FakeSparkStoreRuntime()).Service);

        Assert.Contains("name=\"EnableStablecoins\"", html);
        Assert.Contains("checked=\"checked\"", html);
        Assert.Contains("name=\"EnableStablecoins\" type=\"hidden\" value=\"false\"", html);
        Assert.DoesNotContain("setup.EnableStablecoins", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sweep_step_offered_any_other_model_renders_the_fallback_without_throwing()
    {
        // The extension partial tolerates any model, as every extension partial must: a wrong model is a
        // paragraph pointing at the status page, not an exception on a merchant's page.
        var html = await SetupTabViewRenderer.RenderSetupStepAsync(
            SetupTabViewRenderer.SweepSetupStepItemPath,
            "not a setup view model");

        Assert.Contains("Finish step 1", html);
        Assert.DoesNotContain("name=\"EnableSweeping\"", html);
    }

    [Fact]
    public async Task A_configured_store_sees_the_link_to_the_sweep_page_instead_of_the_inputs()
    {
        var html = await SetupTabViewRenderer.RenderSetupStepAsync(
            SetupTabViewRenderer.SweepSetupStepItemPath,
            new SparkSetupViewModel { AlreadyConfigured = true, StoreId = "store-1" });

        Assert.Contains("Configure sweeping", html);
        Assert.DoesNotContain("name=\"EnableSweeping\"", html);
    }
}
