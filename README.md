# Activout Database Client
Create a database client only by defining the C# interface you want. Uses Dapper for object mapping.

Create a Database Access Object (DAO) defining the C# interface you want and writing the SQL query.
*Shamelessly inspired by [Jdbi Declarative API](http://jdbi.org/#_declarative_api).* 

[API documentation](https://twogood.github.io/Activout.DatabaseClient/api/Activout.DatabaseClient.html)

## Rationale
The Activout Database Client provides a type-safe approach to make SQL requests to the database.

For the actual object mapping, [Dapper](https://github.com/StackExchange/Dapper) is used but another implementation can be configured.

## Example

```C#
public interface IUserDaoAsync
{
    [SqlUpdate("CREATE TABLE user (id INTEGER PRIMARY KEY, name VARCHAR)")]
    Task CreateTable();

    [SqlUpdate("INSERT INTO user(id, name) VALUES (@id, @name)")]
    Task InsertNamed([Bind("id")] int id, [Bind("name")] string name);

    [SqlUpdate("INSERT INTO user(id, name) VALUES (@id, @name)")]
    Task InsertObject([BindProperties] User user);

    [SqlUpdate("INSERT INTO user(id, name) VALUES (@user_id, @user_name)")]
    Task InsertObjectFull([BindProperties] User user);

    // Executes the statement once per item, using the item's properties
    [SqlUpdate("INSERT INTO user(id, name) VALUES (@id, @Name)")]
    Task<int> InsertMany([BindMany] IEnumerable<User> users);


    [SqlQuery("SELECT * FROM user ORDER BY name")]
    Task<IEnumerable<User>> ListUsers();

    [SqlQuery("SELECT * FROM user WHERE id = @id")]
    Task<User> GetUserById(int id);
}


_userDao = new DatabaseClientBuilder()
    .With(new DapperGateway(sqliteConnection))
    .Build<IUserDaoAsync>();

await _userDao.CreateTable();
await _userDao.InsertNamed(42, null);
var user = await _userDao.GetUserById(42);
```

Full example code in 
[DatabaseClientAsyncTest.cs](https://github.com/twogood/Activout.DatabaseClient/blob/main/Activout.DatabaseClient.Test/DatabaseClientAsyncTest.cs).

## Transactions

Extend your DAO interface with `IWithTransactions` to begin transactions, and add an `IDbTransaction` parameter to
the methods that should run in one. Passing `null` runs the statement without a transaction.

```C#
public interface IUserDao : IWithTransactions
{
    [SqlUpdate("INSERT INTO user(id, name) VALUES (@id, @name)")]
    Task InsertNamed(int id, string name, IDbTransaction? transaction);
}

using var transaction = userDao.BeginTransaction();
await userDao.InsertNamed(42, "foobar", transaction);
transaction.Commit();
```

Some providers, such as Microsoft.Data.Sqlite, require every statement to pass the pending transaction.

## Example with dependency injection

```C#

// Connection string example for MySQL:
// "Server=example.com;Database=example;User=example;Password=example;AutoEnlist=True;Pooling=True;ConnectionReset=True;CharSet=utf8mb4;"
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
builder.Services.AddScoped<IDbConnection>(_ => new MySqlConnection(connectionString));

builder.Services.AddScoped<DatabaseClientBuilder>();
builder.Services.AddScoped<IDatabaseClient>(sp => sp
    .GetRequiredService<DatabaseClientBuilder>()
    .With(new DapperGateway(sp.GetRequiredService<IDbConnection>()))
    .Build<IDatabaseClient>());

builder.Services.AddTransient<SomeService>();

// ...

public class SomeService(IDatabaseClient databaseClient)
{
    // ...
}


```


### Shared connection and cross-DAO transactions

The `Activout.DatabaseClient.Dapper.Extensions.DependencyInjection` package reduces the boilerplate:

```C#
builder.Services.AddScoped<IDbConnection>(_ => new NpgsqlConnection(connectionString));
builder.Services.AddDapperDatabaseClient<IOrdersDao>();
builder.Services.AddDapperDatabaseClient<IBooksDao>();
```

A transaction can be passed from one DAO to another only if all of them use the same connection, so register the
`IDbConnection` as scoped. The container owns and disposes the connection, and `DapperGateway` opens it if closed.
For other gateways, use `AddDatabaseClient<TDao>(gatewayFactory)` from
`Activout.DatabaseClient.Extensions.DependencyInjection`.

### libSQL (Bunny Database, Turso)

`DapperGateway` cannot talk to the libSQL provider. Use `LibSqlGateway` from the `Activout.DatabaseClient.LibSql`
package instead:

```C#
SqliteTypeHandlers.Register();
builder.Services.AddScoped<DbConnection>(_ => new LibSQLConnection(connectionString));
builder.Services.AddDatabaseClient<IOrdersDao>(sp => new LibSqlGateway(sp.GetRequiredService<DbConnection>()));
```

`SqliteTypeHandlers.Register()` applies to every Dapper query in the process, including any `DapperGateway`: text
`DateTime` values without an offset are then read as UTC. A local libSQL database, such as an in-memory one for tests,
needs more setup when it has one connection per scope; see the
[package README](Activout.DatabaseClient.LibSql/README.md).

## Verifying packages

NuGet.org signs every package it serves, and each package also has a
[build provenance attestation](https://docs.github.com/actions/security-for-github-actions/using-artifact-attestations)
that links it to this repository, workflow and commit. Versions before 5.0.0 have no attestation.

Check the NuGet.org signature first:

```bash
curl -fLo package.nupkg https://api.nuget.org/v3-flatcontainer/activout.databaseclient/5.1.0/activout.databaseclient.5.1.0.nupkg
dotnet nuget verify package.nupkg --all -v normal
```

Then check the attestation. NuGet.org's signature is a file added to the package, which changes its hash, so remove
that file first:

```bash
zip -d package.nupkg .signature.p7s
gh attestation verify package.nupkg -R twogood/Activout.DatabaseClient
```

The `.nupkg` files on the [GitHub releases](https://github.com/twogood/Activout.DatabaseClient/releases) don't have that signature, so
`gh attestation verify` works on them as they are.

## Collaborate
This project is still under development - participation welcome!

## Related projects

- [Activout.RestClient](https://github.com/twogood/Activout.RestClient) - Create a REST(ish) API client only by defining the C# interface you want.

## About Activout
[Activout AB](http://activout.se) is a software company in Ronneby, Sweden.
