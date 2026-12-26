// -----------------------------------------------------------------------
// <copyright file="PostgreSqlEventStoreIntegrationTests.cs" company="Sassy Solutions">
//     Copyright (c) 2026 Sassy Solutions. Licensed under the MIT License.
//     See LICENSE in the project root for license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Diagnostics;
using System.Text.Json;
using Compendium.Adapters.PostgreSQL.Configuration;
using Compendium.Adapters.PostgreSQL.EventStore;
using Compendium.Core.Domain.Events;
using Compendium.Core.EventSourcing;
using Compendium.Core.Results;
using Compendium.Multitenancy;
using Dapper;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Testcontainers.PostgreSql;
using Compendium.IntegrationTests.Fixtures;
using Xunit;

namespace Compendium.IntegrationTests.EventStore;

/// <summary>
/// Integration tests for PostgreSqlEventStore using real PostgreSQL container.
/// Tests performance, concurrency, and data integrity scenarios.
/// </summary>
public sealed class PostgreSqlEventStoreIntegrationTests : IAsyncLifetime
{
    private PostgreSqlContainer? _postgres;
    private PostgreSqlEventStore? _eventStore;
    private IEventDeserializer? _eventDeserializer;
    private IOptions<PostgreSqlOptions>? _options;

    public async Task InitializeAsync()
    {
        // Use EnvironmentConfigurationHelper for connection string fallback
        var connectionString = Infrastructure.EnvironmentConfigurationHelper.GetPostgreSqlConnectionString();

        if (!string.IsNullOrEmpty(connectionString))
        {
            // Use external PostgreSQL (environment variable or Docker Compose)
            var options = Options.Create(new PostgreSqlOptions
            {
                ConnectionString = connectionString,
                AutoCreateSchema = true,
                TableName = "event_store_test",
                CommandTimeout = 30,
                BatchSize = 1000
            });

            await InitializeEventStore(options);
            return;
        }

        // Fallback to TestContainers
        Console.WriteLine("⚠️ Starting TestContainer for PostgreSQL...");
        _postgres = new PostgreSqlBuilder()
            .WithImage("postgres:15-alpine")
            .WithDatabase("compendium_test")
            .WithUsername("test_user")
            .WithPassword("test_password")
            .WithCleanUp(true)
            .Build();

        await _postgres.StartAsync();

        var containerOptions = Options.Create(new PostgreSqlOptions
        {
            ConnectionString = _postgres.GetConnectionString(),
            AutoCreateSchema = true,
            TableName = "event_store_test",
            CommandTimeout = 30,
            BatchSize = 1000
        });

        await InitializeEventStore(containerOptions);
    }

    private async Task InitializeEventStore(IOptions<PostgreSqlOptions> options)
    {
        _options = options;
        _eventDeserializer = Substitute.For<IEventDeserializer>();
        _eventDeserializer.TryDeserializeEvent(Arg.Any<string>(), Arg.Any<string>())
            .Returns(callInfo =>
            {
                var eventData = callInfo.ArgAt<string>(0);
                var eventType = callInfo.ArgAt<string>(1);

                // Log the event type to understand what PostgreSQL is storing
                Console.WriteLine($"Deserializing event type: '{eventType}' with data: '{eventData}'");

                // PostgreSQL stores AssemblyQualifiedName, so check for the namespace and class name
                if (eventType.Contains("TestEvent") || eventType.Contains("Compendium.IntegrationTests"))
                {
                    try
                    {
                        // Use the same JSON options as PostgreSqlEventStore (camelCase)
                        var jsonOptions = new JsonSerializerOptions
                        {
                            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                            WriteIndented = false
                        };
                        var deserializedEvent = JsonSerializer.Deserialize<TestEvent>(eventData, jsonOptions);
                        Console.WriteLine($"Successfully deserialized TestEvent with EventId: {deserializedEvent?.EventId}");
                        return Result.Success<IDomainEvent>(deserializedEvent!);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Failed to deserialize event: {ex.Message}");
                        return Result.Failure<IDomainEvent>(Error.Failure("Deserialization.Failed", $"Failed to deserialize event: {ex.Message}"));
                    }
                }

                Console.WriteLine($"Event type '{eventType}' not supported");
                return Result.Failure<IDomainEvent>(Error.Failure("EventType.NotSupported", $"Event type '{eventType}' not supported in tests"));
            });

        var logger = Substitute.For<ILogger<PostgreSqlEventStore>>();

        _eventStore = new PostgreSqlEventStore(options, _eventDeserializer, logger);

        // Initialize the schema
        var initResult = await _eventStore.InitializeSchemaAsync();
        if (!initResult.IsSuccess)
        {
            Console.WriteLine($"Schema initialization failed: {initResult.Error.Code} - {initResult.Error.Message}");
        }
        initResult.IsSuccess.Should().BeTrue();
    }

    public async Task DisposeAsync()
    {
        if (_eventStore != null)
        {
            await _eventStore.DisposeAsync();
        }

        if (_postgres != null)
        {
            await _postgres.DisposeAsync();
        }
    }

    /// <summary>
    /// Cleans the test table for isolated test runs.
    /// </summary>
    private async Task CleanTestTableAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVENTSTORE_CONNECTION_STRING");
        if (string.IsNullOrEmpty(connectionString))
        {
            // Skip cleaning for TestContainer tests as they use isolated containers
            return;
        }

        using var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await connection.ExecuteAsync("DELETE FROM event_store_test");
    }

    [RequiresDockerFact]
    public async Task AppendEventsAsync_WithValidEvents_ShouldSucceed()
    {
        // Arrange
        var aggregateId = Guid.NewGuid().ToString();
        var events = new List<IDomainEvent>
        {
            new TestEvent
            {
                EventId = Guid.NewGuid(),
                AggregateId = aggregateId,
                AggregateType = "TestAggregate",
                OccurredOn = DateTimeOffset.UtcNow,
                AggregateVersion = 1,
                Data = "First event"
            },
            new TestEvent
            {
                EventId = Guid.NewGuid(),
                AggregateId = aggregateId,
                AggregateType = "TestAggregate",
                OccurredOn = DateTimeOffset.UtcNow,
                AggregateVersion = 2,
                Data = "Second event"
            }
        };

        // Act
        var result = await _eventStore!.AppendEventsAsync(aggregateId, events, 0);

        // Assert
        if (!result.IsSuccess)
        {
            Console.WriteLine($"AppendEventsAsync failed: {result.Error.Code} - {result.Error.Message}");
        }
        result.IsSuccess.Should().BeTrue();

        var retrievedEventsResult = await _eventStore.GetEventsAsync(aggregateId);
        retrievedEventsResult.IsSuccess.Should().BeTrue();
        retrievedEventsResult.Value.Should().HaveCount(2);
    }

    [RequiresDockerFact]
    public async Task AppendEventsAsync_WithConcurrentWrites_ShouldMaintainConsistency()
    {
        // Arrange
        var aggregateId = Guid.NewGuid().ToString();
        var tasks = new List<Task<Result>>();

        // Act - Attempt 10 concurrent writes to the same aggregate, all expecting version 0
        for (int i = 0; i < 10; i++)
        {
            var eventNumber = i; // Capture for closure
            tasks.Add(Task.Run(async () =>
            {
                var events = new[]
                {
                    new TestEvent
                    {
                        EventId = Guid.NewGuid(),
                        AggregateId = aggregateId,
                        AggregateType = "TestAggregate",
                        OccurredOn = DateTimeOffset.UtcNow,
                        AggregateVersion = 1, // All events will try to be version 1
                        Data = $"Event {eventNumber}"
                    }
                };
                return await _eventStore!.AppendEventsAsync(aggregateId, events, 0); // All expect version 0 (no events)
            }));
        }

        var results = await Task.WhenAll(tasks);

        // Assert - Only one should succeed due to optimistic concurrency control
        var successfulResults = results.Where(r => r.IsSuccess).ToList();
        var failedResults = results.Where(r => !r.IsSuccess).ToList();

        successfulResults.Should().HaveCount(1);
        failedResults.Should().HaveCount(9);
        failedResults.Should().AllSatisfy(r =>
            r.Error.Code.Should().Be("EventStore.ConcurrencyConflict"));
    }

    [RequiresDockerFact]
    public async Task GetEventsAsync_WithFromVersion_ShouldReturnCorrectEvents()
    {
        // Arrange
        var aggregateId = Guid.NewGuid().ToString();
        var events = Enumerable.Range(1, 5).Select(i => new TestEvent
        {
            EventId = Guid.NewGuid(),
            AggregateId = aggregateId,
            AggregateType = "TestAggregate",
            OccurredOn = DateTimeOffset.UtcNow,
            AggregateVersion = i,
            Data = $"Event {i}"
        }).Cast<IDomainEvent>().ToList();

        await _eventStore!.AppendEventsAsync(aggregateId, events, 0);

        // Act
        var result = await _eventStore.GetEventsAsync(aggregateId, 2);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().HaveCount(3); // Events 3, 4, 5
    }

    [RequiresDockerFact]
    public async Task GetEventsInRangeAsync_ShouldReturnEventsInRange()
    {
        // Arrange
        var aggregateId = Guid.NewGuid().ToString();
        var events = Enumerable.Range(1, 10).Select(i => new TestEvent
        {
            EventId = Guid.NewGuid(),
            AggregateId = aggregateId,
            AggregateType = "TestAggregate",
            OccurredOn = DateTimeOffset.UtcNow,
            AggregateVersion = i,
            Data = $"Event {i}"
        }).Cast<IDomainEvent>().ToList();

        await _eventStore!.AppendEventsAsync(aggregateId, events, 0);

        // Act
        var result = await _eventStore.GetEventsInRangeAsync(aggregateId, 3, 7);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().HaveCount(5); // Events 3, 4, 5, 6, 7
    }

    [RequiresDockerFact]
    public async Task GetVersionAsync_ShouldReturnCorrectVersion()
    {
        // Arrange
        var aggregateId = Guid.NewGuid().ToString();
        var events = Enumerable.Range(1, 3).Select(i => new TestEvent
        {
            EventId = Guid.NewGuid(),
            AggregateId = aggregateId,
            AggregateType = "TestAggregate",
            OccurredOn = DateTimeOffset.UtcNow,
            AggregateVersion = i,
            Data = $"Event {i}"
        }).Cast<IDomainEvent>().ToList();

        await _eventStore!.AppendEventsAsync(aggregateId, events, 0);

        // Act
        var result = await _eventStore.GetVersionAsync(aggregateId);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(3);
    }

    [RequiresDockerFact]
    public async Task ExistsAsync_ShouldReturnCorrectValue()
    {
        // Arrange
        var existingAggregateId = Guid.NewGuid().ToString();
        var nonExistingAggregateId = Guid.NewGuid().ToString();

        var events = new[]
        {
            new TestEvent
            {
                EventId = Guid.NewGuid(),
                AggregateId = existingAggregateId,
                AggregateType = "TestAggregate",
                OccurredOn = DateTimeOffset.UtcNow,
                AggregateVersion = 1,
                Data = "Test event"
            }
        };

        await _eventStore!.AppendEventsAsync(existingAggregateId, events, 0);

        // Act & Assert
        var existsResult = await _eventStore.ExistsAsync(existingAggregateId);
        existsResult.IsSuccess.Should().BeTrue();
        existsResult.Value.Should().BeTrue();

        var notExistsResult = await _eventStore.ExistsAsync(nonExistingAggregateId);
        notExistsResult.IsSuccess.Should().BeTrue();
        notExistsResult.Value.Should().BeFalse();
    }

    // A single append of 500 events or more goes through the COPY path. That path failed on every
    // call until the importer was disposed before the commit ("connection already in state Copy"),
    // and nothing caught it because the only test that reached it was skipped for its timing.
    // These tests check correctness only: no clock assertion, so CI load cannot make them flaky.
    [RequiresDockerTheory]
    [InlineData(499)]    // last size on the multi-row INSERT path
    [InlineData(500)]    // first size on the COPY path
    [InlineData(1000)]
    public async Task AppendEventsAsync_OneLargeBatch_StoresEveryEventInOrder(int count)
    {
        var aggregateId = Guid.NewGuid().ToString();
        var events = BuildEvents(aggregateId, count);

        var result = await _eventStore!.AppendEventsAsync(aggregateId, events, -1);

        result.IsSuccess.Should().BeTrue(result.IsFailure ? result.Error.Message : string.Empty);
        var stored = await _eventStore.GetEventsAsync(aggregateId);
        stored.IsSuccess.Should().BeTrue();
        stored.Value.Should().HaveCount(count);
        stored.Value.Select(e => ((TestEvent)e).Data)
            .Should().Equal(Enumerable.Range(1, count).Select(i => $"Event {i}"));
        var version = await _eventStore.GetVersionAsync(aggregateId);
        version.IsSuccess.Should().BeTrue();
        version.Value.Should().Be(count);
    }

    [RequiresDockerFact]
    public async Task AppendEventsAsync_OneHundredThousandEventsAtOnce_StoresThemAll()
    {
        const int count = 100_000;
        var aggregateId = Guid.NewGuid().ToString();
        var events = BuildEvents(aggregateId, count);

        var stopwatch = Stopwatch.StartNew();
        var result = await _eventStore!.AppendEventsAsync(aggregateId, events, -1);
        stopwatch.Stop();
        Console.WriteLine($"100000 events appended in {stopwatch.ElapsedMilliseconds}ms");

        result.IsSuccess.Should().BeTrue(result.IsFailure ? result.Error.Message : string.Empty);
        var version = await _eventStore.GetVersionAsync(aggregateId);
        version.IsSuccess.Should().BeTrue();
        version.Value.Should().Be(count);
        var tail = await _eventStore.GetEventsAsync(aggregateId, count - 2);
        tail.IsSuccess.Should().BeTrue();
        tail.Value.Select(e => ((TestEvent)e).Data).Should().Contain($"Event {count}");
    }

    [RequiresDockerFact]
    public async Task AppendEventsAsync_LargeBatchOnStaleVersion_IsRefusedAndWritesNothing()
    {
        var aggregateId = Guid.NewGuid().ToString();
        (await _eventStore!.AppendEventsAsync(aggregateId, BuildEvents(aggregateId, 1), -1)).IsSuccess.Should().BeTrue();

        var batch = BuildEvents(aggregateId, 600, firstVersion: 2);
        // -1 means "any version"; 0 is a stale expectation, since the stream is at version 1.
        var stale = await _eventStore.AppendEventsAsync(aggregateId, batch, 0);

        stale.IsFailure.Should().BeTrue();
        var version = await _eventStore.GetVersionAsync(aggregateId);
        version.Value.Should().Be(1);
    }

    private static List<IDomainEvent> BuildEvents(string aggregateId, int count, int firstVersion = 1) =>
        Enumerable.Range(firstVersion, count).Select(i => new TestEvent
        {
            EventId = Guid.NewGuid(),
            AggregateId = aggregateId,
            AggregateType = "TestAggregate",
            OccurredOn = DateTimeOffset.UtcNow,
            AggregateVersion = i,
            Data = $"Event {i}"
        }).Cast<IDomainEvent>().ToList();

    [RequiresDockerFact]
    public async Task GetStatisticsAsync_ShouldReturnAccurateStatistics()
    {
        // Arrange - Clean table first for accurate statistics
        await CleanTestTableAsync();

        var aggregateId1 = Guid.NewGuid().ToString();
        var aggregateId2 = Guid.NewGuid().ToString();

        var events1 = Enumerable.Range(1, 3).Select(i => new TestEvent
        {
            EventId = Guid.NewGuid(),
            AggregateId = aggregateId1,
            AggregateType = "TestAggregate",
            OccurredOn = DateTimeOffset.UtcNow,
            AggregateVersion = i,
            Data = $"Event {i}"
        }).Cast<IDomainEvent>().ToList();

        var events2 = Enumerable.Range(1, 2).Select(i => new TestEvent
        {
            EventId = Guid.NewGuid(),
            AggregateId = aggregateId2,
            AggregateType = "TestAggregate",
            OccurredOn = DateTimeOffset.UtcNow,
            AggregateVersion = i,
            Data = $"Event {i}"
        }).Cast<IDomainEvent>().ToList();

        await _eventStore!.AppendEventsAsync(aggregateId1, events1, 0);
        await _eventStore.AppendEventsAsync(aggregateId2, events2, 0);

        // Act
        var result = await _eventStore.GetStatisticsAsync();

        // Assert
        if (!result.IsSuccess)
        {
            Console.WriteLine($"GetStatisticsAsync failed: {result.Error.Code} - {result.Error.Message}");
        }
        result.IsSuccess.Should().BeTrue();
        result.Value.TotalAggregates.Should().Be(2);
        result.Value.TotalEvents.Should().Be(5);
        result.Value.AggregateStatistics.Should().ContainKey(aggregateId1);
        result.Value.AggregateStatistics.Should().ContainKey(aggregateId2);
        result.Value.AggregateStatistics[aggregateId1].EventCount.Should().Be(3);
        result.Value.AggregateStatistics[aggregateId2].EventCount.Should().Be(2);
    }

    [RequiresDockerFact]
    public async Task GetEventsAsync_WhenEventsHaveNullTenant_AndReaderHasTenantContext_StillReturnsEvents()
    {
        // Regression for the live "Application not found" / "Environment not found" deploy bug:
        // events appended WITHOUT a tenant context (sagas, provisioning, background work) are
        // stored with tenant_id = NULL. A later reader that DOES have a tenant context (an HTTP
        // request, or the BuildAndDeploy background worker's NexusTenantScope) must still load
        // that aggregate's stream — otherwise the per-aggregate read filter
        // "(@TenantId IS NULL OR tenant_id = @TenantId)" silently drops the NULL-tenant rows
        // ((<orgId> IS NULL OR NULL = <orgId>) => NULL => excluded) and every load 404s.
        // The per-aggregate read must tolerate NULL tenant_id, matching PostgreSqlStreamingEventStore.

        // Arrange: append with the default store (no tenant context => tenant_id NULL in the DB).
        var aggregateId = Guid.NewGuid().ToString();
        var events = Enumerable.Range(1, 2).Select(i => new TestEvent
        {
            EventId = Guid.NewGuid(),
            AggregateId = aggregateId,
            AggregateType = "TestAggregate",
            OccurredOn = DateTimeOffset.UtcNow,
            AggregateVersion = i,
            Data = $"Event {i}"
        }).Cast<IDomainEvent>().ToList();

        (await _eventStore!.AppendEventsAsync(aggregateId, events, 0)).IsSuccess.Should().BeTrue();

        // A second store that DOES carry a tenant context (simulates request/worker scope).
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(Guid.NewGuid().ToString());
        await using var tenantScopedStore = new PostgreSqlEventStore(
            _options!,
            _eventDeserializer!,
            Substitute.For<ILogger<PostgreSqlEventStore>>(),
            tenantContext);

        // Act
        var eventsForTenantReader = await tenantScopedStore.GetEventsAsync(aggregateId);
        var versionForTenantReader = await tenantScopedStore.GetVersionAsync(aggregateId);
        var existsForTenantReader = await tenantScopedStore.ExistsAsync(aggregateId);

        // Assert: NULL-tenant (un-stamped) events remain visible to a tenant-scoped reader.
        eventsForTenantReader.IsSuccess.Should().BeTrue();
        eventsForTenantReader.Value.Should().HaveCount(2);
        versionForTenantReader.IsSuccess.Should().BeTrue();
        versionForTenantReader.Value.Should().Be(2);
        existsForTenantReader.IsSuccess.Should().BeTrue();
        existsForTenantReader.Value.Should().BeTrue();
    }

    /// <summary>
    /// Appends two events to a fresh stream, so a read can be observed on known content.
    /// </summary>
    private async Task AppendTwoEventsAsync(string aggregateId)
    {
        var events = new List<IDomainEvent>
        {
            new TestEvent
            {
                EventId = Guid.NewGuid(),
                AggregateId = aggregateId,
                AggregateType = "TestAggregate",
                OccurredOn = DateTimeOffset.UtcNow,
                AggregateVersion = 1,
                Data = "First event"
            },
            new TestEvent
            {
                EventId = Guid.NewGuid(),
                AggregateId = aggregateId,
                AggregateType = "TestAggregate",
                OccurredOn = DateTimeOffset.UtcNow,
                AggregateVersion = 2,
                Data = "Second event"
            }
        };

        var appendResult = await _eventStore!.AppendEventsAsync(aggregateId, events, 0);
        appendResult.IsSuccess.Should().BeTrue();
    }

    /// <summary>
    /// Builds a second store over the same table whose deserializer always fails with the given
    /// error. Reading through it exercises the failure path without disturbing the shared
    /// deserializer the other tests rely on.
    /// </summary>
    private PostgreSqlEventStore StoreThatFailsToDeserialize(Error error)
    {
        var deserializer = Substitute.For<IEventDeserializer>();
        deserializer.TryDeserializeEvent(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Result.Failure<IDomainEvent>(error));

        return new PostgreSqlEventStore(_options!, deserializer, Substitute.For<ILogger<PostgreSqlEventStore>>());
    }

    private static Error TypeNotWhitelisted() =>
        Error.Validation("EventDeserializer.TypeNotWhitelisted", "Event type is not whitelisted");

    [RequiresDockerFact]
    public async Task GetEventsAsync_WhenTypeIsNotResolved_FailsInsteadOfReturningATruncatedStream()
    {
        // Arrange
        var aggregateId = Guid.NewGuid().ToString();
        await AppendTwoEventsAsync(aggregateId);
        await using var reader = StoreThatFailsToDeserialize(TypeNotWhitelisted());

        // Act
        var result = await reader.GetEventsAsync(aggregateId);

        // Assert — a stream that cannot be read whole is not a success carrying fewer events.
        result.IsSuccess.Should().BeFalse();
        result.Error.Code.Should().Be("EventStore.EventTypeUnresolved");
        result.Error.Message.Should().Contain(aggregateId);
        result.Error.Message.Should().Contain(nameof(TestEvent));
    }

    [RequiresDockerFact]
    public async Task GetEventsAsyncFromVersion_WhenTypeIsNotResolved_Fails()
    {
        // Arrange
        var aggregateId = Guid.NewGuid().ToString();
        await AppendTwoEventsAsync(aggregateId);
        await using var reader = StoreThatFailsToDeserialize(TypeNotWhitelisted());

        // Act
        var result = await reader.GetEventsAsync(aggregateId, 0L);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Error.Code.Should().Be("EventStore.EventTypeUnresolved");
    }

    [RequiresDockerFact]
    public async Task GetEventsAsyncPaged_WhenTypeIsNotResolved_Fails()
    {
        // Arrange
        var aggregateId = Guid.NewGuid().ToString();
        await AppendTwoEventsAsync(aggregateId);
        await using var reader = StoreThatFailsToDeserialize(TypeNotWhitelisted());

        // Act
        var result = await reader.GetEventsAsync(aggregateId, 0, 10);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Error.Code.Should().Be("EventStore.EventTypeUnresolved");
    }

    [RequiresDockerFact]
    public async Task GetEventsInRangeAsync_WhenTypeIsNotResolved_Fails()
    {
        // Arrange
        var aggregateId = Guid.NewGuid().ToString();
        await AppendTwoEventsAsync(aggregateId);
        await using var reader = StoreThatFailsToDeserialize(TypeNotWhitelisted());

        // Act
        var result = await reader.GetEventsInRangeAsync(aggregateId, 1L, 2L);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Error.Code.Should().Be("EventStore.EventTypeUnresolved");
    }

    [RequiresDockerFact]
    public async Task GetLastEventAsync_WhenTypeIsNotResolved_NamesTheCauseInsteadOfBeingGeneric()
    {
        // Arrange
        var aggregateId = Guid.NewGuid().ToString();
        await AppendTwoEventsAsync(aggregateId);
        await using var reader = StoreThatFailsToDeserialize(TypeNotWhitelisted());

        // Act
        var result = await reader.GetLastEventAsync(aggregateId);

        // Assert — this method already failed on this case; only the code and message improve.
        result.IsSuccess.Should().BeFalse();
        result.Error.Code.Should().Be("EventStore.EventTypeUnresolved");
        result.Error.Message.Should().NotBe("Failed to deserialize last event");
    }

    [RequiresDockerFact]
    public async Task GetEventsAsync_WhenPayloadCannotBeRead_IsDistinguishedFromAnUnresolvedType()
    {
        // Arrange — a known type whose payload is unreadable is a corrupted row, not a
        // deployment problem, and an operator must tell the two apart without reading logs.
        var aggregateId = Guid.NewGuid().ToString();
        await AppendTwoEventsAsync(aggregateId);
        await using var reader = StoreThatFailsToDeserialize(
            Error.Failure("EventDeserializer.InvalidPayload", "Unexpected end of JSON input"));

        // Act
        var result = await reader.GetEventsAsync(aggregateId);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Error.Code.Should().Be("EventStore.DeserializationFailed");
        result.Error.Message.Should().Contain("Unexpected end of JSON input");
    }

    [RequiresDockerFact]
    public async Task GetEventsAsync_WhenEveryTypeResolves_StillReturnsTheWholeStream()
    {
        // Arrange — the nominal path must be untouched by the failure propagation.
        var aggregateId = Guid.NewGuid().ToString();
        await AppendTwoEventsAsync(aggregateId);

        // Act
        var result = await _eventStore!.GetEventsAsync(aggregateId);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().HaveCount(2);
    }

    /// <summary>
    /// Test event class for integration testing.
    /// </summary>
    private sealed class TestEvent : IDomainEvent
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
