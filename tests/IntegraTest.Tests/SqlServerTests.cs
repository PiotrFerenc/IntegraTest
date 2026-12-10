using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using FluentMigrator;
using IntegraTest.SqlServer;
using Microsoft.Data.SqlClient;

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
}
