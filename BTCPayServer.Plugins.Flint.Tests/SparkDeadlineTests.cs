using System;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Flint.Sdk;
using Xunit;

namespace BTCPayServer.Plugins.Flint.Tests;

/// <summary>
/// The deadline's three answers: the call finished, the deadline passed, the caller asked to stop.
/// </summary>
/// <remarks>
/// The third is the one this file exists for. The wait used to answer cancellation as a timeout — null or
/// false, plus the caller's own timeout log — so a shutdown pass logged false timeouts and kept moving on to
/// its next store, starting fresh SDK calls against a token that was already cancelled. The rethrow sites in
/// <c>SparkService</c> and the pass scheduler were written for the propagation this pins: without it they were
/// dead code.
/// </remarks>
public class SparkDeadlineTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    /// <summary>A call that never answers, as an uncancellable SDK call that hangs would present itself.</summary>
    private static Task<TResult> Never<TResult>() => new TaskCompletionSource<TResult>().Task;

    [Fact]
    public async Task A_call_that_finishes_within_the_deadline_answers_with_its_result()
    {
        var answered = await SparkDeadline.OrNullAsync(
            Task.FromResult("answer"),
            Deadline,
            () => throw new Xunit.Sdk.XunitException("a completed call must not report a timeout"),
            CancellationToken.None);

        Assert.Equal("answer", answered);
    }

    [Fact]
    public async Task A_call_that_exceeds_the_deadline_answers_null_and_reports_the_timeout()
    {
        var reported = false;

        var answered = await SparkDeadline.OrNullAsync(
            Never<string>(),
            TimeSpan.FromMilliseconds(10),
            () => reported = true,
            CancellationToken.None);

        Assert.Null(answered);
        Assert.True(reported);
    }

    [Fact]
    public async Task A_call_abandoned_by_cancellation_throws_rather_than_answering_a_timeout()
    {
        // The token fires well inside the deadline, as a shutdown would: the wait must end in the
        // cancellation, not in the timeout's null after thirty seconds of a token already cancelled.
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var reported = false;

        var oce = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SparkDeadline.OrNullAsync(
                Never<string>(),
                Deadline,
                () => reported = true,
                cts.Token));

        Assert.Equal(cts.Token, oce.CancellationToken);
        Assert.False(reported, "cancellation must not be reported as a timeout");
    }

    [Fact]
    public async Task An_already_cancelled_caller_throws_without_waiting_out_the_deadline()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var reported = false;

        var oce = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SparkDeadline.OrTimeoutAsync(
                Never<bool>(),
                Deadline,
                () => reported = true,
                cts.Token));

        Assert.Equal(cts.Token, oce.CancellationToken);
        Assert.False(reported, "cancellation must not be reported as a timeout");
    }

    [Fact]
    public async Task The_non_generic_variant_reports_a_timeout_as_false()
    {
        var reported = false;

        var finished = await SparkDeadline.OrTimeoutAsync(
            Never<bool>(),
            TimeSpan.FromMilliseconds(10),
            () => reported = true,
            CancellationToken.None);

        Assert.False(finished);
        Assert.True(reported);
    }

    [Fact]
    public async Task The_non_generic_variant_answers_true_when_the_call_finishes()
    {
        var finished = await SparkDeadline.OrTimeoutAsync(
            Task.CompletedTask,
            Deadline,
            () => throw new Xunit.Sdk.XunitException("a completed call must not report a timeout"),
            CancellationToken.None);

        Assert.True(finished);
    }

    [Fact]
    public async Task A_call_that_faults_within_the_deadline_propagates_its_exception()
    {
        var reported = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SparkDeadline.OrNullAsync(
                Task.FromException<string>(new InvalidOperationException("the call itself failed")),
                Deadline,
                () => reported = true,
                CancellationToken.None));

        Assert.False(reported, "a faulted call is the call's own failure, not a timeout");
    }
}
