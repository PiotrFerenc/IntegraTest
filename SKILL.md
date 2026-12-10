---
name: integratest
description: Write ASP.NET Core integration tests with the IntegraTest library (WebApplicationFactory wrapper). Use when asked to create, extend or fix integration tests in a .NET project that references IntegraTest — replacing/mocking services (NSubstitute), swapping a DbContext for InMemory/SQLite/SQL Server, seeding and asserting data via CRUD helpers, running tests in parallel, faking authentication/roles (`WithFakeAuth`, `AsUser`), stubbing outgoing HTTP calls (`WithHttpStub`), waiting for Hangfire background jobs before asserting (`WithHangfire`, `app.Hangfire().WaitForIdleAsync()`), adding global before-all/after-all hooks, or using a shared SQL Server database with FluentMigrator migrations and Respawn data reset.
---

# IntegraTest – agent guide

Library for ASP.NET Core integration tests on top of `WebApplicationFactory`. Target `net10.0`, framework-agnostic core (examples use xUnit). Full docs with all examples: `README.md`.

Projects:
- `IntegraTest` – core (`TestApp`, `TestAppBuilder`, `DbAccess`, `DbProviders`, `TestSession`, NSubstitute `WithMock`, `WithFakeAuth`/`AsUser`, `WithHttpStub`).
- `IntegraTest.Hangfire` – `.WithHangfire()` (per-app in-memory storage, job tracking, no auto-retry, the app's own `AddHangfire(...)` callback is NOT executed so e.g. `UseSqlServerStorage(appsettings cs)` never connects); `await app.Hangfire().WaitForIdleAsync()` waits for all jobs enqueued via `IBackgroundJobClient` and throws `HangfireJobFailedException` on failure; `app.Hangfire().Find<T>(x => x.M(args))`, `.Jobs/.Succeeded/.Failed`. Needs injected `IBackgroundJobClient` (not static `BackgroundJob`), server must run in the app (`o.StartServer = true` if it doesn't).
- `IntegraTest.SqlServer` – shared SQL Server database created once + FluentMigrator migrations + Respawn reset (`SqlServerTestDatabase`, `WithSqlServerDatabase`).

## Prerequisites (check before writing tests)
1. The app under test exposes its entry point: `public partial class Program;` at the end of `Program.cs`.
2. Test project references `IntegraTest` (and `IntegraTest.SqlServer` / `IntegraTest.Hangfire` if needed) and the app project.
3. EF / Mvc.Testing package versions match the .NET version (10.0.x for net10.0).

## Core rules
- Builder is **immutable**: every `With*` returns a new builder. Put shared config in a `static readonly TestAppBuilder<Program> Base`, add per-test config on top.
- One `BuildAsync()` = one isolated host + one isolated DB (unique InMemory name / own SQLite connection). Always `await using var app = ...` so resources are disposed.
- Never share `TestApp` instances between parallel tests.
- Mocks via `WithMock<T>` are created **per app**; get them with `app.Mock<T>()`. Don't create mocks in static fields.
- `WithService*`/`WithMock` remove existing registrations of that type first, and run after the app's own registrations.

## Standard test skeleton
```csharp
private static readonly TestAppBuilder<Program> Base = TestApp.For<Program>()
    .WithEnvironment("Testing");

[Fact]
public async Task Post_creates_todo()
{
    await using var app = await Base
        .WithMock<IClock>(c => c.Now.Returns(new DateTime(2030, 1, 1)))
        .WithInMemoryDatabase<AppDb>()                       // or WithSqliteDatabase / WithDatabase(provider)
        .BuildAsync();

    // arrange
    await app.Db<AppDb>().Seed(new Todo { Title = "existing" });

    // act
    var res = await app.CreateClient().PostAsJsonAsync("/todos", new TodoDto("new"));

    // assert
    res.EnsureSuccessStatusCode();
    Assert.Equal(2, await app.Db<AppDb>().Count<Todo>());
}
```

## API cheat sheet
Builder (`TestApp.For<TProgram>()`):
- `.WithEnvironment(name)`, `.WithSetting(key, value)`, `.ConfigureServices(s => ...)`
- `.WithService<T>(instance)`, `.WithService<T>(sp => ..., lifetime)`, `.WithService<T, TImpl>(lifetime)`
- `.WithMock<T>(setup?)` – NSubstitute substitute per app
- `.WithDatabase<TCtx>(provider?, seed?, ensureCreated = true)`; shortcuts `.WithInMemoryDatabase<TCtx>(seed?)`, `.WithSqliteDatabase<TCtx>(seed?)`
- `.WithFakeAuth(replaceExistingSchemes = true)` – fake authentication; identity set per client with `client.AsUser(id, roles?, claims?, name?)` / `client.AsAnonymous()`
- `.WithHttpStub(h => ...)` – stubs for outgoing `IHttpClientFactory` calls (can be called repeatedly; rules accumulate)
- `.WithSqlServerDatabase<TProgram, TCtx>(db, seed?, resetBeforeStart = false)` – extension from `IntegraTest.SqlServer`
- `.WithHangfire(o => ...)` – extension from `IntegraTest.Hangfire` (options: `Timeout`, `Storage`, `StartServer`)
- `.With(Step)` – custom step returning `StepResult(Services, Host, AfterStart, Resource)`
- `.BuildAsync()` → `TestApp<TProgram>`

App: `CreateClient()`, `Factory`, `Services`, `Mock<T>()`, `Http` (stubs + recorded requests), `InScope(sp => ...)`, `Db<TCtx>()`.

`DbAccess<TCtx>` (each call uses a fresh DI scope): `Create`, `CreateMany`, `Seed(params object[])`, `Find<T>(keys)`, `All<T>()`, `Query<T,R>(q => ...)`, `Count<T>(filter?)`, `Exists<T>(filter)`, `Update(entity)`, `Update<T>(key, mutate)`, `Delete(entity)`, `DeleteByKey<T>(keys)`, `Clear<T>()`, escape hatches `Use(ctx => ...)` and `Commit(ctx => ...)` (runs SaveChanges).

DB providers: `DbProviders.InMemory`, `SqliteInMemory`, `SqliteFile`, `Custom(configure, cleanup?)`. A `DbProvider` is `string uniqueName -> DbSession`.

## Extension methods (all)
| Method | Extends | Package | Purpose |
|---|---|---|---|
| `WithFakeAuth(replaceExistingSchemes = true)` | `TestAppBuilder<T>` | IntegraTest | enables fake authentication handler |
| `AsUser(userId, roles?, claims?, name?)` | `HttpClient` | IntegraTest | sets the test identity on that client (needs `WithFakeAuth`) |
| `AsAnonymous()` | `HttpClient` | IntegraTest | removes the test identity |
| `WithSqlServerDatabase<TProgram, TCtx>(db, seed?, resetBeforeStart = false)` | `TestAppBuilder<T>` | IntegraTest.SqlServer | uses the shared migrated SQL Server DB |
| `WithHangfire(configure?)` | `TestAppBuilder<T>` | IntegraTest.Hangfire | per-app Hangfire storage, job tracking, no auto-retry |
| `Hangfire()` | `TestApp<T>` | IntegraTest.Hangfire | returns `HangfireTestHarness` for waiting/asserting on jobs |

All other `With*` methods (`WithEnvironment`, `WithSetting`, `WithService*`, `WithMock`, `WithDatabase`, `WithInMemoryDatabase`, `WithSqliteDatabase`, `WithHttpStub`, `With`) are instance methods of `TestAppBuilder<T>` (see cheat sheet).

## Hangfire jobs (IntegraTest.Hangfire)
```csharp
await using var app = await Base.WithInMemoryDatabase<AppDb>().WithHangfire().BuildAsync();

await app.CreateClient().PostAsync("/todos/1/shout", null);   // endpoint enqueues via IBackgroundJobClient
await app.Hangfire().WaitForIdleAsync();                      // wait for ALL jobs (incl. nested/continuations)

Assert.Equal("KUP MLEKO", (await app.Db<AppDb>().All<Todo>()).Single().Title);       // data updated by the job
Assert.Single(app.Hangfire().Find<ITodoJobs>(x => x.Shout(1)), j => j.IsSucceeded);   // job ran with these args
```
- `WithHangfire(o => ...)`: `o.Configure = c => ...` (global Hangfire settings to apply in tests — serializer, filters; the app's own `AddHangfire` callback is NOT run, so those settings are lost unless given here; do not call `UseStorage` there; it runs on the shared static config for every app, so it must be idempotent), `o.WorkerCount` (default **2**; Hangfire's own default is ~20 dedicated threads per app, wasteful with many parallel apps; only honoured when the app calls `AddHangfireServer()` without its own options), `o.SchedulePollingInterval`, `o.Timeout` (default 10 s), `o.Storage = () => JobStorage` (default: own `InMemoryStorage` per app, disposed with the app), `o.StartServer = true` (only if the app does not call `AddHangfireServer` itself, otherwise two servers run).
- `app.Hangfire()`: `WaitForIdleAsync(timeout?, ct)`, `Jobs` / `Succeeded` / `Failed` (`HangfireJob`: `Id`, `State`, `Job`, `Error`, `IsSucceeded`, `IsFailed`), `Find<T>(x => x.Method(args))` (sync and `Task` overloads; matches type, method and serialized args, any state).
- A failed job makes `WaitForIdleAsync` throw `HangfireJobFailedException` immediately (message has job, args, stack trace); timeout throws `TimeoutException` listing job states. Auto-retry is disabled in tests (a `[AutomaticRetry]` attribute on the method still applies). Hangfire logs are silenced when `JobStorage` is resolved and right before the server's hosted service is created and started (static logger would break after the first app is disposed). The `TimeoutException` also lists Hangfire servers registered in the storage (with workers/heartbeat), queue lengths and thread-pool state: `Serwery w storage: 0` means the server never started (diagnostics are capped at 2 s so a slow custom storage does not delay the exception).
- Requires injected `IBackgroundJobClient`; static `BackgroundJob.*` / `RecurringJob.*` use the global `JobStorage.Current`, which `WithHangfire` deliberately does not set (shared between parallel apps) → they do not work in tests. Jobs are activated from the app's DI (a custom `JobActivator` registered by the app is kept). `Scheduled` (delayed) jobs are ignored by `WaitForIdleAsync`.
- **App on SQL Server, Hangfire in memory** (the usual request: "DbContext on SqlServer, Hangfire on InMemory"): combine `WithSqlServerDatabase` and `WithHangfire`; the app's `UseSqlServerStorage(...)` callback is not run, so Hangfire never touches the appsettings connection string:
```csharp
await using var app = await Base                                  // Base = TestApp.For<Program>().WithHangfire()
    .WithSqlServerDatabase<Program, AppDb>(Setup.Db)              // DbContext -> shared migrated SQL Server DB
    .BuildAsync();                                                // JobStorage -> per-app InMemoryStorage (from WithHangfire)
var todo = await app.Db<AppDb>().Create(new Todo { Title = $"x {Guid.NewGuid():N}" });   // shared DB -> unique data
await app.CreateClient().PostAsync($"/todos/{todo.Id}/shout", null);
await app.Hangfire().WaitForIdleAsync();
```
  Real SQL Server Hangfire storage in tests only when testing storage behavior itself: `o.Storage = () => new SqlServerStorage(cs)` (separate DB/schema per test run).

## Fake authentication
```csharp
await using var app = await Base.WithFakeAuth().BuildAsync();   // replaces ALL existing auth schemes by default
var anon  = app.CreateClient();                                  // 401 on [Authorize]
var admin = app.CreateClient().AsUser("1", roles: ["Admin"], name: "Ala", claims: new Dictionary<string,string>{["tenant"]="acme"});
client.AsAnonymous();                                            // drop identity
```
Identity is sent in `X-Test-*` headers set per client; always call `WithFakeAuth()` on the builder, otherwise `AsUser` does nothing.

## Outgoing HTTP stubs
```csharp
.WithHttpStub(h =>
{
    h.Get("https://api.x.test/rate").ReturnsJson(new { rate = 4.2 });
    h.Post("https://api.x.test/pay/*").Returns(HttpStatusCode.Created, "{}", "application/json");
    h.Get("https://api.x.test/down").Fails();
})
app.Http.Calls(HttpMethod.Get, "https://api.x.test/rate");   // verify
app.Http.Requests;                                           // all recorded requests (Method, Uri, Body, Headers)
```
Replaces handlers of every `IHttpClientFactory` client; an unmatched request throws with the list of stubs (no accidental network). Last matching rule wins; trailing `*` = prefix; query ignored unless in the pattern. Does not cover `new HttpClient()` inside the app.

## Global before-all / after-all
Register once, as early as possible, in a `[ModuleInitializer]`:
```csharp
TestSession.OnStart(async () => { /* once, before first test */ });
TestSession.OnEnd(async () => { /* once, after last test, reverse registration order */ });
```
`OnStart` runs lazily on the first `BuildAsync()` (parallel tests wait). Calling `OnStart` after the session started throws. `OnEnd` runs on process exit or `TestSession.ShutdownAsync()`.

## SQL Server + FluentMigrator (shared DB, created once)
```csharp
[ModuleInitializer]
internal static void Init() =>
    Setup.Db = SqlServerTestDatabase.Register(new SqlServerTestDatabaseOptions
    {
        ServerConnectionString = "Server=...;User Id=sa;Password=...;TrustServerCertificate=true",
        MigrationAssemblies = [typeof(SomeMigration).Assembly],
        // DatabaseName, DropOnEnd, ConfigureRunner are optional
    });

await using var app = await Base.WithSqlServerDatabase<Program, AppDb>(Setup.Db).BuildAsync();
```
- DB is created and migrated **once** per process, dropped at the end (`DropOnEnd`), and **shared** by all tests → use unique data per test or `Db<T>().Clear<T>()`; never assume an empty table in parallel tests.
- `EnsureCreated` is disabled for it; schema comes from migrations. The EF model must match the migrations.
- Needs CREATE/DROP DATABASE permissions. Database name: letters, digits, `_` only.
- `await Setup.Db.ResetAsync()` (Respawn) wipes all data but keeps schema and `VersionInfo`; `WithSqlServerDatabase(db, resetBeforeStart: true)` resets before the seed. Reset is **not parallel-safe** on the shared DB → put such test classes in one `[Collection("sql")]`.
- Repo tests for it run only when env `INTEGRATEST_SQLSERVER` (server connection string) is set.

## Choosing a DB provider
- Fast logic tests, no relational behavior: `InMemory` (no constraints/transactions!).
- Relational behavior (FKs, unique, SQL translation): `SqliteInMemory`.
- Production-like SQL / migrations: SQL Server via `IntegraTest.SqlServer`, or `DbProviders.Custom(o => o.UseNpgsql(...), cleanup)` for others.

## Which feature for which need
- Endpoint enqueues a Hangfire job and the test must assert its effect → `WithHangfire()` + `await app.Hangfire().WaitForIdleAsync()` before asserting. Add `WithHangfire()` to the base builder of all tests of that app (see Pitfalls).
- Endpoint behind `[Authorize]` / roles / claims → `WithFakeAuth()` + `AsUser(...)`.
- App calls an external API through `IHttpClientFactory` → `WithHttpStub`; assert with `app.Http.Calls(...)`.
- App depends on an internal service you want to control or verify → `WithMock<T>` (NSubstitute) or `WithService<T, TFake>`.
- Need a clean DB state per test on shared SQL Server → `resetBeforeStart: true` + sequential `[Collection]`; otherwise unique data per test.

## Pitfalls
- Forgetting `public partial class Program;` → `WebApplicationFactory` can't find the entry point.
- Using `ensureCreated: true` with migrated schemas (SQL Server) → conflicts; use `ensureCreated: false` (done by `WithSqlServerDatabase`).
- Asserting on entities returned by the app via the same tracked instance: `DbAccess` reads in a fresh scope, so re-read with `Find`/`All` after the act step.
- Shared SQL Server DB + parallel tests asserting `Count == N` → flaky; filter by test-specific data.
- Calling `AsUser` without `WithFakeAuth()` on the builder → requests stay anonymous/401.
- Expecting stubs for `new HttpClient()` → only `IHttpClientFactory` clients are intercepted.
- Using `resetBeforeStart`/`ResetAsync` in parallel test classes on the shared SQL Server DB → tests wipe each other's data.
- Asserting on job effects right after the HTTP call without `WaitForIdleAsync()` → race with the Hangfire server.
- App uses `AddHangfire`, but some test builders omit `WithHangfire()` → such an app leaves a disposed `LoggerFactory` in Hangfire's static `LogProvider`; the Hangfire server of a parallel test then fails in `BackgroundJobServer..ctor` (`ObjectDisposedException: LoggerFactory`), no server is registered and the job stays `Enqueued` until the timeout. Put `WithHangfire()` in the base builder of **every** test of an app that uses Hangfire; if a test must build such an app without it, restore the muted logger afterwards.
- `WithHangfire(o => o.StartServer = true)` in an app that already has `AddHangfireServer` → two servers.
- Reusing a mock across tests (static) → leaked calls/`Received` counts; always `WithMock` per app.
- `OnEnd` relies on `ProcessExit`; it is not guaranteed if the process is killed.

## Verify
Run `dotnet test` from the repo root (SQL Server tests are skipped unless `INTEGRATEST_SQLSERVER` is set).
