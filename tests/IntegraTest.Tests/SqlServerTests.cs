using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using FluentMigrator;
using Hangfire;
using Hangfire.InMemory;
using IntegraTest.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace IntegraTest.Tests;

[Migration(202601010001)]
public class CreateTodos : Migration
{
    public static int Runs;

    public override void Up()
    {
        Interlocked.Increment(ref Runs);
        Create.Table("Todos")
            .WithColumn("Id").AsInt32().PrimaryKey().Identity()
            .WithColumn("Title").AsString(200).NotNullable()
            .WithColumn("CreatedAt").AsDateTime2().NotNullable();
    }

    public override void Down() => Delete.Table("Todos");
}

/// <summary>Uruchamiane tylko, gdy ustawiono INTEGRATEST_SQLSERVER (connection string do serwera).</summary>
public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute()
    {
        if (SqlServerSetup.Db is null) Skip = "Ustaw INTEGRATEST_SQLSERVER, aby uruchomić testy SQL Server.";
    }
}

internal static class SqlServerSetup
{
    public static SqlServerTestDatabase? Db;

    [ModuleInitializer]
    internal static void Init()
    {
        var cs = Environment.GetEnvironmentVariable("INTEGRATEST_SQLSERVER");
        if (string.IsNullOrWhiteSpace(cs)) return;
        Db = SqlServerTestDatabase.Register(new SqlServerTestDatabaseOptions
        {
            ServerConnectionString = cs,
            MigrationAssemblies = [typeof(CreateTodos).Assembly],
        });
    }
}

public class SqlServerTests
{
    private static readonly TestAppBuilder<Program> Base = TestApp.For<Program>();

    [SqlServerFact]
    public async Task Uses_shared_migrated_database()
    {
        await using var app = await Base.WithSqlServerDatabase<Program, AppDb>(SqlServerSetup.Db!).BuildAsync();

        (await app.CreateClient().PostAsJsonAsync("/todos", new TodoDto("sql"))).EnsureSuccessStatusCode();

        Assert.Contains(await app.Db<AppDb>().All<Todo>(), t => t.Title == "sql");
    }

    [SqlServerFact]
    public async Task ResetAsync_clears_data_but_keeps_schema_and_migration_history()
    {
        var db = SqlServerSetup.Db!;
        await using (var app = await Base.WithSqlServerDatabase<Program, AppDb>(db).BuildAsync())
            await app.Db<AppDb>().Create(new Todo { Title = "x" });

        await db.ResetAsync();

        await using var app2 = await Base.WithSqlServerDatabase<Program, AppDb>(db, resetBeforeStart: true).BuildAsync();
        Assert.Equal(0, await app2.Db<AppDb>().Count<Todo>());
        await using var conn = new SqlConnection(db.ConnectionString);
        await conn.OpenAsync();
        Assert.True((int)(await new SqlCommand("SELECT COUNT(*) FROM VersionInfo", conn).ExecuteScalarAsync())! > 0);
    }

    [SqlServerFact]
    public async Task Migration_and_database_created_once_for_many_apps()
    {
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var app = await Base.WithSqlServerDatabase<Program, AppDb>(SqlServerSetup.Db!).BuildAsync();
            await app.Db<AppDb>().All<Todo>();
        }));

        Assert.Equal(1, CreateTodos.Runs);
        await using var conn = new SqlConnection(SqlServerSetup.Db!.ConnectionString);
        await conn.OpenAsync();
        Assert.Equal(1, await new SqlCommand(
            $"SELECT COUNT(*) FROM sys.databases WHERE name = '{SqlServerSetup.Db.DatabaseName}'", conn)
            .ExecuteScalarAsync() is int n ? n : 0);
    }

    [SqlServerFact]
    public async Task Hangfire_job_uses_in_memory_storage_and_writes_to_real_sql_server()
    {
        // DbContext -> prawdziwy SQL Server (wspólna baza z migracjami), Hangfire -> InMemoryStorage.
        await using var app = await Base
            .WithSqlServerDatabase<Program, AppDb>(SqlServerSetup.Db!)
            .WithHangfire()
            .BuildAsync();

        Assert.IsType<InMemoryStorage>(app.Services.GetRequiredService<JobStorage>());

        var title = $"kup mleko {Guid.NewGuid():N}";               // baza jest wspólna – unikalne dane
        var todo = await app.Db<AppDb>().Create(new Todo { Title = title });

        (await app.CreateClient().PostAsync($"/todos/{todo.Id}/shout", null)).EnsureSuccessStatusCode();
        await app.Hangfire().WaitForIdleAsync();

        Assert.Single(app.Hangfire().Find<ITodoJobs>(x => x.Shout(todo.Id)), j => j.IsSucceeded);
        Assert.Equal(title.ToUpperInvariant(), (await app.Db<AppDb>().Find<Todo>(todo.Id))!.Title);

        // dane są naprawdę w SQL Server, a nie w pamięci
        await using var conn = new SqlConnection(SqlServerSetup.Db!.ConnectionString);
        await conn.OpenAsync();
        var cmd = new SqlCommand("SELECT Title FROM Todos WHERE Id = @id", conn);
        cmd.Parameters.AddWithValue("@id", todo.Id);
        Assert.Equal(title.ToUpperInvariant(), (string?)await cmd.ExecuteScalarAsync());
    }
}
