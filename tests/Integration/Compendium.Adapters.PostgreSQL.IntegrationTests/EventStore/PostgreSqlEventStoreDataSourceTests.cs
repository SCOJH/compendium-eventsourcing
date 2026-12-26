// -----------------------------------------------------------------------
// <copyright file="PostgreSqlEventStoreDataSourceTests.cs" company="Sassy Solutions">
//     Copyright (c) 2026 Sassy Solutions. Licensed under the MIT License.
//     See LICENSE in the project root for license information.
// </copyright>
// -----------------------------------------------------------------------

using AwesomeAssertions;
using Compendium.Abstractions.EventSourcing;
using Compendium.Adapters.PostgreSQL.Configuration;
using Compendium.Adapters.PostgreSQL.DependencyInjection;
using Compendium.Adapters.PostgreSQL.EventStore;
using Compendium.Core.Domain.Events;
using Compendium.Core.EventSourcing;
using Compendium.Core.Results;
using Compendium.Infrastructure.Projections;
using Compendium.IntegrationTests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Xunit;

namespace Compendium.IntegrationTests.EventStore;

/// <summary>
/// Where the event store takes its connections: from the data source it is given, for everything it does, and from its own options
/// otherwise. A data source that is merely registered in the container is not taken: it may be the one of another database.
/// </summary>
public sealed class PostgreSqlEventStoreDataSourceTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    private const string Table = "event_store_data_source";
    private const string Nowhere = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=5";

    [RequiresDockerFact]
    public async Task GivenADataSource_EveryOperationUsesIt()
    {
        await using var source = NpgsqlDataSource.Create(postgres.ConnectionString);
        await using var store = Store(Nowhere, source);

        (await store.InitializeSchemaAsync()).IsSuccess.Should().BeTrue();
        await AppendAndReadAsync(store, "given");
        await AppendAsync(store, "given-copy", 500);
    }

    [RequiresDockerFact]
    public async Task GivenADataSource_TheStreamReadsWhereTheStoreWrites()
    {
        // Reading from the connection string of the options would show a projection an empty log, for ever.
        await using var source = NpgsqlDataSource.Create(postgres.ConnectionString);
        var store = Store(Nowhere, source);
        await using var stream = new PostgreSqlStreamingEventStore(
            store, Settings(Nowhere), Deserializer(), Substitute.For<ILogger<PostgreSqlStreamingEventStore>>());

        (await stream.InitializeSchemaAsync()).IsSuccess.Should().BeTrue();
        await AppendAsync(stream, "streamed", 3);
        var read = new List<EventData>();
        await foreach (var e in stream.StreamEventsAsync("streamed", 0))
        {
            read.Add(e);
        }

        read.Select(e => e.StreamPosition).Should().Equal(1, 2, 3);
        (await stream.GetEventCountAsync("streamed")).Should().Be(3);
        (await stream.GetMaxGlobalPositionAsync()).Should().BeGreaterThanOrEqualTo(read[^1].GlobalPosition);
    }

    [RequiresDockerFact]
    public async Task GivenADataSource_TheStoreLeavesItOpen()
    {
        await using var source = NpgsqlDataSource.Create(postgres.ConnectionString);

        await Store(Nowhere, source).DisposeAsync();

        await using var connection = await source.OpenConnectionAsync();
        connection.State.Should().Be(System.Data.ConnectionState.Open);
    }

    [RequiresDockerFact]
    public async Task Registered_IgnoresADataSourceOfTheContainer()
    {
        // The application reads another database through the container's data source. The events must not follow it there.
        await using var other = NpgsqlDataSource.Create(Nowhere);
        await using var services = Services(postgres.ConnectionString, other).BuildServiceProvider();
        var store = services.GetRequiredService<PostgreSqlEventStore>();

        (await store.InitializeSchemaAsync()).IsSuccess.Should().BeTrue();
        await AppendAndReadAsync(services.GetRequiredService<IEventStore>(), "registered");
    }

    [RequiresDockerFact]
    public async Task Registered_WithTheDataSourceGivenExplicitly_UsesIt()
    {
        // The way the README shows.
        await using var source = NpgsqlDataSource.Create(postgres.ConnectionString);
        await using var services = Services(Nowhere, source)
            .AddSingleton(provider => ActivatorUtilities.CreateInstance<PostgreSqlEventStore>(provider, provider.GetRequiredService<NpgsqlDataSource>()))
            .BuildServiceProvider();
        var store = services.GetRequiredService<PostgreSqlEventStore>();

        (await store.InitializeSchemaAsync()).IsSuccess.Should().BeTrue();
        await AppendAndReadAsync(services.GetRequiredService<IEventStore>(), "explicit");
    }

    private static IServiceCollection Services(string connectionString, NpgsqlDataSource source) => new ServiceCollection()
        .AddLogging()
        .AddSingleton(source)
        .AddPostgreSqlEventStore(options => Configure(options, connectionString))
        .AddSingleton(Deserializer());

    private static async Task AppendAndReadAsync(IEventStore store, string stream)
    {
        await AppendAsync(store, stream, 2);
        (await store.GetEventsAsync(stream)).Value.Should().HaveCount(2);
        (await store.GetEventsAsync(stream, 1)).Value.Should().HaveCount(1);
        (await store.GetEventsInRangeAsync(stream, 1, 2)).Value.Should().HaveCount(2);
        (await store.GetLastEventAsync(stream)).IsSuccess.Should().BeTrue();
        (await store.GetVersionAsync(stream)).Value.Should().Be(2);
        (await store.ExistsAsync(stream)).Value.Should().BeTrue();
        (await store.GetStatisticsAsync()).IsSuccess.Should().BeTrue();
    }

    private static async Task AppendAsync(IEventStore store, string stream, int count)
    {
        var events = Enumerable.Range(1, count).Select(i => (IDomainEvent)new Written(stream, i)).ToList();
        var result = await store.AppendEventsAsync(stream, events, 0);
        result.IsSuccess.Should().BeTrue(result.IsFailure ? result.Error.Message : string.Empty);
    }

    private static PostgreSqlEventStore Store(string connectionString, NpgsqlDataSource source) =>
        new(Settings(connectionString), Deserializer(), Substitute.For<ILogger<PostgreSqlEventStore>>(), dataSource: source);

    private static IOptions<PostgreSqlOptions> Settings(string connectionString)
    {
        var options = new PostgreSqlOptions();
        Configure(options, connectionString);
        return Options.Create(options);
    }

    private static void Configure(PostgreSqlOptions options, string connectionString)
    {
        options.ConnectionString = connectionString;
        options.TableName = Table;
        options.AutoCreateSchema = true;
        options.MinimumPoolSize = 0;
    }

    private static IEventDeserializer Deserializer()
    {
        var deserializer = Substitute.For<IEventDeserializer>();
        deserializer.TryDeserializeEvent(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Result.Success<IDomainEvent>(new Written("read", 1)));
        return deserializer;
    }

    private sealed record Written(string AggregateId, long AggregateVersion) : IDomainEvent
    {
        public Guid EventId { get; } = Guid.NewGuid();
        public string AggregateType => "Written";
        public DateTimeOffset OccurredOn { get; } = DateTimeOffset.UtcNow;
        public int EventVersion => 1;
    }
}
