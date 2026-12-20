# Activout Database Client - libSQL backend

An `IDatabaseGateway` for [libSQL](https://github.com/tursodatabase/libsql) databases such as
[Bunny Database](https://bunny.net/database/) and Turso, built on
[Nelknet.LibSQL.Data](https://www.nuget.org/packages/Nelknet.LibSQL.Data). Nelknet bundles the libSQL engine, so tests
can use an in-memory database with the same provider as production (see [Local databases](#local-databases)).

```C#
SqliteTypeHandlers.Register(); // once at startup, so Guid and DateTime can be read back
var connection = new LibSQLConnection(connectionString);
var userDao = new DatabaseClientBuilder()
    .With(new LibSqlGateway(connection))
    .Build<IUserDao>();
```

`DapperGateway` cannot be used with the libSQL provider, because Dapper removes the `@` from parameter names and the
provider needs it. `LibSqlGateway` builds commands with plain ADO.NET and uses Dapper only to map rows.

Values are stored in SQLite-friendly forms: `Guid` as text, `DateTime` as UTC text (`yyyy-MM-dd HH:mm:ss.fff`),
`bool` as 0/1 and enums by name.

`SqliteTypeHandlers` (from `Activout.DatabaseClient.Dapper`) lets Dapper read `Guid` and `DateTime` values stored as
text. Dapper's type handlers are global, so it also applies to any `DapperGateway` in the process: values stored as
text are parsed, and native `Guid` and `DateTime` values from other databases are returned unchanged.

A statement that returns rows, such as `INSERT ... RETURNING`, must be a `[SqlQuery]`. As a `[SqlUpdate]` it fails
with `libSQL error 2`.

## Retries

Short interruptions of a remote database are retried on a new connection, twice by default: after 200 ms and 1 s. Only
failures that cannot apply a write twice are retried:

| Failure | `SELECT` | Other statements |
| --- | --- | --- |
| The connection cannot be opened | retried | retried |
| The server answers 421 Misdirected Request | retried | retried |
| The connection is lost after the statement was sent | retried | not retried |
| Anything else, such as a timeout or an SQL error | not retried | not retried |

`SELECT` means a single statement that starts with that word; `WITH` and `INSERT ... RETURNING` count as other
statements. Nothing is retried during a transaction. Once the connection is open, statements that use
`last_insert_rowid()` or `changes()` are not retried either, as a new connection would give another answer. Begin
transactions through the gateway (`IWithTransactions`) and not directly on the connection, or it cannot know about them.

The provider waits up to 10 s for a connection to open, so with the default retries it can take about 30 s before an
unresponsive database gives an error. Pass your own delays to change this, or an empty list to turn retries off:

```C#
new LibSqlGateway(connection, retryDelays: [])
```

## Logging

Pass a logger to see interruptions:

```C#
new LibSqlGateway(connection, loggerFactory.CreateLogger<LibSqlGateway>())
```

| Event | Level |
| --- | --- |
| A failed attempt that will be retried | Warning |
| A failed attempt that will not be retried, such as the last one | Error |
| An open that takes 1 s or more | Warning |
| Any other open | Debug |

Failures are logged only when the connection or the server failed; an SQL error is left to the caller. Each entry
gives the time the attempt took, its number, and the thread pool's size, minimum and queue length: the provider blocks
a thread while it opens a connection, so a starved thread pool shows up as slow or failed opens.

## Local databases

A remote database (Bunny Database, Turso) needs no extra setup. A local file or in-memory database, as used in tests,
does when the application opens more than one connection, for example one per dependency injection scope:

- `Data Source=:memory:` gives each connection its own empty database. Use a named in-memory database instead,
  `Data Source=file:/<name>?vfs=memdb`, and keep one connection to it open for as long as it is needed: it is dropped
  when the last connection closes. Give each test run its own name.
- Set `PRAGMA busy_timeout` on every connection. Without it, a write that meets another connection's write fails at
  once with `libSQL error 2` instead of waiting. Run the pragma with `ExecuteScalar`: it returns a row, and
  `ExecuteNonQuery` leaves the statement open and blocks other connections' writes.
- Shared cache (`cache=shared`) is not needed and does not replace the busy timeout.

```C#
static LibSQLConnection OpenLocal(string connectionString)
{
    var connection = new LibSQLConnection(connectionString);
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA busy_timeout = 5000";
    command.ExecuteScalar();
    return connection;
}

// Tests: one database per test run, kept alive by one connection
var connectionString = $"Data Source=file:/test-{Guid.NewGuid():N}?vfs=memdb";
using var keepAlive = OpenLocal(connectionString);
services.AddScoped<DbConnection>(_ => OpenLocal(connectionString));
```

This was found with Nelknet.LibSQL.Data 0.2.13.
