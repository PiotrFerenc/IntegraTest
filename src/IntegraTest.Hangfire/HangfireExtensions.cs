using Hangfire;
using Hangfire.InMemory;
using Hangfire.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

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
                    // Podmieniamy go na konfigurację bez callbacka aplikacji, ze storage z testu.
                    s.RemoveAll<IGlobalConfiguration>().AddSingleton<IGlobalConfiguration>(sp =>
                        GlobalConfiguration.Configuration.UseStorage(storage));
                    s.RemoveAll<JobActivator>().AddSingleton<JobActivator>(sp =>
                        new DiJobActivator(sp.GetRequiredService<IServiceScopeFactory>()));
                    // Fabryka (a nie instancja): hosted service serwera rozwiązuje JobStorage tuż przed `new BackgroundJobServer`,
                    // którego konstruktor pobiera logger ze STATYCZNEGO LogProvider. Inna (już zwolniona) aplikacja w procesie
                    // mogła tam zostawić AspNetCoreLogProvider z martwym LoggerFactory -> ObjectDisposedException, serwer
                    // nie powstaje, a job zostaje w Enqueued. Wyciszamy logger dokładnie w tym momencie.
                    s.RemoveAll<JobStorage>().AddSingleton<JobStorage>(_ => { QuietLogProvider.Apply(); return storage; });
                    s.RemoveAll<IJobFilterProvider>().AddSingleton<IJobFilterProvider>(new TestFilterProvider(tracker));
                    s.RemoveAll<HangfireTestHarness>().AddSingleton(harness);
                    if (options.StartServer) s.AddHangfireServer();
                },
                AfterStart: _ => { QuietLogProvider.Apply(); return Task.CompletedTask; },
                Resource: options.Storage is null && storage is IDisposable d ? new DisposeAdapter(d) : null);
        });

    /// <summary>Joby Hangfire aplikacji (wymaga <c>WithHangfire</c>).</summary>
    public static HangfireTestHarness Hangfire<T>(this TestApp<T> app) where T : class =>
        app.Services.GetRequiredService<HangfireTestHarness>();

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
