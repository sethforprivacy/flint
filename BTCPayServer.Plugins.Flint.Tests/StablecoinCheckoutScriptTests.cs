using System.Diagnostics;
using System.Text.RegularExpressions;
using BTCPayServer.Plugins.Flint.Tests.Fakes;
using Xunit;

namespace BTCPayServer.Plugins.Flint.Tests;

/// <summary>
/// Runs the real checkout component script in Node with a fake monotonic clock and a skewed wall clock.
/// </summary>
/// <remarks>
/// The component's safety rule is browser script, not C#: string-matching the Razor view cannot prove that a slow
/// or fast payer clock does not keep an expired address on screen or hide a live one. This executes the script from
/// the view itself (with its Razor literals stubbed) under Node when Node is available.
/// </remarks>
public class StablecoinCheckoutScriptTests
{
    [Fact]
    public void Countdown_is_monotonic_refetches_status_once_at_cutoff_and_ignores_wall_clock_skew()
    {
        var node = FindNode();
        Assert.SkipUnless(node is not null, "Node is needed to execute the checkout component script.");

        var view = File.ReadAllText(Path.Combine(
            RepoPaths.Plugin, "Views", "Shared", "Spark", "StablecoinCheckout.cshtml"));
        var script = Regex.Match(view, @"<script>\s*(\(function \(\) \{.*?\}\)\(\);)\s*</script>",
            RegexOptions.Singleline);
        Assert.True(script.Success, "the checkout component script was not found in the view");
        var component = script.Groups[1].Value.Replace(
            "@Safe.Json(StablecoinCheckoutModelExtension.ModelKey)", "\"flintStablecoin\"");
        component = Regex.Replace(component, @"@Safe\.Json\([^)]*\)", "\"stub\"");

        var dir = Path.Combine(Path.GetTempPath(), "flint-checkout-script-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var componentPath = Path.Combine(dir, "component.js");
            var harnessPath = Path.Combine(dir, "harness.js");
            File.WriteAllText(componentPath, component);
            File.WriteAllText(harnessPath, Harness);

            var psi = new ProcessStartInfo(node!)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add(harnessPath);
            psi.ArgumentList.Add(componentPath);
            using var process = Process.Start(psi)!;
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(15_000), "Node harness timed out");
            Assert.True(process.ExitCode == 0, $"Node harness failed ({process.ExitCode}):\n{stdout}\n{stderr}");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private static string? FindNode()
    {
        var name = OperatingSystem.IsWindows() ? "node.exe" : "node";
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private const string Harness = """
        const fs = require('fs');
        const vm = require('vm');
        const assert = (condition, message) => { if (!condition) throw new Error(message); };

        let definition;
        let monotonic = 0;
        let wall = 1700000000000;
        let fetchCount = 0;
        const timers = [];
        const listeners = {};
        const listenerStore = {
            addEventListener(name, fn) { (listeners[name] = listeners[name] || []).push(fn); },
            removeEventListener(name, fn) {
                listeners[name] = (listeners[name] || []).filter(x => x !== fn);
            }
        };
        const context = {
            Vue: { component: (_name, d) => { definition = d; } },
            VueQrcode: {},
            Date: { now: () => wall },
            performance: { now: () => monotonic },
            document: listenerStore,
            window: listenerStore,
            setInterval: (fn, ms) => { timers.push({ fn, ms }); return timers.length; },
            clearInterval: () => {},
            console
        };
        vm.createContext(context);
        vm.runInContext(fs.readFileSync(process.argv[2], 'utf8'), context);
        assert(definition, 'the component was not registered with Vue');

        function makeInstance(model) {
            const inst = {
                model,
                $root: { fetchData() { fetchCount++; return Promise.resolve(); } }
            };
            Object.assign(inst, definition.data.call(inst));
            for (const [name, fn] of Object.entries(definition.methods || {}))
                inst[name] = fn.bind(inst);
            for (const [name, fn] of Object.entries(definition.computed || {}))
                Object.defineProperty(inst, name, { get: fn.bind(inst), configurable: true });
            if (definition.created)
                definition.created.call(inst);
            return inst;
        }

        const quote = {
            id: 'q1', chain: 'base', asset: 'USDC',
            // Absolute offeredUntil is deliberately unrelated to the fake clock; the component must use
            // offeredSecondsRemaining anchored to both clocks, not offeredUntil against the wall clock.
            offeredUntil: 999999999,
            offeredSecondsRemaining: 89
        };
        const model = {
            paymentMethodId: 'USDC-FLINT',
            flintStablecoin: {
                asset: 'USDC',
                networks: [{ chain: 'base', name: 'Base' }],
                quote,
                withdrawn: null,
                quoteUrl: '/quote',
                statusUrl: '/status'
            }
        };

        // A wall clock that is simply set wrong cancels out of the elapsed-time comparison.
        for (const offset of [-300000, 300000]) {
            wall = 1700000000000 + offset;
            monotonic = 0;
            fetchCount = 0;
            const wrong = makeInstance({ ...model, flintStablecoin: { ...model.flintStablecoin, quote: { ...quote, id: 'q-wrong-' + offset } } });
            wrong.chain = 'base';
            assert(wrong.remainingSeconds === 89, 'wrong wall clock changed seconds: ' + wrong.remainingSeconds);
            assert(!wrong.expired, 'wrong wall clock expired a live quote');
            monotonic = 88000;
            wall += 88000;
            wrong.monotonicNow = monotonic;
            wrong.wallNow = wall;
            assert(wrong.remainingSeconds === 1, 'wrong wall clock altered countdown: ' + wrong.remainingSeconds);
            assert(!wrong.expired, 'wrong wall clock expired before cutoff');
            monotonic = 89000;
            wall += 1000;
            wrong.monotonicNow = monotonic;
            wrong.wallNow = wall;
            assert(wrong.expired, 'quote did not expire at cutoff');
            assert(wrong.remainingSeconds === 0, 'remaining not zero at cutoff: ' + wrong.remainingSeconds);
            wrong.refreshStatusAtCutoff();
            wrong.refreshStatusAtCutoff();
            assert(fetchCount === 1, 'status refetch count at cutoff: ' + fetchCount);
        }

        // Mounted starts a 250ms timer; its first tick at the cutoff hides the address and refetches once.
        wall = 1700000000000;
        monotonic = 0;
        fetchCount = 0;
        timers.length = 0;
        const timerInstance = makeInstance({ ...model, flintStablecoin: { ...model.flintStablecoin, quote: { ...quote, id: 'q-timer' } } });
        timerInstance.chain = 'base';
        definition.mounted.call(timerInstance);
        assert(timers.length === 1 && timers[0].ms === 250, 'timer cadence: ' + JSON.stringify(timers.map(t => t.ms)));
        monotonic = 89000;
        wall += 89000;
        timers[0].fn();
        assert(timerInstance.expired, 'timer did not expire the quote');
        assert(timerInstance.remainingSeconds === 0, 'timer remaining: ' + timerInstance.remainingSeconds);
        assert(fetchCount === 1, 'timer refetch count: ' + fetchCount);

        // Phone sleep: performance.now() can pause while wall time advances. After 20s awake and 5 minutes
        // asleep the quote is past its cutoff; waking the page (visibilitychange/pageshow) must expire it and
        // refetch status once, without waiting for a throttled timer.
        wall = 1700000000000;
        monotonic = 0;
        fetchCount = 0;
        timers.length = 0;
        for (const name of Object.keys(listeners)) listeners[name] = [];
        const sleep = makeInstance({ ...model, flintStablecoin: { ...model.flintStablecoin, quote: { ...quote, id: 'q-sleep' } } });
        sleep.chain = 'base';
        definition.mounted.call(sleep);
        monotonic = 20000;
        wall += 20000;
        timers[0].fn();
        assert(sleep.remainingSeconds === 69, 'awake seconds wrong: ' + sleep.remainingSeconds);
        assert(!sleep.expired, 'expired while awake');
        // Five minutes of phone sleep: the monotonic clock is frozen, wall time moves on.
        wall += 300000;
        for (const fn of listeners.visibilitychange || []) fn();
        assert(sleep.expired, 'sleeping phone left the quote live');
        assert(sleep.remainingSeconds === 0, 'sleeping phone remaining: ' + sleep.remainingSeconds);
        assert(fetchCount === 1, 'wake refetch count: ' + fetchCount);
        // pageshow and the next (now throttled) timer tick must not refetch again for the same quote.
        for (const fn of listeners.pageshow || []) fn();
        timers[0].fn();
        assert(fetchCount === 1, 'wake refetched more than once: ' + fetchCount);
        """;
}
