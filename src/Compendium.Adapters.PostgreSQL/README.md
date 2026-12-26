# `Compendium.Adapters.PostgreSQL`

PostgreSQL adapter for the [Compendium](https://github.com/SCOJH/Compendium) event-sourcing framework. JSONB-backed event store + projection checkpoint store + streaming event store + saga process-manager repository, all on raw [Npgsql](https://github.com/npgsql/npgsql).

Originally extracted from `sassy-solutions/compendium` per ADR-0006 (multi-repo adapter split); now maintained in the [`SCOJH/compendium-eventsourcing`](https://github.com/SCOJH/compendium-eventsourcing) domain repo per ADR-0007 (repo-per-domain topology). See `MIGRATION.md` at the repo root for provenance.

## What's in this package

| Component | Implements | Purpose |
|---|---|---|
| `PostgreSqlEventStore` | `IEventStore` | Durable event storage with optimistic concurrency, tenant isolation, JSONB payload |
| `PostgreSqlStreamingEventStore` | `IStreamingEventStore` | Global-position cursor for projection rebuilds + live processing |
| `PostgreSqlProjectionStore` | `IProjectionStore` | Projection checkpoints + snapshots + state |
| `PostgreSqlProjectionCheckpointStore` | `IProjectionCheckpointStore` | Fine-grained per-`(projection, aggregate)` checkpoints |
| `PostgresProcessManagerRepository` | `IProcessManagerRepository` | Durable saga state with typed-state reload |
| `RowLevelSecurityExtensions` | — | SQL-injection-safe tenant filter construction |

## Install

```bash
dotnet add package Compendium.Adapters.PostgreSQL
```

```csharp
services.AddPostgreSqlEventStore(builder.Configuration.GetConnectionString("Events")!);
```

See [`docs/README.md`](https://github.com/SCOJH/compendium-eventsourcing/blob/main/docs/README.md) for full configuration (connection string, schema name, table name, BatchSize, multi-tenancy).

Coming from 1.0.2 or earlier: projections may have missed events and have to be rebuilt, and the package brings Npgsql 10.
Read [the changelog](https://github.com/SCOJH/compendium-eventsourcing/blob/main/CHANGELOG.md) before upgrading.

## One connection pool for the application

The event store opens a pool of its own from its connection string. To share the `NpgsqlDataSource` of the application, register
the store again and pass it:

```csharp
services.AddPostgreSqlEventStore(options => options.ConnectionString = connectionString);
services.AddSingleton(provider => ActivatorUtilities.CreateInstance<PostgreSqlEventStore>(
    provider, provider.GetRequiredService<NpgsqlDataSource>()));
```

A data source that is only registered in the container is not used, because it may be the one of another database. The connection
string stays mandatory. Projections, checkpoints and sagas use it, not the data source.

## Errors

An error of the event store has the type `Unavailable` when another attempt may succeed, and `Failure` when the database will refuse
again. After an append, `Unavailable` does not say that nothing was written: the answer may have been lost on its way. Retry with the
same expected version, and a conflict then tells that the events are there; with `-1` they would be written twice.

## Stored event names

The `event_type` column holds the **logical name** the `IEventTypeRegistry` gives an event
(`GetLogicalName`): the value of its `[EventTypeName("…")]` attribute when it carries one, its
`AssemblyQualifiedName` otherwise. An event without the attribute is therefore written exactly as
before.

Rows already written under an `AssemblyQualifiedName` are never rewritten, and stay readable: the
registry indexes each registered type under both names, so a stream mixing the two forms is read
back whole. `AddPostgreSqlEventStore` wires the registry in; a `PostgreSqlEventStore` constructed by
hand without one keeps writing `AssemblyQualifiedName`s and logs a warning once.

## Versioning

Versions 1.1.0 and later come from this repository, 1.0.x from the ones it replaces. Versions are driven by git tags via [MinVer](https://github.com/adamralph/minver) — see [`docs/RELEASE.md`](https://github.com/SCOJH/compendium-eventsourcing/blob/main/docs/RELEASE.md).

## Repository conventions

| Aspect | Choice |
|---|---|
| Target | .NET 9 and .NET 10, C# 13 |
| DB driver | [Npgsql 10.0.x](https://www.nuget.org/packages/Npgsql) + [Dapper 2.1.x](https://www.nuget.org/packages/Dapper) |
| Test framework | xUnit + AwesomeAssertions + NSubstitute |
| Integration tests | [Testcontainers](https://dotnet.testcontainers.org) (Docker required) |
| Result pattern | `Result<T>` from `Compendium.Core` |

## Build & test locally

```bash
# Unit tests — no Docker required.
dotnet test --filter "FullyQualifiedName!~IntegrationTests"

# Integration tests — Docker must be running (TestContainers spins up PostgreSQL).
dotnet test --filter "FullyQualifiedName~IntegrationTests"
```

The integration suite covers PG-specific behaviour that can't be tested against an in-memory implementation: JSONB serialisation round-trip, schema bootstrap, `WHERE global_position > @x` cursor semantics, tenant-filter SQL injection, snapshot UPSERT, process-manager state-row updates.

## License

[MIT](LICENSE) — Copyright © 2026 Sassy Solutions.
