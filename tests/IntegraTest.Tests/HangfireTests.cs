using System.Net.Http.Json;
using IntegraTest;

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
