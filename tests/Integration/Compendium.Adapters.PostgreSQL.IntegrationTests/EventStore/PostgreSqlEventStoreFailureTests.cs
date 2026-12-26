// -----------------------------------------------------------------------
// <copyright file="PostgreSqlEventStoreFailureTests.cs" company="Sassy Solutions">
//     Copyright (c) 2026 Sassy Solutions. Licensed under the MIT License.
//     See LICENSE in the project root for license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Compendium.Adapters.PostgreSQL.Configuration;
using Compendium.Adapters.PostgreSQL.EventStore;
using Compendium.Core.Domain.Events;
using Compendium.Core.EventSourcing;
using Compendium.Core.Results;
using Compendium.IntegrationTests.Fixtures;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Compendium.IntegrationTests.EventStore;

/// <summary>
/// What the type of an error says to the caller: <see cref="ErrorType.Unavailable"/> when the database did not answer, or not yet,
/// <see cref="ErrorType.Failure"/> when it refused and will refuse again.
/// </summary>
public sealed class PostgreSqlEventStoreFailureTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    private const string Table = "event_store_failures";

    // The two paths of an append: one INSERT below 500 events, COPY from there on.
    private const int Insert = 2;
    private const int Copy = 500;

    [RequiresDockerTheory]
    [InlineData(Insert)]
    [InlineData(Copy)]
    public async Task Append_WhenNothingListens_ReturnsUnavailable_AndDoesNotThrow(int count)
    {
        await using var store = Store($"Host=127.0.0.1;Port={ClosedPort()};Database=none;Username=none;Password=none");

        var result = await store.AppendEventsAsync("stream", Events("stream", count), 0);

        result.Error.Type.Should().Be(ErrorType.Unavailable);
        result.Error.Code.Should().Be("EventStore.AppendFailed");
    }

    [RequiresDockerTheory]
    [InlineData(Insert)]
    [InlineData(Copy)]
    public async Task Append_WhenTheHostNameIsUnknown_ReturnsUnavailable_AndDoesNotThrow(int count)
    {
        await using var store = Store("Host=no-such-host.invalid;Database=none;Username=none;Password=none");

        var result = await store.AppendEventsAsync("stream", Events("stream", count), 0);

        result.Error.Type.Should().Be(ErrorType.Unavailable);
    }

    [RequiresDockerFact]
    public async Task Read_WhenNothingListens_ReturnsUnavailable()
    {
        await using var store = Store($"Host=127.0.0.1;Port={ClosedPort()};Database=none;Username=none;Password=none");

        (await store.GetEventsAsync("stream")).Error.Type.Should().Be(ErrorType.Unavailable);
        (await store.GetEventsAsync("stream", 0)).Error.Type.Should().Be(ErrorType.Unavailable);
        (await store.GetEventsInRangeAsync("stream", 1, 2)).Error.Type.Should().Be(ErrorType.Unavailable);
        (await store.GetLastEventAsync("stream")).Error.Type.Should().Be(ErrorType.Unavailable);
        (await store.GetVersionAsync("stream")).Error.Type.Should().Be(ErrorType.Unavailable);
        (await store.ExistsAsync("stream")).Error.Type.Should().Be(ErrorType.Unavailable);
        (await store.GetStatisticsAsync()).Error.Type.Should().Be(ErrorType.Unavailable);
        (await store.InitializeSchemaAsync()).Error.Type.Should().Be(ErrorType.Unavailable);
    }

    [RequiresDockerFact]
    public async Task StreamingInitializeSchema_WhenNothingListens_ReturnsUnavailable()
    {
        var options = Options.Create(new PostgreSqlOptions
        {
            ConnectionString = $"Host=127.0.0.1;Port={ClosedPort()};Database=none;Username=none;Password=none",
            AutoCreateSchema = false, // the store below does nothing then, the stream still creates its own indexes
        });
        var deserializer = Substitute.For<IEventDeserializer>();
        await using var store = new PostgreSqlStreamingEventStore(
            new PostgreSqlEventStore(options, deserializer, Substitute.For<ILogger<PostgreSqlEventStore>>()),
            options,
            deserializer,
            Substitute.For<ILogger<PostgreSqlStreamingEventStore>>());

        (await store.InitializeSchemaAsync()).Error.Type.Should().Be(ErrorType.Unavailable);
    }

    [RequiresDockerTheory]
    [InlineData(Insert)]
    [InlineData(Copy)]
    public async Task Append_OnAServerThatIsReadOnlySinceAFailover_ReturnsUnavailable(int count)
    {
        await using (var writable = Store(postgres.ConnectionString))
        {
            (await writable.InitializeSchemaAsync()).IsSuccess.Should().BeTrue();
        }

        await using var store = Store(postgres.ConnectionString + ";Options=-c default_transaction_read_only=on");

        var result = await store.AppendEventsAsync("read-only", Events("read-only", count), 0);

        result.Error.Type.Should().Be(ErrorType.Unavailable);
        result.Error.Message.Should().Contain("25006");
    }

    [RequiresDockerTheory]
    [InlineData(Insert)]
    [InlineData(Copy)]
    public async Task Append_WhenTheTableDoesNotExist_ReturnsFailure(int count)
    {
        await using var store = Store(postgres.ConnectionString, "no_such_table");

        var result = await store.AppendEventsAsync("stream", Events("stream", count), 0);

        result.Error.Type.Should().Be(ErrorType.Failure);
        result.Error.Message.Should().Contain("42P01");
        (await store.GetEventsAsync("stream")).Error.Type.Should().Be(ErrorType.Failure);
    }

    [RequiresDockerTheory]
    [InlineData(Insert)]
    [InlineData(Copy)]
    public async Task Append_CancelledBeforeItStarts_Throws(int count)
    {
        // The end of the request is not an outage: it must not come back as an error the caller retries.
        await using var store = Store(postgres.ConnectionString);

        var append = () => store.AppendEventsAsync("stream", Events("stream", count), 0, new CancellationToken(canceled: true));

        await append.Should().ThrowAsync<OperationCanceledException>();
    }

    private static PostgreSqlEventStore Store(string connectionString, string table = Table) => new(
        Options.Create(new PostgreSqlOptions
        {
            ConnectionString = connectionString,
            TableName = table,
            AutoCreateSchema = true,
            MinimumPoolSize = 0, // the default prewarms 50 connections
            CommandTimeout = 30,
        }),
        Substitute.For<IEventDeserializer>(),
        Substitute.For<ILogger<PostgreSqlEventStore>>());

    /// <summary>A port nobody listens on: it was free a moment ago.</summary>
    private static int ClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static List<IDomainEvent> Events(string stream, int count) =>
        Enumerable.Range(1, count).Select(i => (IDomainEvent)new Written(stream, i)).ToList();

    private sealed record Written(string AggregateId, long AggregateVersion) : IDomainEvent
    {
        public Guid EventId { get; } = Guid.NewGuid();
        public string AggregateType => "Written";
        public DateTimeOffset OccurredOn { get; } = DateTimeOffset.UtcNow;
        public int EventVersion => 1;
    }
}
