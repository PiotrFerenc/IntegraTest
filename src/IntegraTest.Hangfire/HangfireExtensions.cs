using Hangfire;
using Hangfire.InMemory;
using Hangfire.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace IntegraTest;

public sealed class HangfireTestOptions
{
    /// <summary>Domyślny czas oczekiwania w <c>WaitForIdleAsync</c>.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Własny storage (np. SQL Server). Domyślnie: osobny <c>InMemoryStorage</c> na aplikację.</summary>
    public Func<JobStorage>? Storage { get; set; }

    /// <summary>
    /// Dodaje serwer Hangfire do aplikacji. Włącz tylko, gdy testowana aplikacja sama go nie rejestruje
    /// (<c>AddHangfireServer</c>) – inaczej uruchomią się dwa serwery.
    /// </summary>
    public bool StartServer { get; set; }

    /// <summary>
    /// Konfiguracja globalna Hangfire w testach (serializer, filtry, <c>UseRecommendedSerializerSettings</c>...).
    /// Callback <c>AddHangfire(...)</c> aplikacji NIE jest wykonywany (zwykle wybiera storage z appsettings), więc ustawienia,
    /// które mają obowiązywać także w testach, podaj tutaj. Nie wywołuj tu <c>UseStorage</c> – storage to <see cref="Storage"/>.
    /// </summary>
    /// <remarks>
    /// Konfiguracja Hangfire jest statyczna (współdzielona przez równoległe aplikacje w procesie), więc ten callback
    /// wykonuje się na każdą aplikację na tym samym globalnym obiekcie. Ustawienia muszą być idempotentne – np. filtr
    /// dodawaj tylko, jeśli go jeszcze nie ma w <c>GlobalJobFilters.Filters</c>, inaczej będą się kumulować.
    /// </remarks>
    public Action<IGlobalConfiguration>? Configure { get; set; }

    /// <summary>
    /// Liczba workerów serwera Hangfire na aplikację (domyślnie 2; Hangfire domyślnie startuje ok. 20 dedykowanych wątków
    /// na każdą aplikację testową, co przy wielu równoległych aplikacjach tylko wydłuża start i zwalnianie).
    /// Nie działa, gdy aplikacja przekazuje własne opcje do <c>AddHangfireServer(o =&gt; ...)</c> – wtedy obowiązują jej opcje.
    /// </summary>
    public int WorkerCount { get; set; } = 2;

    /// <summary>Interwał odpytywania o joby zaplanowane (<c>BackgroundJobServerOptions.SchedulePollingInterval</c>); null = domyślny Hangfire.</summary>
    public TimeSpan? SchedulePollingInterval { get; set; }
}

public static class HangfireExtensions
{
    /// <summary>
    /// Izoluje Hangfire na czas testu: osobny storage per aplikacja (bezpieczne przy równoległości),
    /// śledzenie jobów i wyłączone automatyczne ponowienia (błąd joba widać od razu).
    /// Używaj z <c>IBackgroundJobClient</c> z DI – statyczne <c>BackgroundJob.*</c> korzysta ze stanu globalnego.
    /// Dalej: <c>await app.Hangfire().WaitForIdleAsync();</c>
    /// </summary>
    public static TestAppBuilder<T> WithHangfire<T>(this TestAppBuilder<T> builder, Action<HangfireTestOptions>? configure = null)
        where T : class =>
        builder.With(_ =>
        {
            var options = new HangfireTestOptions();
            configure?.Invoke(options);

            QuietLogProvider.Apply();
            var storage = options.Storage?.Invoke() ?? new InMemoryStorage();
            var tracker = new JobTracker();
            var harness = new HangfireTestHarness(storage, tracker, options.Timeout);

            return new(
                Services: s =>
                {
                    // Callback z AddHangfire(c => c.UseSqlServerStorage(...)) siedzi w fabryce IGlobalConfiguration
                    // i odpala się przy pierwszym jej użyciu (np. start serwera) – łączyłby się z bazą z appsettings.
                    // Podmieniamy go na konfigurację bez callbacka aplikacji (własne ustawienia: options.Configure).
                    // Celowo bez UseStorage: nie ruszamy globalnego JobStorage.Current (stan współdzielony między
                    // równoległymi aplikacjami); storage tej aplikacji jest zarejestrowany w DI poniżej.
                    s.RemoveAll<IGlobalConfiguration>().AddSingleton<IGlobalConfiguration>(_ =>
                    {
                        var configuration = GlobalConfiguration.Configuration;
                        options.Configure?.Invoke(configuration);
                        return configuration;
                    });
                    // Aktywator z DI aplikacji, chyba że aplikacja zarejestrowała własny JobActivator (np. Autofac) – wtedy go zostawiamy.
                    // (AddHangfire sam rejestruje JobActivator w DI jako odczyt statycznego JobActivator.Current – to podmieniamy.)
                    if (!s.Any(d => d.ServiceType == typeof(JobActivator) && !IsRegisteredByHangfire(d)))
                        s.RemoveAll<JobActivator>().AddSingleton<JobActivator>(sp => new DiJobActivator(sp.GetRequiredService<IServiceScopeFactory>()));
                    // Fabryka (a nie instancja): wyciszamy statyczny logger Hangfire przy rozwiązaniu JobStorage.
                    s.RemoveAll<JobStorage>().AddSingleton<JobStorage>(_ => { QuietLogProvider.Apply(); return storage; });
                    s.RemoveAll<IJobFilterProvider>().AddSingleton<IJobFilterProvider>(new TestFilterProvider(tracker));
                    s.RemoveAll<HangfireTestHarness>().AddSingleton(harness);
                    ConfigureServerOptions(s, options);
                    if (options.StartServer) s.AddHangfireServer();
                    MuteLoggerAroundServerStart(s);
                },
                AfterStart: _ => { QuietLogProvider.Apply(); return Task.CompletedTask; },
                Resource: options.Storage is null && storage is IDisposable d ? new DisposeAdapter(d) : null);
        });

    /// <summary>Joby Hangfire aplikacji (wymaga <c>WithHangfire</c>).</summary>
    public static HangfireTestHarness Hangfire<T>(this TestApp<T> app) where T : class =>
        app.Services.GetRequiredService<HangfireTestHarness>();

    /// <summary>
    /// Konstruktor <c>BackgroundJobServer</c> pobiera logger ze STATYCZNEGO <c>LogProvider</c>. Inna (już zwolniona) aplikacja
    /// w procesie mogła tam zostawić AspNetCoreLogProvider z martwym LoggerFactory -> ObjectDisposedException, serwer
    /// nie powstaje, a job zostaje w Enqueued. Samo wyciszenie przy rozwiązaniu JobStorage nie wystarcza (storage bywa
    /// rozwiązany dużo wcześniej), więc wyciszamy tuż przed utworzeniem hosted service serwera i przed jego startem.
    /// </summary>
    private static void MuteLoggerAroundServerStart(IServiceCollection s)
    {
        for (var i = 0; i < s.Count; i++)
        {
            var d = s[i];
            // Tylko hosted service zarejestrowany przez Hangfire (AddHangfireServer) – reszta aplikacji zostaje nietknięta.
            if (d.ServiceType != typeof(IHostedService) || d.ImplementationInstance is not null || !IsRegisteredByHangfire(d)) continue;

            Func<IServiceProvider, object>? create = d.ImplementationFactory;
            if (create is null && d.ImplementationType is { } type)
                create = sp => ActivatorUtilities.CreateInstance(sp, type);
            if (create is null) continue;

            var inner = create;
            s[i] = ServiceDescriptor.Describe(typeof(IHostedService), sp =>
            {
                QuietLogProvider.Apply();
                var instance = inner(sp);
                return instance is IHostedService h && instance.GetType().Name.Contains("BackgroundJobServer")
                    ? new MutingHostedService(h)
                    : instance;
            }, d.Lifetime);
        }
    }

    /// <summary>
    /// Serwer Hangfire pobiera <c>BackgroundJobServerOptions</c> z DI (gdy aplikacja woła <c>AddHangfireServer()</c> bez własnych opcji).
    /// Ograniczamy liczbę workerów (domyślnie ok. 20 wątków na aplikację); opcje zarejestrowane przez aplikację zostają, zmieniamy tylko te wartości.
    /// </summary>
    private static void ConfigureServerOptions(IServiceCollection s, HangfireTestOptions options)
    {
        var existing = s.LastOrDefault(d => d.ServiceType == typeof(BackgroundJobServerOptions))?.ImplementationInstance as BackgroundJobServerOptions;
        var serverOptions = existing ?? new BackgroundJobServerOptions();
        serverOptions.WorkerCount = options.WorkerCount;
        if (options.SchedulePollingInterval is { } interval) serverOptions.SchedulePollingInterval = interval;
        if (existing is null) s.AddSingleton(serverOptions);
    }

    private static bool IsRegisteredByHangfire(ServiceDescriptor d)
    {
        var assembly = d.ImplementationInstance?.GetType().Assembly
            ?? d.ImplementationType?.Assembly
            ?? d.ImplementationFactory?.Method.DeclaringType?.Assembly;
        return assembly?.GetName().Name?.StartsWith("Hangfire", StringComparison.Ordinal) == true;
    }

    private sealed class MutingHostedService(IHostedService inner) : IHostedService, IDisposable, IAsyncDisposable
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            QuietLogProvider.Apply();
            return inner.StartAsync(cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken) => inner.StopAsync(cancellationToken);

        public void Dispose() => (inner as IDisposable)?.Dispose();

        public ValueTask DisposeAsync()
        {
            if (inner is IAsyncDisposable a) return a.DisposeAsync();
            (inner as IDisposable)?.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Aktywator jobów z DI aplikacji (scope na job) – odpowiednik wewnętrznego aktywatora Hangfire.AspNetCore.</summary>
    private sealed class DiJobActivator(IServiceScopeFactory scopes) : JobActivator
    {
        public override JobActivatorScope BeginScope(JobActivatorContext context) => new Scope(scopes.CreateScope());

        private sealed class Scope(IServiceScope scope) : JobActivatorScope
        {
            public override object Resolve(Type type) =>
                ActivatorUtilities.GetServiceOrCreateInstance(scope.ServiceProvider, type);
            public override void DisposeScope() => scope.Dispose();
        }
    }

    private sealed class DisposeAdapter(IDisposable inner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { inner.Dispose(); return ValueTask.CompletedTask; }
    }
}
