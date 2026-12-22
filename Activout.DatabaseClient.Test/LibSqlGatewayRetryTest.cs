using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Activout.DatabaseClient.LibSql;
using Microsoft.Extensions.Logging;
using Nelknet.LibSQL.Data;
using Nelknet.LibSQL.Data.Exceptions;
using Nelknet.LibSQL.Data.Http;
using Xunit;

namespace Activout.DatabaseClient.Test;

/// <summary>The real provider against a scripted server. Opening a connection sends "SELECT 1".</summary>
public sealed class LibSqlGatewayRetryTest : IDisposable
{
    private const string Update = "UPDATE thing SET n = 5";
    private const string Select = "SELECT n FROM thing";
    private static readonly TimeSpan[] TwoRetries = [TimeSpan.Zero, TimeSpan.Zero];

    private readonly Server _server = new();
    private readonly HttpClient _http;
    private readonly LibSQLConnection _connection;

    public LibSqlGatewayRetryTest()
    {
        _http = new HttpClient(_server);
        _connection = new LibSQLConnection("Data Source=https://db.test", _http);
    }

    public void Dispose()
    {
        _connection.Dispose();
        _http.Dispose();
    }

    private sealed class Server : HttpMessageHandler
    {
        public Queue<Func<HttpResponseMessage>> Replies { get; } = new();
        public List<string> Requests { get; } = [];
        public int Count(string text) => Requests.Count(r => r.Contains(text));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            // Closing a connection ends its stream in the background; that takes no scripted reply.
            if (body.Contains("\"type\":\"close\"")) return Ok();
            Requests.Add(body);
            return Replies.TryDequeue(out var reply) ? reply() : Ok();
        }
    }

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            """
            {"baton":"stream","base_url":null,"results":[{"type":"ok","response":{"type":"execute","result":{
              "cols":[{"name":"n","decltype":null}],"rows":[[{"type":"integer","value":"7"}]],
              "affected_row_count":3,"last_insert_rowid":null}}}]}
            """, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Status(int code) => new((HttpStatusCode)code) { Content = new StringContent("") };
    private static HttpResponseMessage Misdirected() => Status(421);
    private static HttpResponseMessage Unavailable() => Status(503);
    private static HttpResponseMessage Lost() => throw new HttpRequestException("connection reset");

    private readonly RecordingLogger _log = new();

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception), exception));

        public string[] At(LogLevel level) => Entries.Where(e => e.Level == level).Select(e => e.Message).ToArray();
    }

    private LibSqlGateway Gateway(params Func<HttpResponseMessage>[] replies)
    {
        foreach (var reply in replies) _server.Replies.Enqueue(reply);
        return new LibSqlGateway(_connection, TwoRetries, _log);
    }

    private static SqlStatement Statement(string sql) => new() { Sql = sql, EffectiveType = typeof(long) };

    [Fact]
    public async Task OpeningIsRetriedForAnyStatement()
    {
        Assert.Equal(3, await Gateway(Lost, Unavailable).ExecuteAsync(Statement(Update)));
        Assert.Equal(1, _server.Count(Update));
    }

    [Fact]
    public async Task OpeningFailsAfterTheLastRetry()
    {
        var gateway = Gateway(Lost, Lost, Lost);
        await Assert.ThrowsAsync<LibSQLConnectionException>(() => gateway.ExecuteAsync(Statement(Update)));
        Assert.Equal(3, _server.Requests.Count);
    }

    [Fact]
    public async Task MisdirectedRequestIsRepeatedOnANewStream()
    {
        Assert.Equal(3, await Gateway(Ok, Misdirected).ExecuteAsync(Statement(Update)));
        Assert.Equal(2, _server.Count(Update));
        Assert.Contains("\"stream\"", _server.Requests[1]);
        Assert.DoesNotContain("\"stream\"", _server.Requests[2]);
    }

    [Fact]
    public async Task OpeningAndSendingShareTheRetries()
    {
        var gateway = Gateway(Lost, Ok, Misdirected, Ok, Misdirected);
        var e = await Assert.ThrowsAsync<LibSQLHttpException>(() => gateway.ExecuteAsync(Statement(Update)));
        Assert.Equal(421, e.StatusCode);
        Assert.Equal(2, _server.Count(Update));
    }

    [Fact]
    public async Task SelectIsRepeatedWhenTheConnectionIsLost()
    {
        Assert.Equal(7L, await Gateway(Ok, Lost).QueryFirstOrDefaultAsync(Statement(Select)));
        Assert.Equal(2, _server.Count(Select));
    }

    [Theory]
    [InlineData(Update)]
    [InlineData("INSERT INTO thing (n) VALUES (1) RETURNING n")]
    [InlineData("WITH x AS (SELECT 1) DELETE FROM thing")]
    [InlineData("SELECT 1; DELETE FROM thing")]
    [InlineData("SELECT last_insert_rowid()")]
    public async Task StatementThatMayHaveRunIsNotRepeated(string sql)
    {
        var gateway = Gateway(Ok, Lost);
        await Assert.ThrowsAsync<LibSQLConnectionException>(() => gateway.QueryAsync(Statement(sql)));
        Assert.Equal(2, _server.Requests.Count);
    }

    [Fact]
    public async Task OtherServerErrorsAreNotRetried()
    {
        var gateway = Gateway(Ok, Unavailable);
        await Assert.ThrowsAsync<LibSQLHttpException>(() => gateway.QueryAsync(Statement(Select)));
        Assert.Equal(2, _server.Requests.Count);
    }

    [Fact]
    public async Task NothingIsRetriedDuringATransactionEvenIfItIsNotPassedAlong()
    {
        var gateway = Gateway(Lost); // Opening for the transaction is retried.
        using (var transaction = gateway.BeginTransaction(IsolationLevel.Unspecified))
        {
            _server.Replies.Enqueue(Misdirected);
            // Another gateway on the same connection is in the same transaction.
            var other = new LibSqlGateway(_connection, TwoRetries);
            await Assert.ThrowsAsync<LibSQLHttpException>(() => other.ExecuteAsync(Statement(Update)));
            Assert.Equal(1, _server.Count(Update));
            Assert.Equal(ConnectionState.Open, _connection.State);
            transaction.Commit();
        }

        _server.Replies.Enqueue(Misdirected);
        Assert.Equal(3, await gateway.ExecuteAsync(Statement(Update)));
    }

    [Fact]
    public async Task StatementIsNotRepeatedInATransactionBegunDuringTheDelay()
    {
        _server.Replies.Enqueue(Ok);
        _server.Replies.Enqueue(Misdirected);
        var result = new LibSqlGateway(_connection, [TimeSpan.FromSeconds(1)], _log).ExecuteAsync(Statement(Update));
        Assert.True(SpinWait.SpinUntil(
            () => _server.Count(Update) == 1 && _connection.State == ConnectionState.Closed, 900));

        using var transaction = Gateway().BeginTransaction(IsolationLevel.Unspecified);
        var e = await Assert.ThrowsAsync<LibSQLHttpException>(() => result);
        Assert.Equal(421, e.StatusCode);
        Assert.Equal(1, _server.Count(Update));
        Assert.Equal(ConnectionState.Open, _connection.State);
        Assert.EndsWith("not retried: a transaction began on the connection during the delay",
            Assert.Single(_log.At(LogLevel.Error)));
    }

    [Fact]
    public async Task RetriesCanBeTurnedOff()
    {
        _server.Replies.Enqueue(Lost);
        var gateway = new LibSqlGateway(_connection, []);
        await Assert.ThrowsAsync<LibSQLConnectionException>(() => gateway.ExecuteAsync(Statement(Update)));
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task EachFailedOpenIsLoggedWithItsAttempt()
    {
        var gateway = Gateway(Lost, Lost, Lost);
        await Assert.ThrowsAsync<LibSQLConnectionException>(() => gateway.ExecuteAsync(Statement(Update)));

        var warnings = _log.At(LogLevel.Warning);
        Assert.Equal(2, warnings.Length);
        Assert.StartsWith("Opening the libSQL connection failed after ", warnings[0]);
        Assert.Contains("attempt 1 of 3, retrying in 0 ms (thread pool: ", warnings[0]);
        Assert.Contains("attempt 2 of 3", warnings[1]);
        Assert.Contains("attempt 3 of 3, not retried", Assert.Single(_log.At(LogLevel.Error)));
        Assert.All(_log.Entries.Where(e => e.Level >= LogLevel.Warning),
            e => Assert.IsType<LibSQLConnectionException>(e.Exception));
    }

    [Fact]
    public async Task OpeningIsLoggedAtDebugLevel()
    {
        await Gateway().ExecuteAsync(Statement(Update));
        Assert.StartsWith("Opened the libSQL connection in ", Assert.Single(_log.At(LogLevel.Debug)));
        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task LostStatementThatIsNotRepeatedIsLoggedAsAnError()
    {
        var gateway = Gateway(Ok, Lost);
        await Assert.ThrowsAsync<LibSQLConnectionException>(() => gateway.ExecuteAsync(Statement(Update)));
        Assert.StartsWith("A statement on the libSQL connection failed after ",
            Assert.Single(_log.At(LogLevel.Error)));
        Assert.Empty(_log.At(LogLevel.Warning));
    }

    [Fact]
    public async Task MisdirectedRequestIsLoggedAsARetry()
    {
        await Gateway(Ok, Misdirected).ExecuteAsync(Statement(Update));
        Assert.Contains("attempt 1 of 3, retrying", Assert.Single(_log.At(LogLevel.Warning)));
    }

    [Fact]
    public async Task OtherErrorsAreLeftToTheCaller()
    {
        var gateway = Gateway(Ok, Unavailable);
        await Assert.ThrowsAsync<LibSQLHttpException>(() => gateway.QueryAsync(Statement(Select)));
        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public void FailedOpenForATransactionIsLogged()
    {
        using var transaction = Gateway(Lost).BeginTransaction(IsolationLevel.Unspecified);
        Assert.Contains("attempt 1 of 3, retrying", Assert.Single(_log.At(LogLevel.Warning)));
    }

    private sealed class ThrowingLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => throw new InvalidOperationException("logger broke");
    }

    [Fact]
    public async Task ALoggerThatThrowsChangesNothing()
    {
        _server.Replies.Enqueue(Lost);
        _server.Replies.Enqueue(Ok);
        _server.Replies.Enqueue(Misdirected);
        var gateway = new LibSqlGateway(_connection, TwoRetries, new ThrowingLogger());
        Assert.Equal(3, await gateway.ExecuteAsync(Statement(Update)));
        Assert.Equal(2, _server.Count(Update));

        _connection.Close();
        _server.Replies.Enqueue(Lost);
        using var transaction = gateway.BeginTransaction(IsolationLevel.Unspecified);
        Assert.Equal(ConnectionState.Open, _connection.State);
    }
}
