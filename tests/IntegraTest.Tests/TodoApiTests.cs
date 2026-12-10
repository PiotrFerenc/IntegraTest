using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using IntegraTest;
using NSubstitute;

namespace IntegraTest.Tests;

internal static class Hooks
{
    public static int Started, Ended;

    [ModuleInitializer]
    internal static void Init()
    {
        TestSession.OnStart(() => Interlocked.Increment(ref Started));
        TestSession.OnEnd(() => { Interlocked.Increment(ref Ended); Console.WriteLine("[IntegraTest] after all"); });
    }
}

public class FakeClock : IClock { public DateTime Now => new(2030, 1, 1); }

public class TodoApiTests
{
    // Bazowa konfiguracja jest niemutowalna – bezpiecznie współdzielona przez równoległe testy.
    private static readonly TestAppBuilder<Program> Base = TestApp.For<Program>()
        .WithService<IClock, FakeClock>(Microsoft.Extensions.DependencyInjection.ServiceLifetime.Singleton)
        .WithHangfire();

    public static IEnumerable<object[]> Providers => new[]
    {
        new object[] { "inmemory" }, new object[] { "sqlite" }
    };

    private static DbProvider Pick(string n) => n == "sqlite" ? DbProviders.SqliteInMemory : DbProviders.InMemory;

    [Theory, MemberData(nameof(Providers))]
    public async Task Post_creates_todo_with_faked_clock(string provider)
    {
        await using var app = await Base.WithDatabase<AppDb>(Pick(provider)).BuildAsync();

        var res = await app.CreateClient().PostAsJsonAsync("/todos", new TodoDto("a"));
        res.EnsureSuccessStatusCode();

        var all = await app.Db<AppDb>().All<Todo>();
        Assert.Single(all);
        Assert.Equal(new DateTime(2030, 1, 1), all[0].CreatedAt);
    }

    [Fact]
    public async Task Seed_then_get_and_crud()
    {
        await using var app = await Base
            .WithInMemoryDatabase<AppDb>(db => { db.Todos.Add(new Todo { Title = "seed" }); return Task.CompletedTask; })
            .BuildAsync();

        var list = await app.CreateClient().GetFromJsonAsync<List<Todo>>("/todos");
        Assert.Equal("seed", Assert.Single(list!).Title);

        var db = app.Db<AppDb>();
        var t = await db.Create(new Todo { Title = "x" });
        await db.Update<Todo>(t.Id, e => e.Title = "y");
        Assert.Equal("y", (await db.Find<Todo>(t.Id))!.Title);
        Assert.True(await db.DeleteByKey<Todo>(t.Id));
        Assert.Equal(1, await db.Count<Todo>());
    }

    [Fact]
    public async Task WithMock_replaces_service_and_exposes_mock()
    {
        await using var app = await TestApp.For<Program>()
            .WithMock<IClock>(c => c.Now.Returns(new DateTime(2040, 2, 2)))
            .WithInMemoryDatabase<AppDb>()
            .WithHangfire()
            .BuildAsync();

        await app.CreateClient().PostAsJsonAsync("/todos", new TodoDto("m"));

        Assert.Equal(new DateTime(2040, 2, 2), (await app.Db<AppDb>().All<Todo>())[0].CreatedAt);
        _ = app.Mock<IClock>().Received(1).Now;
    }

    [Fact]
    public async Task Parallel_apps_are_isolated()
    {
        var tasks = Enumerable.Range(0, 8).Select(async i =>
        {
            await using var app = await Base.WithDatabase<AppDb>(DbProviders.SqliteInMemory).BuildAsync();
            await app.CreateClient().PostAsJsonAsync("/todos", new TodoDto($"t{i}"));
            return await app.Db<AppDb>().Count<Todo>();
        });
        Assert.All(await Task.WhenAll(tasks), c => Assert.Equal(1, c));
        Assert.Equal(1, Hooks.Started);
    }
}
