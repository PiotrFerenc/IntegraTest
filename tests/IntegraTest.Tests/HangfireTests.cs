using System.Net.Http.Json;
using IntegraTest;
using Microsoft.Extensions.DependencyInjection;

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

    private sealed class CountingProbe : IHangfireConfigProbe
    {
        public int Calls;
        public void Called() => Interlocked.Increment(ref Calls);
    }

    [Fact]
    public async Task App_hangfire_configuration_callback_is_not_executed()
    {
        // Callback AddHangfire(c => c.UseSqlServerStorage(cs z appsettings)) nie może się wykonać (łączyłby się z bazą z appsettings).
        var probe = new CountingProbe();
        await using var app = await Base.ConfigureServices(s => s.AddSingleton<IHangfireConfigProbe>(probe)).BuildAsync();
        await app.CreateClient().PostAsync("/todos/1/shout", null);
        await app.Hangfire().WaitForIdleAsync();

        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    public async Task Without_WithHangfire_the_app_callback_runs()   // kontrola: probe faktycznie wykrywa callback
    {
        var probe = new CountingProbe();
        await using var app = await TestApp.For<Program>()
            .WithInMemoryDatabase<AppDb>()
            .ConfigureServices(s => s.AddSingleton<IHangfireConfigProbe>(probe))
            .BuildAsync();
        await app.CreateClient().GetAsync("/todos");

        Assert.True(probe.Calls > 0);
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
}
