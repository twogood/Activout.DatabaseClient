using System;
using System.Linq;
using Nelknet.LibSQL.Data.Exceptions;
using Nelknet.LibSQL.Data.Http;

namespace Activout.DatabaseClient.LibSql;

/// <summary>Decides whether a failed statement can be sent again without any risk of applying a write twice.</summary>
internal static class RetryPolicy
{
    private const int MisdirectedRequest = 421;

    // These read state that belongs to the connection, which a retry replaces.
    private static readonly string[] ConnectionStateFunctions = ["last_insert_rowid", "changes"];

    /// <param name="exception">The failure.</param>
    /// <param name="opened">Whether the connection was open, so that the statement may have been sent.</param>
    /// <param name="sql">The statement.</param>
    public static bool CanRetry(Exception exception, bool opened, string sql)
    {
        // The provider throws LibSQLConnectionException both when opening fails and when the connection is lost
        // during a statement. Only in the first case is it certain that the statement did not run.
        if (!opened) return exception is LibSQLConnectionException;
        if (ConnectionStateFunctions.Any(f => sql.Contains(f, StringComparison.OrdinalIgnoreCase))) return false;
        return exception switch
        {
            LibSQLHttpException e => e.StatusCode == MisdirectedRequest, // The server refused to handle the request.
            LibSQLConnectionException => IsSingleSelect(sql),
            _ => false,
        };
    }

    /// <summary>Whether the failure is the connection or the server failing, rather than the statement.</summary>
    /// <param name="exception">The failure.</param>
    /// <param name="opened">Whether the connection was open.</param>
    public static bool IsInterruption(Exception exception, bool opened) => exception switch
    {
        LibSQLConnectionException => true,
        LibSQLHttpException e => opened && e.StatusCode == MisdirectedRequest,
        _ => false,
    };

    /// <summary>
    /// Whether the text is one SELECT. Deliberately narrow: WITH can introduce a write, and a semicolon anywhere but
    /// at the end may separate statements.
    /// </summary>
    internal static bool IsSingleSelect(string sql)
    {
        const string select = "SELECT";
        var text = sql.AsSpan().Trim().TrimEnd(';');
        return text.StartsWith(select, StringComparison.OrdinalIgnoreCase) &&
               text.Length > select.Length && char.IsWhiteSpace(text[select.Length]) &&
               !text.Contains(';');
    }
}
