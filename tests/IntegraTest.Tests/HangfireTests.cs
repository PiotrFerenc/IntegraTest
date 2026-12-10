using System.Net.Http.Json;
using Hangfire;
using IntegraTest;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace IntegraTest.Tests;

public class HangfireTests
{
    private static readonly TestAppBuilder<Program> Base = TestApp.For<Program>()
        .WithInMemoryDatabase<AppDb>(async db => db.Todos.Add(new Todo { Title = "kup mleko" }))
        .WithHangfire();

    [Fact]
    public async Task Job_updates_data_after_WaitForIdle()
    {
        await using var app = await Base.BuildAsync();
        var id = (await app.Db<AppDb>().All<Todo>()).Single().Id;

        var res = await app.CreateClient().PostAsync($"/todos/{id}/shout", null);
        res.EnsureSuccessStatusCode();

        await app.Hangfire().WaitForIdleAsync();

        Assert.Equal("KUP MLEKO", (await app.Db<AppDb>().All<Todo>()).Single().Title);
        Assert.Single(app.Hangfire().Find<ITodoJobs>(x => x.Shout(id)), j => j.IsSucceeded);
    }

    [Fact]
    public async Task App_hangfire_configuration_callback_is_not_executed()
    {
        // Callback AddHangfire(c => c.UseSqlServerStorage(cs z appsettings)) nie może się wykonać (łączyłby się z bazą z appsettings).
        var probe = new CountingProbe();
        await using var app = await Base.ConfigureServices(s => s.AddSingleton<IHangfireConfigProbe>(probe)).BuildAsync();
        var id = (await app.Db<AppDb>().All<Todo>()).Single().Id;
        (await app.CreateClient().PostAsync($"/todos/{id}/shout", null)).EnsureSuccessStatusCode();
        await app.Hangfire().WaitForIdleAsync();

        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    public async Task Configure_option_is_applied_once_instead_of_the_app_callback()
    {
        var calls = 0;
        await using var app = await TestApp.For<Program>()
            .WithInMemoryDatabase<AppDb>(db => { db.Todos.Add(new Todo { Title = "kup mleko" }); return Task.CompletedTask; })
            .WithHangfire(o => o.Configure = _ => Interlocked.Increment(ref calls))
            .BuildAsync();
        var id = (await app.Db<AppDb>().All<Todo>()).Single().Id;
        (await app.CreateClient().PostAsync($"/todos/{id}/shout", null)).EnsureSuccessStatusCode();
        await app.Hangfire().WaitForIdleAsync();

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task App_JobActivator_registered_in_DI_is_not_replaced()
    {
        // Rejestracja aplikacji jest przed krokami WithHangfire (jak w Program.cs), więc budujemy osobny builder.
        await using var app = await TestApp.For<Program>()
            .ConfigureServices(s => s.AddSingleton<JobActivator>(new MarkerActivator()))
            .WithInMemoryDatabase<AppDb>()
            .WithHangfire()
            .BuildAsync();

        Assert.IsType<MarkerActivator>(app.Services.GetRequiredService<JobActivator>());
    }

    private sealed class MarkerActivator : JobActivator
    {
        public override object ActivateJob(Type jobType) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Failed_job_throws_with_exception_details()
    {
        await using var app = await Base.BuildAsync();
        await app.CreateClient().PostAsync("/todos/1/explode", null);

        var ex = await Assert.ThrowsAsync<HangfireJobFailedException>(() => app.Hangfire().WaitForIdleAsync());
        Assert.Contains("Boom 1", ex.Message);
        Assert.Single(app.Hangfire().Failed);
    }

    [Fact]
    public async Task Find_matches_arguments()
    {
        await using var app = await Base.BuildAsync();
        await app.CreateClient().PostAsync("/todos/1/shout", null);
        await app.Hangfire().WaitForIdleAsync();

        Assert.Single(app.Hangfire().Find<ITodoJobs>(x => x.Shout(1)));
        Assert.Empty(app.Hangfire().Find<ITodoJobs>(x => x.Shout(2)));
    }

    [Fact]
    public async Task Parallel_apps_have_isolated_jobs()
    {
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var app = await Base.BuildAsync();
            await app.CreateClient().PostAsync("/todos/1/shout", null);
            await app.Hangfire().WaitForIdleAsync();
            Assert.Single(app.Hangfire().Jobs);
            Assert.Equal("KUP MLEKO", (await app.Db<AppDb>().All<Todo>()).Single().Title);
        }));
    }

    [Fact]
    public async Task Server_runs_with_limited_workers_by_default_and_option_overrides_it()
    {
        await using var byDefault = await Base.BuildAsync();
        await using var custom = await TestApp.For<Program>()
            .WithInMemoryDatabase<AppDb>()
            .WithHangfire(o => o.WorkerCount = 1)
            .BuildAsync();

        Assert.Equal(2, await WorkersAsync(byDefault));
        Assert.Equal(1, await WorkersAsync(custom));
    }

    private static async Task<int> WorkersAsync<T>(TestApp<T> app) where T : class
    {
        var api = app.Services.GetRequiredService<JobStorage>().GetMonitoringApi();
        for (var i = 0; i < 200; i++)   // serwer rejestruje się w storage chwilę po starcie hosta
        {
            if (api.Servers() is { Count: > 0 } servers) return servers.Sum(s => s.WorkersCount);
            await Task.Delay(10);
        }
        return 0;
    }
}
