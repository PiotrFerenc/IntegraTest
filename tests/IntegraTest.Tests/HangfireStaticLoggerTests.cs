using Hangfire;
using Hangfire.Logging;
using IntegraTest;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace IntegraTest.Tests;

/// <summary>Kolekcja bez równoległości: testy poniżej zmieniają statyczny LogProvider Hangfire, wspólny dla wszystkich aplikacji w procesie.</summary>
[CollectionDefinition("hangfire-static-logger", DisableParallelization = true)]
public class HangfireStaticLoggerCollection;

[Collection("hangfire-static-logger")]
public class HangfireStaticLoggerTests
{
    private static readonly TestAppBuilder<Program> Base = TestApp.For<Program>()
        .WithInMemoryDatabase<AppDb>(db => { db.Todos.Add(new Todo { Title = "kup mleko" }); return Task.CompletedTask; })
        .WithHangfire();

    private sealed class DeadLogProvider : ILogProvider
    {
        public ILog GetLogger(string name) => throw new ObjectDisposedException("LoggerFactory");
        public IDisposable OpenNestedContext(string message) => throw new ObjectDisposedException("LoggerFactory");
        public IDisposable OpenMappedContext(string key, string value, bool destructure = false) => throw new ObjectDisposedException("LoggerFactory");
    }

    private sealed class PoisoningHostedService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task Server_starts_even_when_static_logger_was_poisoned_after_JobStorage_was_resolved()
    {
        // Symulacja: JobStorage rozwiązany wcześnie (logger wyciszony), a potem inna zwolniona aplikacja zostawia martwy LogProvider.
        try
        {
            await using var app = await Base
                .ConfigureServices(s => s.Insert(0, ServiceDescriptor.Singleton<IHostedService>(sp =>
                {
                    sp.GetRequiredService<JobStorage>();
                    LogProvider.SetCurrentLogProvider(new DeadLogProvider());
                    return new PoisoningHostedService();
                })))
                .BuildAsync();
            var id = (await app.Db<AppDb>().All<Todo>()).Single().Id;
            (await app.CreateClient().PostAsync($"/todos/{id}/shout", null)).EnsureSuccessStatusCode();

            await app.Hangfire().WaitForIdleAsync();

            Assert.Single(app.Hangfire().Succeeded);
        }
        finally { QuietLogProvider.Apply(); }
    }


    [Fact]
    public async Task Without_WithHangfire_the_app_callback_runs()   // kontrola: probe faktycznie wykrywa callback
    {
        var probe = new CountingProbe();
        try
        {
            await using var app = await TestApp.For<Program>()
                .WithInMemoryDatabase<AppDb>()
                .ConfigureServices(s => s.AddSingleton<IHangfireConfigProbe>(probe))
                .BuildAsync();
            await app.CreateClient().GetAsync("/todos");

            Assert.True(probe.Calls > 0);
        }
        finally
        {
            // Aplikacja bez WithHangfire zostawia w statycznym loggerze Hangfire martwy LoggerFactory – sprzątamy,
            // żeby nie psuć startu serwera w innych testach.
            QuietLogProvider.Apply();
        }
    }

}
