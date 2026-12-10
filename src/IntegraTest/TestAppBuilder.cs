using System.Collections.Immutable;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IntegraTest;

/// <summary>Kontekst budowania jednej aplikacji testowej.</summary>
public sealed record BuildContext(string Id)
{
    /// <summary>Współdzielony stan kroków w obrębie jednej aplikacji (np. wspólny HttpStubs).</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, object> Items { get; } = new();
}

/// <summary>Wynik pojedynczego kroku konfiguracji.</summary>
public sealed record StepResult(
    Action<IServiceCollection>? Services = null,
    Action<IWebHostBuilder>? Host = null,
    Func<IServiceProvider, Task>? AfterStart = null,
    IAsyncDisposable? Resource = null);

public delegate StepResult Step(BuildContext ctx);

/// <summary>
/// Niemutowalny builder: każde wywołanie With* zwraca NOWĄ instancję, więc bazową konfigurację
/// można bezpiecznie współdzielić między równoległymi testami.
/// </summary>
public sealed record TestAppBuilder<TEntryPoint> where TEntryPoint : class
{
    private readonly ImmutableList<Step> _steps = ImmutableList<Step>.Empty;

    public TestAppBuilder() { }
    private TestAppBuilder(ImmutableList<Step> steps) => _steps = steps;

    /// <summary>Dodaje własny krok (punkt rozszerzeń – reszta API na nim bazuje).</summary>
    public TestAppBuilder<TEntryPoint> With(Step step) => new(_steps.Add(step));

    // ---------- środowisko / konfiguracja ----------

    public TestAppBuilder<TEntryPoint> WithEnvironment(string environment) =>
        With(_ => new(Host: b => b.UseEnvironment(environment)));

    public TestAppBuilder<TEntryPoint> WithSetting(string key, string? value) =>
        With(_ => new(Host: b => b.ConfigureAppConfiguration((_, c) =>
            c.AddInMemoryCollection(new[] { new KeyValuePair<string, string?>(key, value) }))));

    public TestAppBuilder<TEntryPoint> ConfigureServices(Action<IServiceCollection> configure) =>
        With(_ => new(Services: configure));

    // ---------- podmiana / mockowanie serwisów ----------

    /// <summary>Podmienia serwis gotową instancją (np. mock z Moq/NSubstitute: <c>mock.Object</c>).</summary>
    public TestAppBuilder<TEntryPoint> WithService<TService>(TService instance) where TService : class =>
        ConfigureServices(s => s.RemoveAll<TService>().AddSingleton(instance));

    /// <summary>Podmienia serwis fabryką (dostęp do pozostałych serwisów).</summary>
    public TestAppBuilder<TEntryPoint> WithService<TService>(
        Func<IServiceProvider, TService> factory, ServiceLifetime lifetime = ServiceLifetime.Singleton)
        where TService : class =>
        ConfigureServices(s =>
        {
            s.RemoveAll<TService>();
            s.Add(new ServiceDescriptor(typeof(TService), factory, lifetime));
        });

    /// <summary>Podmienia serwis inną implementacją (np. fake).</summary>
    public TestAppBuilder<TEntryPoint> WithService<TService, TImpl>(ServiceLifetime lifetime = ServiceLifetime.Scoped)
        where TService : class where TImpl : class, TService =>
        ConfigureServices(s =>
        {
            s.RemoveAll<TService>();
            s.Add(new ServiceDescriptor(typeof(TService), typeof(TImpl), lifetime));
        });

    /// <summary>
    /// Podmienia serwis świeżym mockiem NSubstitute (osobny dla każdej aplikacji – bezpieczne przy równoległości).
    /// <paramref name="setup"/> konfiguruje zachowanie, np. <c>m =&gt; m.Send(default!).ReturnsForAnyArgs(true)</c>.
    /// Mock pobierzesz w teście przez <c>app.Mock&lt;T&gt;()</c>.
    /// </summary>
    public TestAppBuilder<TEntryPoint> WithMock<T>(Action<T>? setup = null) where T : class =>
        With(_ =>
        {
            var mock = NSubstitute.Substitute.For<T>();
            setup?.Invoke(mock);
            return new(Services: s => s.RemoveAll<T>().AddSingleton(mock));
        });

    // ---------- wychodzące HTTP ----------

    /// <summary>
    /// Podmienia wszystkie klienty <c>IHttpClientFactory</c> na stuby. Można wywołać wielokrotnie (reguły się sumują).
    /// Dostęp w teście: <c>app.Http</c>. Nie dotyczy klientów tworzonych przez <c>new HttpClient()</c>.
    /// </summary>
    public TestAppBuilder<TEntryPoint> WithHttpStub(Action<HttpStubs> configure) =>
        With(ctx =>
        {
            var stubs = (HttpStubs)ctx.Items.GetOrAdd("http-stubs", _ => new HttpStubs());
            configure(stubs);
            return new(Services: s =>
            {
                s.RemoveAll<HttpStubs>().AddSingleton(stubs);
                s.ConfigureAll<Microsoft.Extensions.Http.HttpClientFactoryOptions>(o =>
                    o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = stubs.Handler));
            });
        });

    // ---------- baza danych ----------

    /// <summary>
    /// Podmienia rejestrację <typeparamref name="TContext"/> na wskazany provider (domyślnie unikalna baza InMemory
    /// na aplikację). Po starcie tworzy schemat (EnsureCreated) i uruchamia opcjonalny seed.
    /// </summary>
    public TestAppBuilder<TEntryPoint> WithDatabase<TContext>(
        DbProvider? provider = null,
        Func<TContext, Task>? seed = null,
        bool ensureCreated = true) where TContext : DbContext =>
        With(ctx =>
        {
            var session = (provider ?? DbProviders.InMemory)(ctx.Id);
            return new(
                Services: s =>
                {
                    RemoveDbContext<TContext>(s);
                    s.AddDbContext<TContext>(o => session.Configure(o));
                },
                AfterStart: async sp =>
                {
                    await using var scope = sp.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<TContext>();
                    if (ensureCreated) await db.Database.EnsureCreatedAsync();
                    if (seed is not null)
                    {
                        await seed(db);
                        await db.SaveChangesAsync();
                    }
                },
                Resource: session.Resource);
        });

    public TestAppBuilder<TEntryPoint> WithInMemoryDatabase<TContext>(Func<TContext, Task>? seed = null)
        where TContext : DbContext => WithDatabase(DbProviders.InMemory, seed);

    public TestAppBuilder<TEntryPoint> WithSqliteDatabase<TContext>(Func<TContext, Task>? seed = null)
        where TContext : DbContext => WithDatabase(DbProviders.SqliteInMemory, seed);

    /// <summary>Usuwa wszystkie rejestracje EF powiązane z kontekstem (options, konfiguracje, pule) – także z UseSqlServer.</summary>
    private static void RemoveDbContext<TContext>(IServiceCollection services) where TContext : DbContext
    {
        var toRemove = services.Where(d =>
            d.ServiceType == typeof(TContext) ||
            (d.ServiceType.IsGenericType &&
             d.ServiceType.GenericTypeArguments.Contains(typeof(TContext)) &&
             d.ServiceType.Namespace?.StartsWith("Microsoft.EntityFrameworkCore") == true)).ToList();
        foreach (var d in toRemove) services.Remove(d);
    }

    // ---------- budowanie ----------

    public async Task<TestApp<TEntryPoint>> BuildAsync()
    {
        await TestSession.EnsureStartedAsync();

        var ctx = new BuildContext(Guid.NewGuid().ToString("N"));
        var results = _steps.Select(s => s(ctx)).ToList();
        var resources = results.Select(r => r.Resource).OfType<IAsyncDisposable>().ToList();

        WebApplicationFactory<TEntryPoint>? factory = null;
        try
        {
            factory = new WebApplicationFactory<TEntryPoint>().WithWebHostBuilder(b =>
            {
                foreach (var r in results) r.Host?.Invoke(b);
                b.ConfigureTestServices(s => { foreach (var r in results) r.Services?.Invoke(s); });
            });

            _ = factory.Server; // wymusza start hosta
            foreach (var r in results)
                if (r.AfterStart is not null) await r.AfterStart(factory.Services);

            return new TestApp<TEntryPoint>(factory, resources);
        }
        catch
        {
            if (factory is not null) await factory.DisposeAsync();
            foreach (var r in Enumerable.Reverse(resources)) await r.DisposeAsync();
            throw;
        }
    }
}

public static class TestApp
{
    /// <summary>Punkt wejścia: <c>TestApp.For&lt;Program&gt;().WithInMemoryDatabase&lt;MyDb&gt;().BuildAsync()</c>.</summary>
    public static TestAppBuilder<TEntryPoint> For<TEntryPoint>() where TEntryPoint : class => new();
}
