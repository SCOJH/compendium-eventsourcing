// -----------------------------------------------------------------------
// <copyright file="PostgreSqlEventStoreAppendTests.cs" company="Sassy Solutions">
//     Copyright (c) 2026 Sassy Solutions. Licensed under the MIT License.
//     See LICENSE in the project root for license information.
// </copyright>
// -----------------------------------------------------------------------

using AwesomeAssertions;
using Compendium.Adapters.PostgreSQL.Configuration;
using Compendium.Adapters.PostgreSQL.EventStore;
using Compendium.Core.Domain.Events;
using Compendium.Core.EventSourcing;
using Compendium.IntegrationTests.Fixtures;
using Compendium.Multitenancy;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Xunit;

namespace Compendium.IntegrationTests.EventStore;

/// <summary>
/// An append below 500 events is one INSERT without a transaction around it. The version is read before; what keeps two writers from
/// writing the same one is the unique index of the table.
/// </summary>
public sealed class PostgreSqlEventStoreAppendTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>, IAsyncLifetime
{
    private const string Table = "event_store_append";

    public async Task InitializeAsync()
    {
        await using var store = Store(postgres.ConnectionString);
        (await store.InitializeSchemaAsync()).IsSuccess.Should().BeTrue();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [RequiresDockerTheory]
    [InlineData(1)]
    [InlineData(20)]
    public async Task Append_OfAProcessFrozenRightAfterItsInsert_DoesNotStopTheOtherWriters(int count)
    {
        // A service that needs its events visible in the order of their positions takes a lock in a trigger, held until the commit.
        await ExecuteAsync($"""
            CREATE OR REPLACE FUNCTION one_writer_at_a_time() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN PERFORM pg_advisory_xact_lock(42); RETURN NULL; END $$;
            CREATE OR REPLACE TRIGGER one_writer_at_a_time BEFORE INSERT ON {Table}
                FOR EACH STATEMENT EXECUTE FUNCTION one_writer_at_a_time();
            """);
        try
        {
            var server = new NpgsqlConnectionStringBuilder(postgres.ConnectionString);
            await using var proxy = new FreezingProxy(server.Host!, server.Port);
            await using var frozen = Store(new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Host = "127.0.0.1", Port = proxy.Port }.ToString());
            await using var other = Store(postgres.ConnectionString, commandTimeout: 3);

            var first = frozen.AppendEventsAsync("frozen", Events("frozen", count), 0);
            await proxy.Frozen.WaitAsync(TimeSpan.FromSeconds(30));
            var second = await other.AppendEventsAsync($"other-{count}", Events($"other-{count}", count), 0);

            second.IsSuccess.Should().BeTrue(second.IsFailure ? second.Error.Message : string.Empty);
            await proxy.DisposeAsync(); // cuts the frozen connection
            await first;
        }
        finally
        {
            await ExecuteAsync($"DROP TRIGGER one_writer_at_a_time ON {Table}; DELETE FROM {Table} WHERE stream_id = 'frozen'");
        }
    }

    [RequiresDockerTheory]
    [InlineData(null, 1)]
    [InlineData(null, 20)]
    [InlineData("tenant-1", 1)]
    [InlineData("tenant-1", 20)]
    public async Task Append_OfManyWritersOnTheSameVersion_LetsExactlyOneThrough_AndWritesItWhole(string? tenant, int count)
    {
        const int writers = 24;
        await using var store = Store(postgres.ConnectionString, tenant: tenant);

        for (var round = 0; round < 10; round++)
        {
            var stream = $"contended-{Guid.NewGuid():N}";
            var results = await Task.WhenAll(Enumerable.Range(0, writers)
                .Select(_ => Task.Run(() => store.AppendEventsAsync(stream, Events(stream, count), 0))));

            results.Count(result => result.IsSuccess).Should().Be(1);
            results.Where(result => result.IsFailure).Select(result => result.Error.Code)
                .Should().OnlyContain(code => code == "EventStore.ConcurrencyConflict");
            await using var connection = new NpgsqlConnection(postgres.ConnectionString);
            (await connection.QueryAsync<long>($"SELECT version FROM {Table} WHERE stream_id = @stream ORDER BY version", new { stream }))
                .Should().Equal(Enumerable.Range(1, count).Select(i => (long)i));
        }
    }

    [RequiresDockerTheory]
    [InlineData(3)]
    [InlineData(20)]
    [InlineData(500)]
    public async Task Append_WhenOneEventIsRefused_WritesNone(int count)
    {
        // The last event has a type longer than its column.
        var stream = $"refused-{count}";
        await using var store = Store(postgres.ConnectionString);
        List<IDomainEvent> events = [.. Events(stream, count - 1), new Written(stream, count, new string('x', 501))];

        var result = await store.AppendEventsAsync(stream, events, 0);

        result.IsFailure.Should().BeTrue();
        (await store.GetVersionAsync(stream)).Value.Should().Be(0);
    }

    private PostgreSqlEventStore Store(string connectionString, int commandTimeout = 30, string? tenant = null)
    {
        var tenants = Substitute.For<ITenantContext>();
        tenants.TenantId.Returns(tenant);
        return new PostgreSqlEventStore(
            Options.Create(new PostgreSqlOptions
            {
                ConnectionString = connectionString,
                TableName = Table,
                AutoCreateSchema = true,
                MinimumPoolSize = 0,
                MaximumPoolSize = 50, // the server accepts 100
                MaxPoolSize = 50,
                CommandTimeout = commandTimeout,
            }),
            Substitute.For<IEventDeserializer>(),
            Substitute.For<ILogger<PostgreSqlEventStore>>(),
            tenants);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(postgres.ConnectionString);
        await connection.ExecuteAsync(sql);
    }

    private static List<IDomainEvent> Events(string stream, int count) =>
        Enumerable.Range(1, count).Select(i => (IDomainEvent)new Written(stream, i)).ToList();

    private sealed record Written(string AggregateId, long AggregateVersion, string AggregateType = "Written") : IDomainEvent
    {
        public Guid EventId { get; } = Guid.NewGuid();
        public DateTimeOffset OccurredOn { get; } = DateTimeOffset.UtcNow;
        public int EventVersion => 1;
    }
}
