using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Activout.DatabaseClient.Attributes;
using Activout.DatabaseClient.Dapper;
using Activout.DatabaseClient.Implementation;
using Activout.DatabaseClient.LibSql;
using Nelknet.LibSQL.Data;
using Xunit;

namespace Activout.DatabaseClient.Test;

public enum Colour
{
    Red,
    Green
}

public class Thing
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? ParentId { get; set; }
    public bool Active { get; set; }
    public Colour Colour { get; set; }
}

public interface IThingDao : IWithTransactions
{
    [SqlUpdate("""
               CREATE TABLE thing (id TEXT PRIMARY KEY, name TEXT NOT NULL, created_at TEXT NOT NULL,
                   deleted_at TEXT, parent_id TEXT, active INTEGER NOT NULL, colour TEXT NOT NULL)
               """)]
    Task CreateTable();

    [SqlUpdate("""
               INSERT INTO thing (id, name, created_at, deleted_at, parent_id, active, colour)
               VALUES (@id, @name, @created_at, @deleted_at, @parent_id, @active, @colour)
               ON CONFLICT (id) DO NOTHING
               """)]
    Task<int> Insert([Bind("id")] Guid id, [Bind("name")] string name, [Bind("created_at")] DateTime createdAt,
        [Bind("deleted_at")] DateTime? deletedAt, [Bind("parent_id")] Guid? parentId, [Bind("active")] bool active,
        [Bind("colour")] Colour colour, IDbTransaction? transaction = null);

    [SqlQuery("""
              SELECT id, name, created_at AS CreatedAt, deleted_at AS DeletedAt, parent_id AS ParentId, active, colour
              FROM thing WHERE id = @id
              """)]
    Task<Thing?> Find([Bind("id")] Guid id);

    [SqlQuery("""
              SELECT id, name, created_at AS CreatedAt, deleted_at AS DeletedAt, parent_id AS ParentId, active, colour
              FROM thing
              """)]
    Task<IEnumerable<Thing>> All();

    [SqlQuery("SELECT name FROM thing ORDER BY name")]
    Task<IEnumerable<string>> ListNames();

    [SqlQuery("SELECT COUNT(*) FROM thing")]
    Task<long> Count();

    [SqlUpdate("INSERT INTO thing (id, name, created_at, active, colour) VALUES ('not-a-guid', 'z', '', 0, 'Red')")]
    Task InsertUnparsableRow();

    [SqlQuery("SELECT id FROM thing ORDER BY name")]
    Task<Guid?> FirstId();

    [SqlQuery("SELECT 1 AS value UNION ALL SELECT 1.5")]
    Task<IEnumerable<object>> MixedTypes();

    [SqlQuery("SELECT colour FROM thing ORDER BY name")]
    Task<Colour?> FirstColour();

    [SqlQuery("SELECT colour FROM thing ORDER BY name")]
    Task<IEnumerable<Colour>> Colours();

    [SqlQuery("SELECT 'first' AS name, 'second' AS name")]
    Task<Thing?> DuplicateColumnNames();

    [SqlQuery("INSERT INTO thing (id, name, created_at, active, colour) VALUES (@id, @name, '', 0, 'Red') RETURNING name")]
    Task<string?> InsertReturningName([Bind("id")] Guid id, [Bind("name")] string name);
}

public class LibSqlGatewayTest
{
    private readonly IThingDao _dao;

    public LibSqlGatewayTest()
    {
        SqliteTypeHandlers.Register();
        _dao = new DatabaseClientBuilder()
            .With(new LibSqlGateway(new LibSQLConnection("Data Source=:memory:")))
            .Build<IThingDao>();
    }

    [Fact]
    public async Task RoundTripsGuidDateTimeBoolAndEnum()
    {
        await _dao.CreateTable();
        var id = Guid.NewGuid();
        var parent = Guid.NewGuid();
        var created = new DateTime(2026, 12, 1, 23, 59, 59, 123, DateTimeKind.Utc);

        await _dao.Insert(id, "a", created, null, parent, true, Colour.Green);
        var thing = await _dao.Find(id);

        Assert.NotNull(thing);
        Assert.Equal(id, thing.Id);
        Assert.Equal(created, thing.CreatedAt);
        Assert.Equal(DateTimeKind.Utc, thing.CreatedAt.Kind);
        Assert.Null(thing.DeletedAt);
        Assert.Equal(parent, thing.ParentId);
        Assert.True(thing.Active);
        Assert.Equal(Colour.Green, thing.Colour);
    }

    [Fact]
    public async Task ReturnsAffectedRowsSoConflictsCanBeDetected()
    {
        await _dao.CreateTable();
        var id = Guid.NewGuid();

        Assert.Equal(1, await _dao.Insert(id, "a", DateTime.UtcNow, null, null, false, Colour.Red));
        Assert.Equal(0, await _dao.Insert(id, "a", DateTime.UtcNow, null, null, false, Colour.Red));
    }

    [Fact]
    public async Task MapsScalarsAndEmptyResults()
    {
        await _dao.CreateTable();
        Assert.Empty(await _dao.ListNames());
        Assert.Null(await _dao.Find(Guid.NewGuid()));

        await _dao.Insert(Guid.NewGuid(), "b", DateTime.UtcNow, null, null, false, Colour.Red);
        await _dao.Insert(Guid.NewGuid(), "a", DateTime.UtcNow, null, null, false, Colour.Red);

        Assert.Equal(["a", "b"], await _dao.ListNames());
        Assert.Equal(2, await _dao.Count());
    }

    [Fact]
    public async Task RollsBackTransactions()
    {
        await _dao.CreateTable();
        using (var transaction = _dao.BeginTransaction())
        {
            await _dao.Insert(Guid.NewGuid(), "a", DateTime.UtcNow, null, null, false, Colour.Red, transaction);
            transaction.Rollback();
        }

        Assert.Equal(0, await _dao.Count());
    }

    [Fact]
    public async Task KeepsEachValueWhenAColumnHasMixedTypes()
    {
        var values = (await _dao.MixedTypes()).Select(row => ((IDictionary<string, object>)row)["value"]);
        Assert.Equal(new object[] { 1L, 1.5 }, values);
    }

    [Fact]
    public async Task MapsDuplicateColumnNamesLikeDapperGateway()
    {
        var thing = await _dao.DuplicateColumnNames();
        Assert.Equal("second", thing?.Name);
    }

    [Fact]
    public async Task FirstOrDefaultReadsOnlyTheFirstRow()
    {
        await _dao.CreateTable();
        var id = Guid.NewGuid();
        await _dao.Insert(id, "a", DateTime.UtcNow, null, null, false, Colour.Red);
        await _dao.InsertUnparsableRow();

        Assert.Equal(id, await _dao.FirstId());
    }

    [Fact]
    public async Task MapsTextEnumScalars()
    {
        await _dao.CreateTable();
        Assert.Null(await _dao.FirstColour());
        await _dao.Insert(Guid.NewGuid(), "a", DateTime.UtcNow, null, null, false, Colour.Green);
        await _dao.Insert(Guid.NewGuid(), "b", DateTime.UtcNow, null, null, false, Colour.Red);

        Assert.Equal(Colour.Green, await _dao.FirstColour());
        Assert.Equal([Colour.Green, Colour.Red], await _dao.Colours());
    }

    [Fact]
    public async Task InsertReturningIsASqlQuery()
    {
        await _dao.CreateTable();
        Assert.Equal("a", await _dao.InsertReturningName(Guid.NewGuid(), "a"));
    }

    // The setup the README recommends for tests: a named in-memory database shared by one connection per scope.
    [Fact]
    public async Task ConnectionsShareANamedInMemoryDatabaseAndWaitForEachOtherToWrite()
    {
        var connectionString = $"Data Source=file:/test-{Guid.NewGuid():N}?vfs=memdb";
        using var keepAlive = OpenWithBusyTimeout(connectionString);
        await Dao(keepAlive).CreateTable();

        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => Task.Run(async () =>
        {
            using var connection = OpenWithBusyTimeout(connectionString);
            await Dao(connection).Insert(Guid.NewGuid(), $"{i}", DateTime.UtcNow, null, null, false, Colour.Red);
        })));

        Assert.Equal(50, await Dao(keepAlive).Count());
    }

    private static IThingDao Dao(LibSQLConnection connection) =>
        new DatabaseClientBuilder().With(new LibSqlGateway(connection)).Build<IThingDao>();

    private static LibSQLConnection OpenWithBusyTimeout(string connectionString)
    {
        var connection = new LibSQLConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = 5000";
        command.ExecuteScalar();
        return connection;
    }
}
