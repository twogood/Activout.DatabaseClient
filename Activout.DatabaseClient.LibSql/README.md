# Activout Database Client - libSQL backend

An `IDatabaseGateway` for [libSQL](https://github.com/tursodatabase/libsql) databases such as
[Bunny Database](https://bunny.net/database/) and Turso, built on
[Nelknet.LibSQL.Data](https://www.nuget.org/packages/Nelknet.LibSQL.Data). Nelknet bundles the libSQL engine, so tests
can use an in-memory database (`Data Source=:memory:`) with the same provider as production.

```C#
SqliteTypeHandlers.Register(); // once at startup, so Guid and DateTime can be read back
var connection = new LibSQLConnection(connectionString); // "Data Source=:memory:" in tests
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
