// -----------------------------------------------------------------------
// <copyright file="PostgreSqlStreamingEventStoreIntegrationTests.cs" company="Sassy Solutions">
//     Copyright (c) 2026 Sassy Solutions. Licensed under the MIT License.
//     See LICENSE in the project root for license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Text.Json;
using Compendium.Adapters.PostgreSQL.Configuration;
using Compendium.Adapters.PostgreSQL.EventStore;
using Compendium.Core.Domain.Events;
using Compendium.Core.EventSourcing;
using Compendium.Core.Results;
using Compendium.Infrastructure.Projections;
using Compendium.IntegrationTests.Fixtures;
using AwesomeAssertions;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Testcontainers.PostgreSql;
using Xunit;

namespace Compendium.IntegrationTests.EventStore;

/// <summary>
/// The stream the projections read (<see cref="PostgreSqlStreamingEventStore.StreamEventsAsync"/>), on a real PostgreSQL: it hands
/// over every event in order across batches, and on an event it cannot read it hands over the events before it, then stops.
/// </summary>
public sealed class PostgreSqlStreamingEventStoreIntegrationTests : IAsyncLifetime
{
    private const string Table = "event_store_stream_test";
    private const string Unknown = "Unknown.Type, Elsewhere";
    private const string Broken = "Broken.Type, Elsewhere";

    private PostgreSqlContainer? _postgres;
    private string _connectionString = string.Empty;
    private PostgreSqlEventStore? _store;
    private IEventDeserializer? _deserializer;

    public async Task InitializeAsync()
    {
        _connectionString = Infrastructure.EnvironmentConfigurationHelper.GetPostgreSqlConnectionString() ?? string.Empty;
        if (string.IsNullOrEmpty(_connectionString))
        {
            _postgres = new PostgreSqlBuilder()
                .WithImage("postgres:15-alpine")
                .WithDatabase("compendium_test")
                .WithUsername("test_user")
                .WithPassword("test_password")
                .WithCleanUp(true)
                .Build();
            await _postgres.StartAsync();
            _connectionString = _postgres.GetConnectionString();
        }

        _deserializer = Substitute.For<IEventDeserializer>();
        _deserializer.TryDeserializeEvent(Arg.Any<string>(), Arg.Any<string>()).Returns(call =>
        {
            var type = call.ArgAt<string>(1);
            if (type == Unknown)
            {
                return Result.Failure<IDomainEvent>(Error.Failure("EventDeserializer.TypeNotWhitelisted", $"'{type}' is not registered"));
            }

            if (type == Broken)
            {
                throw new JsonException($"'{type}' cannot be parsed");
            }

            var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            return Result.Success<IDomainEvent>(JsonSerializer.Deserialize<StreamedEvent>(call.ArgAt<string>(0), json)!);
        });

        _store = new PostgreSqlEventStore(Options(1000), _deserializer, Substitute.For<ILogger<PostgreSqlEventStore>>());
        (await _store.InitializeSchemaAsync()).IsSuccess.Should().BeTrue();
        await using var connection = new Npgsql.NpgsqlConnection(_connectionString);
        await connection.ExecuteAsync($"DELETE FROM {Table}");
    }

    public async Task DisposeAsync()
    {
        if (_store != null)
        {
            await _store.DisposeAsync();
        }

        if (_postgres != null)
        {
            await _postgres.DisposeAsync();
        }
    }

    [RequiresDockerFact]
    public async Task StreamEventsAsync_AcrossFullBatches_HandsOverEveryEventInOrder()
    {
        // Seven events read two by two: three full batches, then one. A batch that moved its position one past the last event
        // handed over would skip the first event of each next batch.
        var aggregateId = Guid.NewGuid().ToString();
        await AppendAsync(aggregateId, 7);
        await using var stream = Streaming(batchSize: 2);

        var read = new List<EventData>();
        await foreach (var e in stream.StreamEventsAsync(null, 0))
        {
            read.Add(e);
        }

        read.Select(e => ((StreamedEvent)e.Event!).Data).Should().Equal(Enumerable.Range(1, 7).Select(i => $"event {i}"));
        read.Select(e => e.GlobalPosition).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
    }

    [RequiresDockerFact]
    public async Task StreamEventsAsync_WhenTheLastBatchIsFull_EndsWithoutRepeatingAnEvent()
    {
        await AppendAsync(Guid.NewGuid().ToString(), 4);
        await using var stream = Streaming(batchSize: 2);

        var read = new List<string>();
        await foreach (var e in stream.StreamEventsAsync(null, 0))
        {
            read.Add(((StreamedEvent)e.Event!).Data);
        }

        read.Should().Equal("event 1", "event 2", "event 3", "event 4");
    }

    [RequiresDockerTheory]
    [InlineData(Unknown)] // the deserializer answers with a failure
    [InlineData(Broken)]  // the deserializer throws
    public async Task StreamEventsAsync_OnAnEventItCannotRead_HandsOverTheEventsBeforeIt_ThenStops(string type)
    {
        // Five events in one batch, the third unreadable: the two before it are handed over, then the
        // stream stops on it, the last two never handed over (a hole the consumer's checkpoint would pass for ever).
        var aggregateId = Guid.NewGuid().ToString();
        await AppendAsync(aggregateId, 5);
        await using (var connection = new Npgsql.NpgsqlConnection(_connectionString))
        {
            await connection.ExecuteAsync(
                $"UPDATE {Table} SET event_type = @Type WHERE stream_id = @Stream AND version = 3",
                new { Type = type, Stream = aggregateId });
        }

        await using var stream = Streaming(batchSize: 1000);

        var read = new List<string>();
        var stop = await Record.ExceptionAsync(async () =>
        {
            await foreach (var e in stream.StreamEventsAsync(null, 0))
            {
                read.Add(((StreamedEvent)e.Event!).Data);
            }
        });

        read.Should().Equal("event 1", "event 2");
        stop.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain(type);
    }

    private PostgreSqlStreamingEventStore Streaming(int batchSize) =>
        new(_store!, Options(batchSize), _deserializer!, Substitute.For<ILogger<PostgreSqlStreamingEventStore>>());

    private IOptions<PostgreSqlOptions> Options(int batchSize) => Microsoft.Extensions.Options.Options.Create(new PostgreSqlOptions
    {
        ConnectionString = _connectionString,
        AutoCreateSchema = true,
        TableName = Table,
        CommandTimeout = 30,
        BatchSize = batchSize,
    });

    private async Task AppendAsync(string aggregateId, int count)
    {
        var events = Enumerable.Range(1, count).Select(i => (IDomainEvent)new StreamedEvent
        {
            EventId = Guid.NewGuid(),
            AggregateId = aggregateId,
            AggregateType = "StreamedAggregate",
            OccurredOn = DateTimeOffset.UtcNow,
            AggregateVersion = i,
            Data = $"event {i}",
        }).ToList();

        (await _store!.AppendEventsAsync(aggregateId, events, 0)).IsSuccess.Should().BeTrue();
    }

    private sealed class StreamedEvent : IDomainEvent
    {
        public Guid EventId { get; init; }
        public string AggregateId { get; init; } = string.Empty;
        public string AggregateType { get; init; } = string.Empty;
        public DateTimeOffset OccurredOn { get; init; }
        public long AggregateVersion { get; init; }
        public int EventVersion { get; init; } = 1;
        public string Data { get; init; } = string.Empty;
    }
}
