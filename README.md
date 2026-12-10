# IntegraTest

Mała biblioteka do testów integracyjnych ASP.NET Core oparta na `WebApplicationFactory`.

- podmiana / mockowanie serwisów (w tym NSubstitute)
- podmiana `DbContext` na InMemory, SQLite lub dowolny provider
- bezpieczne uruchamianie testów równolegle (osobna aplikacja i baza na test)
- niemutowalny, funkcyjny builder
- globalne akcje „przed wszystkimi testami” i „po wszystkich testach”
- helper CRUD na `DbContext`
- uwierzytelnianie w testach (`WithFakeAuth`, `client.AsUser(...)`)
- stuby wychodzących żądań HTTP (`WithHttpStub`)
- reset danych w bazie SQL Server (Respawn)
- oczekiwanie na joby Hangfire i asercje na ich wyniku (`IntegraTest.Hangfire`)

Target: `net10.0`. Rdzeń nie zależy od frameworka testowego (przykłady używają xUnit).

## Spis treści
1. [Wymagania](#1-wymagania)
2. [Pierwszy test](#2-pierwszy-test)
3. [Wspólna konfiguracja bazowa](#3-wspólna-konfiguracja-bazowa-i-równoległość)
4. [Środowisko i konfiguracja](#4-środowisko-i-konfiguracja)
5. [Podmiana serwisów](#5-podmiana-serwisów)
6. [Mockowanie (NSubstitute)](#6-mockowanie-nsubstitute)
7. [Baza danych](#7-baza-danych)
8. [CRUD – `DbAccess`](#8-crud--dbaccess)
9. [Globalne akcje start / koniec](#9-globalne-akcje-start--koniec)
10. [Własne kroki](#10-własne-kroki-with)
11. [Dostęp do DI](#11-dostęp-do-di)
12. [Ściąga API](#12-ściąga-api)
13. [Uwierzytelnianie w testach](#13-uwierzytelnianie-w-testach)
14. [Stuby wychodzących żądań HTTP](#14-stuby-wychodzących-żądań-http)
15. [Joby Hangfire](#15-joby-hangfire)
16. [Uwagi i ograniczenia](#16-uwagi-i-ograniczenia)

---

## 1. Wymagania

Testowana aplikacja musi udostępniać punkt wejścia. Przy top-level statements dodaj na końcu `Program.cs`:

```csharp
public partial class Program;
```

Projekt testowy referencjonuje `IntegraTest` oraz testowaną aplikację:

```bash
dotnet add tests/MyTests reference src/IntegraTest src/MyApi
```

> Wersje paczek EF / Mvc.Testing muszą odpowiadać wersji .NET (tu 10.0.x).

## 2. Pierwszy test

```csharp
using System.Net.Http.Json;
using IntegraTest;

public class TodoTests
{
    [Fact]
    public async Task Post_creates_todo()
    {
        await using var app = await TestApp.For<Program>()
            .WithInMemoryDatabase<AppDb>()
            .BuildAsync();

        var res = await app.CreateClient().PostAsJsonAsync("/todos", new TodoDto("kup mleko"));
        res.EnsureSuccessStatusCode();

        var todos = await app.Db<AppDb>().All<Todo>();
        Assert.Single(todos);
    }
}
```

`await using` zwalnia aplikację i zasoby (np. połączenie SQLite) po teście.

## 3. Wspólna konfiguracja bazowa i równoległość

Builder jest **niemutowalny** – każde `With*` zwraca nową instancję. Dlatego bazę można współdzielić
między testami (nawet równoległymi) i dokładać szczegóły per test:

```csharp
public class TodoTests
{
    private static readonly TestAppBuilder<Program> Base = TestApp.For<Program>()
        .WithEnvironment("Testing")
        .WithService<IClock, FakeClock>(ServiceLifetime.Singleton);

    [Fact]
    public async Task A()
    {
        await using var app = await Base.WithInMemoryDatabase<AppDb>().BuildAsync();
        // ...
    }

    [Fact]
    public async Task B()
    {
        await using var app = await Base.WithSqliteDatabase<AppDb>().BuildAsync();
        // ...
    }
}
```

Każde `BuildAsync()` tworzy osobny host i osobną bazę (unikalna nazwa InMemory / osobne połączenie SQLite),
więc testy nie widzą swoich danych. Równoległość w xUnit działa między klasami testowymi; wiele aplikacji
w jednym teście też jest OK:

```csharp
var counts = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
{
    await using var app = await Base.WithSqliteDatabase<AppDb>().BuildAsync();
    await app.CreateClient().PostAsJsonAsync("/todos", new TodoDto($"t{i}"));
    return await app.Db<AppDb>().Count<Todo>();
}));
// każdy wynik == 1
```

## 4. Środowisko i konfiguracja

```csharp
TestApp.For<Program>()
    .WithEnvironment("Testing")                        // IHostEnvironment.EnvironmentName
    .WithSetting("Features:NewUi", "true")             // wartość konfiguracji (IConfiguration)
    .WithSetting("ConnectionStrings:Default", "x")
    .ConfigureServices(s => s.AddSingleton<IFoo, Foo>()) // dowolna modyfikacja IServiceCollection
```

`ConfigureServices` działa **po** rejestracjach aplikacji (`ConfigureTestServices`), więc ma ostatnie słowo.

## 5. Podmiana serwisów

Każda podmiana najpierw usuwa istniejące rejestracje danego typu.

```csharp
// a) gotowa instancja (singleton) – np. ręczny fake albo mock z dowolnej biblioteki
.WithService<IClock>(new FakeClock())

// b) fabryka z dostępem do innych serwisów (domyślnie singleton, lifetime opcjonalny)
.WithService<IReportService>(sp => new ReportService(sp.GetRequiredService<IClock>()))
.WithService<IReportService>(sp => new ReportService(...), ServiceLifetime.Scoped)

// c) inna implementacja (domyślnie Scoped)
.WithService<IMailer, FakeMailer>()
.WithService<IMailer, FakeMailer>(ServiceLifetime.Singleton)
```

## 6. Mockowanie (NSubstitute)

`WithMock<T>` tworzy **świeży** mock na każdą aplikację (bezpieczne przy równoległości).

```csharp
await using var app = await TestApp.For<Program>()
    .WithMock<IClock>(c => c.Now.Returns(new DateTime(2040, 2, 2)))   // z konfiguracją
    .WithMock<IMailer>()                                              // bez konfiguracji
    .WithInMemoryDatabase<AppDb>()
    .BuildAsync();

await app.CreateClient().PostAsJsonAsync("/todos", new TodoDto("x"));

// weryfikacja – app.Mock<T>() zwraca ten sam obiekt, który dostała aplikacja
app.Mock<IMailer>().Received(1).Send(Arg.Any<string>());
app.Mock<IMailer>().DidNotReceive().Delete(Arg.Any<int>());

// zmiana zachowania w trakcie testu
app.Mock<IClock>().Now.Returns(new DateTime(2041, 1, 1));
```

Metody asynchroniczne:

```csharp
.WithMock<IPaymentGateway>(g => g.ChargeAsync(Arg.Any<decimal>()).Returns(Task.FromResult(true)))
```

Inną bibliotekę mocków (Moq) użyjesz przez `WithService<T>(mock.Object)`.

## 7. Baza danych

`WithDatabase<TContext>(provider, seed, ensureCreated)`:
usuwa wszystkie rejestracje EF powiązane z kontekstem (także oryginalne `UseSqlServer`),
rejestruje kontekst z wybranym providerem, po starcie robi `EnsureCreated` i opcjonalny `seed`.

### Skróty

```csharp
.WithInMemoryDatabase<AppDb>()                  // EF InMemory, unikalna baza na aplikację
.WithSqliteDatabase<AppDb>()                    // SQLite in-memory (prawdziwy relacyjny SQL)
```

### Wybór providera

```csharp
.WithDatabase<AppDb>(DbProviders.InMemory)
.WithDatabase<AppDb>(DbProviders.SqliteInMemory)
.WithDatabase<AppDb>(DbProviders.SqliteFile)    // plik w katalogu tymczasowym, usuwany po teście
.WithDatabase<AppDb>()                          // domyślnie InMemory
```

Parametryzacja testu po providerze:

```csharp
public static IEnumerable<object[]> Providers => new[]
{
    new object[] { "inmemory" }, new object[] { "sqlite" }
};

private static DbProvider Pick(string n) =>
    n == "sqlite" ? DbProviders.SqliteInMemory : DbProviders.InMemory;

[Theory, MemberData(nameof(Providers))]
public async Task Works_on_each_provider(string provider)
{
    await using var app = await Base.WithDatabase<AppDb>(Pick(provider)).BuildAsync();
    // ...
}
```

### Seed danych

```csharp
.WithInMemoryDatabase<AppDb>(async db =>
{
    db.Todos.Add(new Todo { Title = "seed 1" });
    db.Todos.Add(new Todo { Title = "seed 2" });
    await Task.CompletedTask;                    // SaveChanges wykona biblioteka
})

.WithDatabase<AppDb>(DbProviders.SqliteInMemory, seed: db => { /* ... */ return Task.CompletedTask; })
```

### Bez `EnsureCreated` (np. własne migracje / istniejący schemat)

```csharp
.WithDatabase<AppDb>(DbProviders.Custom(o => o.UseSqlServer(cs)), ensureCreated: false,
    seed: db => db.Database.MigrateAsync())
```

### Dowolny provider (SQL Server, PostgreSQL, Testcontainers…)

`DbProvider` to delegat `string uniqueName -> DbSession`. Nazwa jest unikalna dla aplikacji, więc możesz z niej zrobić nazwę bazy.
Provider-paczkę (np. `Microsoft.EntityFrameworkCore.SqlServer`) dodajesz w projekcie testowym.

```csharp
DbProvider sqlServer = name =>
{
    var cs = $"Server=localhost;Database=it_{name};User Id=sa;Password=...;TrustServerCertificate=true";
    return DbProviders.Custom(
        configure: o => o.UseSqlServer(cs),
        cleanup:   async () => { /* DROP DATABASE it_{name} */ });
};

await using var app = await Base.WithDatabase<AppDb>(sqlServer).BuildAsync();
```

Z Testcontainers (kontener wspólny, baza osobna na test):

```csharp
// kontener startujesz raz w TestSession.OnStart (patrz sekcja 9), a tu tylko:
DbProvider pg = name => DbProviders.Custom(
    o => o.UseNpgsql(ConnectionFor($"it_{name}")),
    cleanup: () => DropDatabase($"it_{name}"));
```

### SQL Server: jedna wspólna baza + migracje FluentMigrator

Projekt `IntegraTest.SqlServer`. Baza tworzona jest **raz** przed pierwszym testem (`CREATE DATABASE`,
istniejąca o tej nazwie jest kasowana), potem **raz** uruchamiane są migracje FluentMigrator.
Po wszystkich testach baza jest usuwana (`DropOnEnd`, domyślnie `true`).

```csharp
using IntegraTest.SqlServer;

internal static class Setup
{
    public static SqlServerTestDatabase Db = default!;

    [ModuleInitializer]
    internal static void Init() =>
        Db = SqlServerTestDatabase.Register(new SqlServerTestDatabaseOptions
        {
            ServerConnectionString = "Server=localhost;User Id=sa;Password=...;TrustServerCertificate=true",
            MigrationAssemblies = [typeof(CreateTodos).Assembly],   // assembly z klasami [Migration]
            // DatabaseName = "MyAppTests",   // domyślnie IntegraTest_{guid} (unikalna na proces)
            // DropOnEnd = false,             // zostaw bazę po testach (debug)
            // ConfigureRunner = r => r.WithRunnerConventions(...), // dodatkowa konfiguracja runnera
        });
}

// migracja (FluentMigrator)
[Migration(202601010001)]
public class CreateTodos : Migration
{
    public override void Up() => Create.Table("Todos")
        .WithColumn("Id").AsInt32().PrimaryKey().Identity()
        .WithColumn("Title").AsString(200).NotNullable()
        .WithColumn("CreatedAt").AsDateTime2().NotNullable();
    public override void Down() => Delete.Table("Todos");
}

// test
await using var app = await TestApp.For<Program>()
    .WithSqlServerDatabase<Program, AppDb>(Setup.Db)       // schemat z migracji, bez EnsureCreated
    .BuildAsync();
```

Uwagi:
- Użytkownik z `ServerConnectionString` musi mieć prawo `CREATE`/`DROP DATABASE`.
- Baza jest **wspólna** dla wszystkich testów, więc przy testach równoległych używaj unikalnych danych
  (np. losowe nazwy/ID) albo czyść tabele przez `app.Db<AppDb>().Clear<T>()` w testach, które tego wymagają.
- Seed działa jak zawsze: `.WithSqlServerDatabase<Program, AppDb>(Setup.Db, seed: db => ...)`.
- Nazwa bazy: tylko litery, cyfry i `_`.
- Zamiast `WithSqlServerDatabase` możesz użyć `.WithDatabase<AppDb>(Setup.Db.Provider, ensureCreated: false)`.
- **Reset danych (Respawn):** `await Setup.Db.ResetAsync()` czyści dane we wszystkich tabelach (kolejność wg kluczy obcych),
  zostawia schemat i tabelę migracji (`VersionInfo`; zmienisz przez `ResetIgnoreTables`). Skrót: czysty stan przed każdym testem
  `.WithSqlServerDatabase<Program, AppDb>(Setup.Db, resetBeforeStart: true)` (reset jest przed seedem).
  Baza jest wspólna, więc **testy z resetem muszą działać sekwencyjnie** – oznacz je tą samą kolekcją xUnit:
  `[Collection("sql")]` na wszystkich takich klasach (kolekcja wyłącza równoległość między nimi).
- Testy SQL Server w repozytorium uruchamiają się tylko po ustawieniu zmiennej `INTEGRATEST_SQLSERVER`.

### Wiele kontekstów

```csharp
.WithInMemoryDatabase<AppDb>()
.WithSqliteDatabase<AuditDb>()
```

## 8. CRUD – `DbAccess`

`app.Db<TContext>()` zwraca helper. Każda operacja działa w osobnym scope DI (świeży `DbContext`),
więc nie ma konfliktów śledzenia encji z aplikacją.

```csharp
var db = app.Db<AppDb>();

// Create
var todo = await db.Create(new Todo { Title = "a" });          // zwraca encję z nadanym Id
await db.CreateMany(new[] { new Todo { Title = "b" }, new Todo { Title = "c" } });
await db.Seed(new Todo { Title = "d" }, new User { Name = "Ala" });   // różne typy naraz

// Read
Todo? one          = await db.Find<Todo>(todo.Id);              // po kluczu (klucz złożony: Find<T>(k1, k2))
List<Todo> all     = await db.All<Todo>();                      // AsNoTracking
List<string> titles = await db.Query<Todo, string>(q => q.Where(t => t.Id > 1).Select(t => t.Title));
int count          = await db.Count<Todo>();
int filtered       = await db.Count<Todo>(q => q.Where(t => t.Title.StartsWith("a")));
bool exists        = await db.Exists<Todo>(q => q.Where(t => t.Title == "a"));

// Update
todo.Title = "zmieniony";
await db.Update(todo);                                           // cała encja
var updated = await db.Update<Todo>(todo.Id, t => t.Title = "x");// load -> mutate -> save (rzuca, gdy brak)

// Delete
await db.Delete(todo);
bool deleted = await db.DeleteByKey<Todo>(todo.Id);              // false, jeśli nie istniała
await db.Clear<Todo>();                                          // czyści tabelę

// Escape hatch – własne operacje
int n = await db.Use(ctx => ctx.Todos.CountAsync());
await db.Commit(async ctx =>                                     // wykonaj + SaveChanges
{
    var t = await ctx.Todos.FirstAsync();
    t.Title = "custom";
});
```

Typowy wzorzec arrange / act / assert:

```csharp
await app.Db<AppDb>().Seed(new Todo { Title = "stare" });                       // arrange
var res = await app.CreateClient().DeleteAsync("/todos/1");                     // act
Assert.Equal(0, await app.Db<AppDb>().Count<Todo>());                           // assert
```

## 9. Globalne akcje start / koniec

`TestSession` – akcje wykonywane **raz** przed pierwszym i po ostatnim teście w procesie.

```csharp
using System.Runtime.CompilerServices;

internal static class GlobalHooks
{
    [ModuleInitializer]                       // wykona się przed jakimkolwiek testem
    internal static void Init()
    {
        TestSession.OnStart(async () =>       // np. start kontenera, migracja wzorcowej bazy
        {
            await StartContainerAsync();
        });

        TestSession.OnEnd(async () =>         // np. zatrzymanie kontenera, sprzątanie plików
        {
            await StopContainerAsync();
        });

        TestSession.OnStart(() => Console.WriteLine("synchroniczna akcja też działa"));
    }
}
```

Zasady:
- `OnStart` wykonuje się lazy przy pierwszym `BuildAsync()`; równoległe testy czekają na zakończenie, akcja nie wykona się dwa razy.
- Wiele `OnStart` – w kolejności rejestracji; wiele `OnEnd` – w **odwrotnej** kolejności.
- Błąd w `OnStart` powoduje błąd w każdym teście, który buduje aplikację.
- `OnEnd` wykona się tylko, jeśli sesja wystartowała; uruchamia się przy zamknięciu procesu (`ProcessExit`).
- Jawnie: `await TestSession.ShutdownAsync();` (np. z assembly fixture w xUnit v3).
- `OnStart` po starcie sesji rzuca `InvalidOperationException`.

## 10. Własne kroki (`With`)

Cała konfiguracja to lista kroków `Step : BuildContext -> StepResult`. Własny krok pozwala
dodać cokolwiek – podmianę, zasób do zwolnienia, akcję po starcie:

```csharp
public static TestAppBuilder<T> WithFakeSmtp<T>(this TestAppBuilder<T> b) where T : class =>
    b.With(ctx =>
    {
        var smtp = new FakeSmtpServer(port: 0);              // unikalny na aplikację (ctx.Id)
        return new StepResult(
            Services:   s => s.AddSingleton<ISmtpSettings>(new SmtpSettings(smtp.Port)),
            Host:       h => h.UseSetting("Smtp:Host", "localhost"),
            AfterStart: async sp => await smtp.WarmUpAsync(),
            Resource:   smtp);                               // IAsyncDisposable – zwolniony razem z aplikacją
    });

// użycie
TestApp.For<Program>().WithFakeSmtp().WithInMemoryDatabase<AppDb>()
```

Pola `StepResult` (wszystkie opcjonalne): `Services`, `Host` (`IWebHostBuilder`), `AfterStart` (po starcie hosta), `Resource`.
Zasoby są zwalniane w odwrotnej kolejności po zatrzymaniu hosta.

## 11. Dostęp do DI

```csharp
// bezpośrednio do kontenera (root provider)
var clock = app.Services.GetRequiredService<IClock>();

// w scope (dla serwisów Scoped)
var total = await app.InScope(async sp =>
{
    var svc = sp.GetRequiredService<IReportService>();
    return await svc.CountAsync();
});

// pełny WebApplicationFactory, gdy potrzebujesz opcji klienta
var client = app.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
```

## 12. Ściąga API

| API | Opis |
|---|---|
| `TestApp.For<TProgram>()` | start buildera |
| `.WithEnvironment(name)` | środowisko hosta |
| `.WithSetting(key, value)` | wartość konfiguracji |
| `.ConfigureServices(Action<IServiceCollection>)` | dowolna modyfikacja DI |
| `.WithService<T>(instance)` | podmiana instancją |
| `.WithService<T>(factory, lifetime)` | podmiana fabryką |
| `.WithService<T, TImpl>(lifetime)` | podmiana implementacją |
| `.WithMock<T>(setup?)` | świeży mock NSubstitute na aplikację |
| `.WithDatabase<TCtx>(provider?, seed?, ensureCreated)` | podmiana DbContextu |
| `.WithInMemoryDatabase<TCtx>(seed?)` / `.WithSqliteDatabase<TCtx>(seed?)` | skróty |
| `.WithFakeAuth(replaceExistingSchemes = true)` | testowe uwierzytelnianie |
| `client.AsUser(id, roles?, claims?, name?)` / `client.AsAnonymous()` | tożsamość klienta |
| `.WithHttpStub(h => ...)` | stuby wychodzącego HTTP (`app.Http.Calls/Requests`) |
| `.WithSqlServerDatabase<TProgram,TCtx>(db, seed?, resetBeforeStart)` / `db.ResetAsync()` | SQL Server + reset Respawn |
| `.WithHangfire(o => ...)` | Hangfire w testach: storage per aplikacja, bez callbacka `AddHangfire` aplikacji (`IntegraTest.Hangfire`) |
| `.With(Step)` | własny krok |
| `.BuildAsync()` | tworzy i startuje aplikację → `TestApp<TProgram>` |
| `app.CreateClient()` / `app.Factory` / `app.Services` | HTTP / fabryka / DI |
| `app.Mock<T>()` | mock lub singleton z DI |
| `app.InScope(...)` | akcja w scope DI |
| `app.Db<TCtx>()` | CRUD (`DbAccess<TCtx>`) |
| `app.Hangfire()` | `WaitForIdleAsync`, `Jobs`, `Succeeded`, `Failed`, `Find<T>(...)` |
| `DbProviders.InMemory / SqliteInMemory / SqliteFile / Custom(...)` | providery bazy |
| `TestSession.OnStart / OnEnd / ShutdownAsync` | globalny cykl życia |

## 13. Uwierzytelnianie w testach

`WithFakeAuth()` podmienia uwierzytelnianie aplikacji na testowe. Domyślnie przejmuje **wszystkie** istniejące schematy
(JwtBearer, Cookies…), więc działa też `[Authorize(AuthenticationSchemes = "Bearer")]`. Tożsamość ustawiasz na kliencie;
bez niej żądanie jest anonimowe (401 na `[Authorize]`).

```csharp
await using var app = await TestApp.For<Program>()
    .WithFakeAuth()                       // WithFakeAuth(replaceExistingSchemes: false) – tylko dodaje schemat domyślny
    .WithInMemoryDatabase<AppDb>()
    .BuildAsync();

var client = app.CreateClient();

await client.GetAsync("/me");                                              // 401 (anonim)
client.AsUser("42", name: "Ala");                                          // zalogowany, brak ról
client.AsUser("1", roles: ["Admin"]);                                      // role -> 200 na RequireRole("Admin")
client.AsUser("7", claims: new Dictionary<string, string> { ["tenant"] = "acme" });  // dowolne claimy
client.AsAnonymous();                                                      // wylogowanie

// osobne klienty dla różnych użytkowników
var admin = app.CreateClient().AsUser("1", roles: ["Admin"]);
var user  = app.CreateClient().AsUser("2");
```

`AsUser` ustawia nagłówki `X-Test-*` (id, nazwa, role, claimy) czytane przez `FakeAuthHandler`; claimy `NameIdentifier`,
`sub`, `Name` i `Role` są dodawane automatycznie. Handler jest włączany tylko przez `WithFakeAuth`, więc nie wpływa na produkcję.

## 14. Stuby wychodzących żądań HTTP

`WithHttpStub` podmienia handler **wszystkich** klientów z `IHttpClientFactory` (`AddHttpClient`, typed i named clients).
Żądanie bez pasującej reguły rzuca wyjątek z listą zarejestrowanych stubów (żaden test nie wyjdzie przypadkiem do sieci).

```csharp
await using var app = await TestApp.For<Program>()
    .WithHttpStub(h =>
    {
        h.Get("https://api.rates.test/usd").ReturnsJson(new { rate = 4.2 });              // JSON, status 200
        h.Get("https://api.rates.test/eur").Returns(HttpStatusCode.NotFound);             // sam status
        h.Post("https://api.pay.test/charge").Returns(HttpStatusCode.Created, "{\"id\":1}", "application/json");
        h.Delete("https://api.pay.test/charge/*").Returns(HttpStatusCode.NoContent);      // '*' = prefiks
        h.Any("https://api.mail.test/send").Returns(HttpStatusCode.Accepted);             // dowolna metoda
        h.Get("https://api.slow.test/x").Fails();                                         // błąd sieci (HttpRequestException)
        h.Post("https://api.echo.test/").Returns(req =>                                   // odpowiedź zależna od żądania
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(req.Body ?? "") });
    })
    .WithHttpStub(h => h.Get("https://api.rates.test/usd").Returns(HttpStatusCode.ServiceUnavailable)) // kolejne wywołania dokładają reguły
    .BuildAsync();

await app.CreateClient().GetAsync("/rate");

// weryfikacja wysłanych żądań
var calls = app.Http.Calls(HttpMethod.Get, "https://api.rates.test/usd");
Assert.Single(calls);
Assert.Contains("\"x\"", app.Http.Requests.Single(r => r.Method == HttpMethod.Post).Body);
Assert.True(app.Http.Requests[0].Headers.ContainsKey("Authorization"));
```

Zasady dopasowania:
- Wygrywa **ostatnio dodana** pasująca reguła (łatwe nadpisanie bazowego stuba w konkretnym teście).
- Wzorzec porównywany jest z URL bez query (chyba że wzorzec zawiera `?`), bez rozróżniania wielkości liter i końcowego `/`.
- Wzorzec zakończony `*` dopasowuje prefiks.
- Nie obejmuje klientów tworzonych przez `new HttpClient()`.

## 15. Joby Hangfire

Pakiet `IntegraTest.Hangfire` (`dotnet add tests/MyTests reference src/IntegraTest.Hangfire`). Gdy endpoint kolejkuje
job przez `IBackgroundJobClient`, test czeka na jego wykonanie i dopiero potem sprawdza efekt:

```csharp
await using var app = await TestApp.For<Program>()
    .WithInMemoryDatabase<AppDb>()
    .WithHangfire()
    .BuildAsync();

await app.CreateClient().PostAsync("/todos/1/shout", null);

await app.Hangfire().WaitForIdleAsync();               // czeka na wszystkie joby; błąd joba = wyjątek

Assert.Equal("KUP MLEKO", (await app.Db<AppDb>().All<Todo>()).Single().Title);   // dane zaktualizowane przez job
Assert.Single(app.Hangfire().Find<ITodoJobs>(x => x.Shout(1)), j => j.IsSucceeded); // job wywołany z tymi argumentami
```

Co robi `WithHangfire`:
- **nie wykonuje callbacka `AddHangfire(...)` aplikacji** (np. `UseSqlServerStorage(cs z appsettings)`), więc Hangfire nigdy nie łączy się z bazą z appsettings. To też oznacza, że inne ustawienia z tego callbacka (serializer, filtry, `UseRecommendedSerializerSettings`) w testach **nie obowiązują** – jeśli mają, podaj je w `.WithHangfire(o => o.Configure = c => c.UseRecommendedSerializerSettings().UseFilter(...))` (nie wywołuj tam `UseStorage`). Konfiguracja Hangfire jest statyczna i współdzielona przez równoległe aplikacje, więc `Configure` musi być idempotentne (np. filtr dodawaj tylko, jeśli go jeszcze nie ma w `GlobalJobFilters.Filters`),
- ogranicza serwer Hangfire do `WorkerCount` workerów (domyślnie **2**; Hangfire startuje ok. 20 dedykowanych wątków na aplikację, co przy wielu równoległych aplikacjach tylko wydłuża start i zwalnianie). Zmienisz: `.WithHangfire(o => o.WorkerCount = 5)`; `o.SchedulePollingInterval` – interwał odpytywania o joby zaplanowane. Działa, gdy aplikacja woła `AddHangfireServer()` bez własnych opcji (z `AddHangfireServer(o => ...)` obowiązują opcje aplikacji),
- nie ustawia globalnego `JobStorage.Current` (stan współdzielony między równoległymi aplikacjami); storage jest tylko w DI aplikacji,
- joby są aktywowane z DI aplikacji (scope na job); własny `JobActivator` zarejestrowany przez aplikację (np. Autofac) zostaje,
- podmienia `JobStorage` na osobny `InMemoryStorage` **per aplikacja** (bezpieczne przy testach równoległych); własny storage: `.WithHangfire(o => o.Storage = () => ...)`,
- śledzi wszystkie joby utworzone w aplikacji, także te kolejkowane przez inne joby i continuations,
- wyłącza automatyczne ponowienia, więc błąd joba widać od razu (atrybut `[AutomaticRetry]` na metodzie nadal działa),
- wycisza logi Hangfire (jego logger jest statyczny i po zwolnieniu pierwszej aplikacji psułby kolejne); robi to przy rozwiązaniu `JobStorage` oraz tuż przed utworzeniem i startem hosted service serwera Hangfire,

`app.Hangfire()`:
- `WaitForIdleAsync(timeout?)` – czeka, aż każdy job osiągnie stan końcowy. Gdy job się nie powiódł, rzuca `HangfireJobFailedException` z typem, metodą, argumentami i stack trace'em. Po przekroczeniu czasu (domyślnie 10 s) rzuca `TimeoutException` ze stanem jobów oraz diagnostyką storage: liczbą serwerów (z liczbą workerów i heartbeatem), długością kolejek i stanem puli wątków.
- `Jobs`, `Succeeded`, `Failed` – lista jobów z aktualnym stanem.
- `Find<T>(x => x.Method(args))` – joby danej metody z danymi argumentami (dowolny stan).

### DbContext na SQL Server, Hangfire w pamięci

Typowy układ produkcyjny (EF na SQL Server, Hangfire też w bazie) odwzoruj w testach tak: `DbContext` na prawdziwym SQL Server
(sekcja o `IntegraTest.SqlServer`), a Hangfire na `InMemoryStorage`. Callback `AddHangfire(c => c.UseSqlServerStorage(...))` aplikacji
nie jest wykonywany, więc Hangfire nie sięga po connection string z appsettings.

```csharp
await using var app = await TestApp.For<Program>()
    .WithSqlServerDatabase<Program, AppDb>(Setup.Db)    // DbContext -> SQL Server (migracje FluentMigrator)
    .WithHangfire()                                     // JobStorage -> InMemoryStorage per aplikacja
    .BuildAsync();

var title = $"kup mleko {Guid.NewGuid():N}";            // baza jest wspólna – unikalne dane
var todo = await app.Db<AppDb>().Create(new Todo { Title = title });

await app.CreateClient().PostAsync($"/todos/{todo.Id}/shout", null);
await app.Hangfire().WaitForIdleAsync();

Assert.Equal(title.ToUpperInvariant(), (await app.Db<AppDb>().Find<Todo>(todo.Id))!.Title);   // zmiana jest w SQL Server
```

Pełny test: `tests/IntegraTest.Tests/SqlServerTests.cs` (uruchamia się po ustawieniu `INTEGRATEST_SQLSERVER`).
Storage Hangfire w SQL Server w testach jest potrzebny tylko, gdy sprawdzasz zachowanie samego storage
(`.WithHangfire(o => o.Storage = () => new SqlServerStorage(cs))`, najlepiej osobna baza/schemat, żeby testy równoległe nie dzieliły kolejki).

Uwagi:
- Serwer Hangfire musi działać w aplikacji (`AddHangfireServer`). Jeśli aplikacja go nie rejestruje, użyj `.WithHangfire(o => o.StartServer = true)`.
- Wymagane jest wstrzykiwane `IBackgroundJobClient`; statyczne `BackgroundJob.*` / `RecurringJob.*` używają globalnego `JobStorage.Current`, którego `WithHangfire` nie ustawia, więc w testach nie działają (rzucą `JobStorage.Current ... has not been initialized`) albo trafią do cudzego storage.
- Joby w stanie `Scheduled` (opóźnione) są pomijane przez `WaitForIdleAsync`.
- Logger Hangfire jest **statyczny**. Aplikacja z `AddHangfire`, zbudowana **bez** `WithHangfire`, zostawia w nim swój `LoggerFactory`,
  który po jej zwolnieniu jest martwy. Wtedy serwer Hangfire w innym, równoległym teście nie może się utworzyć
  (`ObjectDisposedException: LoggerFactory` w `BackgroundJobServer..ctor`), a job zostaje w `Enqueued`.
  `WithHangfire` wycisza logger tuż przed utworzeniem i startem serwera, ale najpewniej dodaj `WithHangfire()` do bazowego buildera
  **wszystkich** testów aplikacji, która używa Hangfire. Jeśli celowo budujesz taką aplikację bez `WithHangfire` (jak test kontrolny w repozytorium),
  po jej zwolnieniu przywróć wyciszony logger albo uruchom taki test osobno. Timeout `WaitForIdleAsync` wypisuje liczbę serwerów w storage
  (`Serwery w storage: 0` = serwer się nie uruchomił); diagnostyka ma limit 2 s, więc wolny lub niedostępny własny storage nie opóźnia komunikatu.

## 16. Uwagi i ograniczenia

- Akcja `OnEnd` opiera się na `ProcessExit` (xUnit v2 nie ma fixture'a na poziomie assembly).
- `EnsureCreated` nie stosuje migracji – użyj `ensureCreated: false` + `MigrateAsync()` w seedzie.
- InMemory nie wymusza więzów ani transakcji; do testów zbliżonych do produkcji użyj SQLite lub prawdziwego silnika.
- `SqliteInMemory` trzyma jedno otwarte połączenie na aplikację – dane znikają po `DisposeAsync()`.
- Podmiana kontekstu zakłada rejestrację przez `AddDbContext` / `AddDbContextPool`.
- Uruchomienie testów: `dotnet test`.
