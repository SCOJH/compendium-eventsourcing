# Changelog

All notable changes to this repository are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Versions are git tags
with a `v` prefix, read by MinVer (see `docs/RELEASE.md`); this file starts with
the change below, earlier releases are described by their GitHub Release notes.

## [Unreleased]

### Upgrading from 1.0.2

1.0.2 is the last version on nuget.org; 1.1.0-preview.1 and 1.1.0-preview.3 only
reached GitHub Packages. Read this before moving from any of them.

- **A projection built by an earlier version may have missed events, and has to be
  rebuilt.** Its stream skipped one event after every full batch (`BatchSize`, 1000 by
  default), and every event it could not read. The checkpoint of the projection is past
  them, so upgrading alone does not bring them back. Only a projection that never read a
  full batch, nor an unreadable event, is safe. The events themselves are all in the
  table, and aggregates are loaded without the stream.
  Rebuild with `Compendium.Infrastructure` 1.0.5-preview.5 or later, which this package
  asks for: `RebuildProjectionAsync` of the versions before it empties the read model and
  leaves it empty.
- **An aggregate with an event that cannot be read no longer loads.** The other events were
  returned as if they were all of them. `GetEventsAsync` and its variants now return
  `EventStore.EventTypeUnresolved` or `EventStore.DeserializationFailed`, and the stream
  of the projections stops in front of the event. Register every event type before
  upgrading.
- **Events are written under their logical name** (`[EventTypeName]`) when they have one.
  Rows written before stay readable. The other way round, 1.0.2 and the framework it came
  with cannot be put back once such events are written: they do not know these names and
  skip the events.
- **From 1.0.2, Npgsql 9.0.4 becomes 10.0.3 and Dapper 2.1.35 becomes 2.1.86**, on
  `net9.0` too, and that reaches the SQL of the application. Npgsql 10 reads a `date` as `DateOnly` and a
  `time` as `TimeOnly` where it used to give `DateTime` and `TimeSpan`: a Dapper record
  with a `DateTime` for a `date` column, a `dynamic` row or an `ExecuteScalar` that is
  cast throws at run time. `GetDateTime`, `GetFieldValue<DateTime>` and `timestamptz` do
  not change. Its metrics and traces have new names. See the
  [notes of Npgsql 10](https://www.npgsql.org/doc/release-notes/10.0.html), which also
  give the way back to the old mapping.
- **`Compendium.*` 1.0.0 becomes 1.0.5-preview.5**, a preview: a project with a stable
  version of its own that references this package gets the warning NU5104 when it is packed.

### Fixed

- **The stream of the projections has no gap after a full batch.** The next read started
  one position too far and skipped the event right after the batch: one in a thousand with
  the default `BatchSize`, for every projection that reads more than one batch.
- **The stream has no gap in front of an event it cannot read either.** It stopped there,
  but dropped the whole batch, readable events included; they are now handed over first.
  A deserializer that throws stops the stream like one that returns a failure, instead of
  skipping the event.
- **An append that cannot reach the database returns an error.** It threw an
  `NpgsqlException` when the connection could not be opened, unlike the reads. A
  cancellation still throws.
- **A process frozen in the middle of an append does not stop the others.** Below 500
  events an append is one `INSERT`, without a transaction around it. Before, the locks it
  held, the one of a trigger that puts the appends in order for example, lasted until a
  `COMMIT` that never came. The optimistic concurrency is unchanged: it always relied on
  the unique index on `(stream_id, version)`, never on the transaction, so a table created
  by hand needs that index. A trigger that drops some of the rows of an append is the one
  case that differs: the others are now written although the append returns
  `EventStore.InsertionFailed`. From 500 events on, `COPY` and its transaction stay.
- **An append of 500 events or more works.** It failed every time in 1.0.2 and in the
  previews ("The connection is already in state 'Copy'"), and nothing was written. It is
  now tested on a real PostgreSQL, up to 100,000 events.
- The project and repository URLs of the package name `SCOJH/compendium-eventsourcing`.

### Added

- **`PostgreSqlEventStore` takes the `NpgsqlDataSource` of the application**, as a last
  optional parameter, so that both share one pool; the stream built around the store uses
  it too. `AddPostgreSqlEventStore` does not take one that is merely registered in the
  container, since it may be the one of another database; the README shows how to pass it.
  Projections, checkpoints and sagas still open the pool of their connection string. The
  constructor of 1.0.2 is kept for assemblies compiled against it.

### Changed

- **An error of the event store says whether another attempt makes sense.** What the
  driver calls transient, and a server that became read-only, now has the type
  `Unavailable`; everything else keeps `Failure`. Codes and messages are the same. Code
  that tests `Error.Type == ErrorType.Failure`, or maps the type to an HTTP status, sees
  the difference: a lost connection becomes a 503, say, where it was a 500. After an append,
  `Unavailable` does not say that nothing was written; retry with the same expected
  version, never with -1. Projections, checkpoints and sagas still return `Failure`.
- **The release publishes nothing before everything is checked**: the version is free on
  nuget.org, the credential is there, then nuget.org, the GitHub Release, and the copy on
  GitHub Packages last. A version that exists already stops it instead of being skipped.
- **`Compendium.Adapters.PostgreSQL` now targets `net9.0` and `net10.0`.** .NET 9
  (STS) leaves support on 2026-11-10; .NET 10 is the LTS consumers are moving to,
  and `net9.0` stays for the transition only (dropping it is a later ticket).
  `global.json` moves to the .NET 10 SDK (10.0.100 or any later 10.0 feature
  band), which builds both targets; the CI and release workflows install the
  .NET 9 SDK beside it for its runtime, and `scripts/run-tests.sh` runs every
  test project once per target, with one `.trx` per (assembly, target) and one
  report row each. `Microsoft.Extensions.*` is pinned once per target in
  `Directory.Packages.props`: the `net9.0` dependency group of the package asks
  for 9.0.19 — the three pins Dependabot had moved to 10.0.12 on the single
  `net9.0` target (`DependencyInjection.Abstractions`, `Logging.Abstractions`,
  `Options`) go back to the 9.x line, so .NET 9 consumers are no longer asked for
  10.x packages — and the `net10.0` group asks for 10.0.12, which Npgsql 10.0.3
  requires there (`Microsoft.Extensions.Logging.Abstractions >= 10.0.0`). The
  `net10.0` target also references `Microsoft.Extensions.Hosting.Abstractions`
  10.0.12 directly: `Compendium.Infrastructure` 1.0.5-preview.5 (a `net9.0`-only
  package) asks for 9.0.19 while its own dependency `OpenTelemetry.Extensions.Hosting`
  1.18.0 asks for `>= 10.0.0` on `net10.0`, a downgrade NuGet refuses (NU1605);
  the `net9.0` group does not carry it. The `Compendium.*` framework packages stay
  at 1.0.5-preview.5 (`net9.0` assets, which `net10.0` consumes as such). No API
  change. (NET10-01, agent-spot/backlog#363)

### Known limits

- **Two appends at the same time can become visible in the reverse order of their
  positions**, and a projection that is reading at that moment skips the later one for
  good. PostgreSQL gives a position at the insert and shows the row at the commit. The
  window is short with one `INSERT` per append and longer with `COPY` or with inserts the
  application makes in its own transaction. No version of this package closes it; a
  service that cannot live with it takes a lock in a `BEFORE INSERT ... FOR EACH
  STATEMENT` trigger (`pg_advisory_xact_lock`), at the price of one append at a time.
- **`AutoCreateSchema` gives its unique indexes to one event table per schema.** Their
  names do not contain the name of the table, so the second table of a schema silently
  gets none, and two writers can write the same version of a stream there. Create
  the indexes of a second table by hand, or give it a schema of its own.
