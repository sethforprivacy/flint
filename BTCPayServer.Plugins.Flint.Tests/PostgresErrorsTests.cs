using System;
using System.IO;
using BTCPayServer.Plugins.Flint.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace BTCPayServer.Plugins.Flint.Tests;

/// <summary>
/// What "a colliding insert" means to the plugin's EF stores, and what it does not.
/// </summary>
/// <remarks>
/// <see cref="EfOutgoingPaymentStore.RegisterAttemptAsync"/> used to swallow every <see cref="DbUpdateException"/>\n/// as if it were the one race the insert can lose — the unique violation — and then synthesize an in-memory\n/// record with <c>ReportedAt = null</c>. A transient failure (a dropped connection, a lock timeout, a full\n/// disk) read exactly like a recorded attempt, the payment went out, and a second payout naming the same\n/// BOLT11 was never refused. The filter is the seam that decides which failures fall through to that\n/// synthesis, so it is pinned on its own: driving a real transient failure out of a healthy Postgres is not\n/// a thing a test can do honestly.
/// </remarks>
public class PostgresErrorsTests
{
    private static PostgresException PostgresError(string sqlState) =>
        new("an error", "ERROR", "ERROR", sqlState);

    [Theory]
    [InlineData(PostgresErrorCodes.UniqueViolation)]
    public void A_unique_violation_is_recognized_at_every_depth_of_the_chain(string sqlState)
    {
        var bare = PostgresError(sqlState);
        Assert.True(PostgresErrors.IsUniqueViolation(bare));

        // EF wraps the driver's exception, and retry-on-failure can wrap EF's in turn.
        var wrappedOnce = new DbUpdateException("the save failed", PostgresError(sqlState));
        Assert.True(PostgresErrors.IsUniqueViolation(wrappedOnce));

        var wrappedTwice = new DbUpdateException("the retry failed", wrappedOnce);
        Assert.True(PostgresErrors.IsUniqueViolation(wrappedTwice));
    }

    [Theory]
    // lock_not_available: a lock timeout, the classic transient write failure.
    [InlineData(PostgresErrorCodes.LockNotAvailable)]
    // A non-error code, so a mismatched constant cannot pass as a real failure.
    [InlineData(PostgresErrorCodes.SuccessfulCompletion)]
    public void Any_other_postgres_failure_is_not_a_unique_violation(string sqlState)
    {
        var wrapped = new DbUpdateException("the save failed", PostgresError(sqlState));
        Assert.False(PostgresErrors.IsUniqueViolation(wrapped));
    }

    [Fact]
    public void A_non_postgres_failure_is_not_a_unique_violation()
    {
        var wrapped = new DbUpdateException("the save failed", new IOException("disk full"));
        Assert.False(PostgresErrors.IsUniqueViolation(wrapped));

        Assert.False(PostgresErrors.IsUniqueViolation(new IOException("the network went away")));
    }

    [Fact]
    public void A_unique_violation_deeper_in_a_chain_of_other_failures_is_still_recognized()
    {
        // The provider exception is the innermost thing EF hands back; nothing may have to be first.
        var wrapped = new DbUpdateException(
            "the save failed",
            new InvalidOperationException("wrapped by the retry strategy", PostgresError(PostgresErrorCodes.UniqueViolation)));
        Assert.True(PostgresErrors.IsUniqueViolation(wrapped));
    }
}
