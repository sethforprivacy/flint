using System;
using Npgsql;

namespace BTCPayServer.Plugins.Flint.Data;

/// <summary>
/// The Postgres error shapes the plugin's stores match on, gathered so the two stores that need the same
/// check cannot drift on what "a colliding insert" means.
/// </summary>
internal static class PostgresErrors
{
    /// <summary>
    /// Whether the exception chain carries a SQLSTATE 23505 <c>unique_violation</c> — a colliding insert,
    /// as opposed to any other failure a save can raise.
    /// </summary>
    /// <remarks>
    /// The chain is walked rather than only the innermost exception checked, because EF wraps the driver's
    /// exception and retry-on-failure can wrap EF's. Matched on the code, never the message: the message is
    /// localised by the server's <c>lc_messages</c> and would make this behave differently on a non-English
    /// database. A store that needs a <em>specific</em> collision matches by constraint name as well — see
    /// <see cref="EfUnilateralExitRecordStore"/> — and does not use this.
    /// </remarks>
    internal static bool IsUniqueViolation(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
                return true;
        }

        return false;
    }
}
