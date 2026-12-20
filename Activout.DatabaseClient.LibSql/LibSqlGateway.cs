using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Activout.DatabaseClient.Dapper;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nelknet.LibSQL.Data;
using Nelknet.LibSQL.Data.Exceptions;

namespace Activout.DatabaseClient.LibSql;

/// <summary>
/// An <see cref="IDatabaseGateway"/> for libSQL (Bunny Database, Turso).
/// </summary>
/// <remarks>
/// Commands are built with plain ADO.NET, because Dapper removes the <c>@</c> from parameter names and the libSQL
/// provider needs it. Dapper only maps the rows. Values are stored in SQLite-friendly forms:
/// <see cref="Guid"/> as text, <see cref="DateTime"/> as UTC text in
/// <see cref="SqliteTypeHandlers.DateTimeFormat"/>, <see cref="bool"/> as 0/1 and enums by name. To read Guid and
/// DateTime values back, call <see cref="SqliteTypeHandlers.Register"/> once at startup.
/// <para>
/// Short interruptions of a remote database are retried on a new connection, but only when that cannot apply a write
/// twice: when the connection could not be opened, when the server refused the request with 421 Misdirected Request,
/// and when the connection was lost during a single SELECT. Nothing is retried during a transaction.
/// </para>
/// <para>
/// Given a logger, the gateway logs each failed attempt with how long it took and how busy the thread pool was, since
/// the provider blocks a thread while it opens a connection. It also logs opens that take a second or more, and every
/// open at Debug level.
/// </para>
/// </remarks>
public class LibSqlGateway : IDatabaseGateway
{
    private static readonly TimeSpan[] DefaultRetryDelays = [TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1)];
    private static readonly TimeSpan SlowOpen = TimeSpan.FromSeconds(1);

    // By connection, because several gateways can share one and a retry replaces it for all of them.
    private static readonly ConditionalWeakTable<DbConnection, DbTransaction> Transactions = new();

    private readonly DbConnection _connection;
    private readonly IReadOnlyList<TimeSpan> _retryDelays;
    private readonly ILogger _logger;

    /// <summary>Creates the gateway. The connection is opened when first used.</summary>
    /// <param name="connection">A libSQL connection. Use <c>Data Source=:memory:</c> in tests.</param>
    public LibSqlGateway(DbConnection connection) : this(connection, DefaultRetryDelays)
    {
    }

    /// <summary>Creates the gateway with its own retry delays. The connection is opened when first used.</summary>
    /// <param name="connection">A libSQL connection. Use <c>Data Source=:memory:</c> in tests.</param>
    /// <param name="retryDelays">
    /// How long to wait before each retry; their number is the number of retries. Empty turns retries off. The default
    /// is 200 ms and 1 s.
    /// </param>
    public LibSqlGateway(DbConnection connection, IReadOnlyList<TimeSpan> retryDelays) : this(connection, retryDelays, null)
    {
    }

    /// <summary>Creates the gateway with a logger. The connection is opened when first used.</summary>
    /// <param name="connection">A libSQL connection. Use <c>Data Source=:memory:</c> in tests.</param>
    /// <param name="logger">Where to log slow opens, failures and retries.</param>
    public LibSqlGateway(DbConnection connection, ILogger logger) : this(connection, DefaultRetryDelays, logger)
    {
    }

    /// <summary>Creates the gateway with its own retry delays and a logger. The connection is opened when first used.</summary>
    /// <param name="connection">A libSQL connection. Use <c>Data Source=:memory:</c> in tests.</param>
    /// <param name="retryDelays">
    /// How long to wait before each retry; their number is the number of retries. Empty turns retries off.
    /// </param>
    /// <param name="logger">Where to log slow opens, failures and retries; null logs nothing.</param>
    public LibSqlGateway(DbConnection connection, IReadOnlyList<TimeSpan> retryDelays, ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(retryDelays);
        _connection = connection;
        _retryDelays = retryDelays;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    public IDbTransaction BeginTransaction(IsolationLevel isolationLevel)
    {
        for (var attempt = 0; _connection.State != ConnectionState.Open; attempt++)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                _connection.Open();
                LogOpened(started);
            }
            catch (LibSQLConnectionException e) when (Retry(e, opened: false, started, attempt, statement: null))
            {
                Thread.Sleep(_retryDelays[attempt]);
            }
        }

        var transaction = _connection.BeginTransaction(isolationLevel);
        Transactions.AddOrUpdate(_connection, transaction);
        return transaction;
    }

    /// <inheritdoc />
    public Task<int> ExecuteAsync(SqlStatement statement) => WithRetries(statement, async () =>
    {
        await using var command = CreateCommand(statement);
        return await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    });

    /// <inheritdoc />
    public Task<IEnumerable<object>> QueryAsync(SqlStatement statement) => QueryAsync(statement, int.MaxValue);

    /// <inheritdoc />
    public async Task<object?> QueryFirstOrDefaultAsync(SqlStatement statement)
    {
        return (await QueryAsync(statement, 1).ConfigureAwait(false)).FirstOrDefault();
    }

    /// <summary>Converts a parameter value to the form it is stored in.</summary>
    /// <param name="value">The value.</param>
    public static object ToDatabase(object? value) => value switch
    {
        null => DBNull.Value,
        Guid g => SqliteTypeHandlers.ToText(g),
        DateTime d => SqliteTypeHandlers.ToText(d),
        bool b => b ? 1L : 0L,
        Enum e => e.ToString(),
        _ => value,
    };

    /// <summary>Opens the connection if needed and runs the action. See <see cref="RetryPolicy"/> for what is retried.</summary>
    private async Task<T> WithRetries<T>(SqlStatement statement, Func<Task<T>> action)
    {
        for (var attempt = 0;; attempt++)
        {
            var opened = _connection.State == ConnectionState.Open;
            var started = Stopwatch.GetTimestamp();
            try
            {
                if (!opened)
                {
                    await _connection.OpenAsync().ConfigureAwait(false);
                    LogOpened(started);
                }

                opened = true;
                return await action().ConfigureAwait(false);
            }
            catch (LibSQLException e) when (Retry(e, opened, started, attempt, statement))
            {
                // The provider ties a connection to one stream on the server; only a new connection gets a new one.
                if (opened) await _connection.CloseAsync().ConfigureAwait(false);
                await Task.Delay(_retryDelays[attempt]).ConfigureAwait(false);
                // Another gateway may have begun a transaction on the connection in the meantime.
                if (InTransaction(statement))
                {
                    Log(() => _logger.LogError(e,
                        "{What} failed on attempt {Attempt} of {Attempts}, not retried: a transaction began on the connection during the delay",
                        opened ? "A statement on the libSQL connection" : "Opening the libSQL connection",
                        attempt + 1, _retryDelays.Count + 1));
                    throw;
                }
            }
        }
    }

    private void LogOpened(long started) => Log(() =>
    {
        var elapsed = Stopwatch.GetElapsedTime(started);
        if (elapsed >= SlowOpen)
        {
            ThreadPool.GetMinThreads(out var minThreads, out _);
            _logger.LogWarning(
                "Opening the libSQL connection took {ElapsedMs} ms (thread pool: {ThreadCount} threads, minimum {MinThreads}, {QueuedItems} queued)",
                (long)elapsed.TotalMilliseconds, ThreadPool.ThreadCount, minThreads, ThreadPool.PendingWorkItemCount);
        }
        else
        {
            _logger.LogDebug("Opened the libSQL connection in {ElapsedMs} ms", (long)elapsed.TotalMilliseconds);
        }
    });

    // Diagnostics must not change the outcome: a logger that throws in an exception filter would cancel a retry.
    private static void Log(Action log)
    {
        try
        {
            log();
        }
        catch (Exception)
        {
            // Nowhere left to report it.
        }
    }

    // Decides whether to retry a failure, and logs it if it was an interruption rather than, say, an SQL error. The
    // statement is null when beginning a transaction.
    private bool Retry(LibSQLException e, bool opened, long started, int attempt, SqlStatement? statement)
    {
        var retry = attempt < _retryDelays.Count && (statement is null
            ? e is LibSQLConnectionException
            : !InTransaction(statement) && RetryPolicy.CanRetry(e, opened, statement.Sql));
        if (!RetryPolicy.IsInterruption(e, opened)) return retry;

        Log(() =>
        {
            ThreadPool.GetMinThreads(out var minThreads, out _);
            var what = opened ? "A statement on the libSQL connection" : "Opening the libSQL connection";
            var elapsedMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (retry)
                _logger.LogWarning(e,
                    "{What} failed after {ElapsedMs} ms on attempt {Attempt} of {Attempts}, retrying in {DelayMs} ms (thread pool: {ThreadCount} threads, minimum {MinThreads}, {QueuedItems} queued)",
                    what, elapsedMs, attempt + 1, _retryDelays.Count + 1, (long)_retryDelays[attempt].TotalMilliseconds,
                    ThreadPool.ThreadCount, minThreads, ThreadPool.PendingWorkItemCount);
            else
                _logger.LogError(e,
                    "{What} failed after {ElapsedMs} ms on attempt {Attempt} of {Attempts}, not retried (thread pool: {ThreadCount} threads, minimum {MinThreads}, {QueuedItems} queued)",
                    what, elapsedMs, attempt + 1, _retryDelays.Count + 1,
                    ThreadPool.ThreadCount, minThreads, ThreadPool.PendingWorkItemCount);
        });
        return retry;
    }

    // A statement runs inside the connection's transaction even if the caller did not pass the transaction along.
    private bool InTransaction(SqlStatement statement) =>
        statement.Transaction is not null ||
        (Transactions.TryGetValue(_connection, out var transaction) && transaction is LibSQLTransaction { IsCompleted: false });

    private DbCommand CreateCommand(SqlStatement statement)
    {
        var command = _connection.CreateCommand();
        command.CommandText = statement.Sql;
        command.Transaction = (DbTransaction?)statement.Transaction;
        foreach (var parameter in statement.Parameters)
        {
            var p = command.CreateParameter();
            p.ParameterName = "@" + parameter.Name.TrimStart('@');
            p.Value = ToDatabase(parameter.Value);
            command.Parameters.Add(p);
        }

        return command;
    }

    private Task<IEnumerable<object>> QueryAsync(SqlStatement statement, int maxRows) =>
        WithRetries(statement, () => RunQuery(statement, maxRows));

    private async Task<IEnumerable<object>> RunQuery(SqlStatement statement, int maxRows)
    {
        await using var command = CreateCommand(statement);
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        // Rows are buffered and mapped from there: the libSQL provider's reader does not support the schema calls
        // Dapper makes while a result is being read.
        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        var rows = new List<object[]>();
        while (rows.Count < maxRows && await reader.ReadAsync().ConfigureAwait(false))
        {
            var row = new object[names.Length];
            for (var i = 0; i < names.Length; i++) row[i] = reader.IsDBNull(i) ? DBNull.Value : reader.GetValue(i);
            rows.Add(row);
        }

        // Enums are stored as their names, but Dapper maps a scalar enum with Enum.ToObject, which rejects text.
        var type = Nullable.GetUnderlyingType(statement.EffectiveType) ?? statement.EffectiveType;
        if (type.IsEnum)
            foreach (var row in rows)
                if (row is [string name, ..])
                    row[0] = Enum.Parse(type, name, ignoreCase: true);

        await using var buffered = new BufferedDataReader(names, rows);
        return buffered.Parse(statement.EffectiveType).ToList();
    }
}
