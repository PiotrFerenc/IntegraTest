using System.Reflection;
using System.Text.RegularExpressions;
using FluentMigrator.Runner;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Respawn;

namespace IntegraTest.SqlServer;

/// <summary>Ustawienia wspólnej bazy SQL Server dla całej sesji testowej.</summary>
public sealed record SqlServerTestDatabaseOptions
{
    /// <summary>Connection string do SERWERA (baza dowolna, np. master); użytkownik musi móc robić CREATE/DROP DATABASE.</summary>
    public required string ServerConnectionString { get; init; }

    /// <summary>Assembly z migracjami FluentMigrator (klasy z [Migration]).</summary>
    public required IReadOnlyList<Assembly> MigrationAssemblies { get; init; }

    /// <summary>Nazwa bazy. Domyślnie unikalna na proces: IntegraTest_{guid}. Dozwolone: litery, cyfry, _.</summary>
    public string DatabaseName { get; init; } = $"IntegraTest_{Guid.NewGuid():N}";

    /// <summary>Usunąć bazę po wszystkich testach (domyślnie tak).</summary>
    public bool DropOnEnd { get; init; } = true;

    /// <summary>Tabele pomijane przy <see cref="SqlServerTestDatabase.ResetAsync"/> (domyślnie tabela FluentMigrator).</summary>
    public IReadOnlyList<string> ResetIgnoreTables { get; init; } = ["VersionInfo"];

    /// <summary>Opcjonalna dodatkowa konfiguracja runnera FluentMigrator (np. tagi, timeout, profile).</summary>
    public Action<IMigrationRunnerBuilder>? ConfigureRunner { get; init; }
}

/// <summary>
/// Jedna baza SQL Server tworzona RAZ przed pierwszym testem (CREATE DATABASE + migracje FluentMigrator)
/// i opcjonalnie usuwana RAZ po ostatnim. Współdzielona przez wszystkie testy w procesie.
/// </summary>
public sealed class SqlServerTestDatabase
{
    private static readonly Regex SafeName = new("^[A-Za-z0-9_]+$", RegexOptions.Compiled);

    private readonly SemaphoreSlim _resetGate = new(1, 1);
    private readonly IReadOnlyList<string> _ignoreTables;
    private Respawner? _respawner;

    private SqlServerTestDatabase(string name, string connectionString, IReadOnlyList<string> ignoreTables)
    {
        DatabaseName = name;
        ConnectionString = connectionString;
        _ignoreTables = ignoreTables;
    }

    /// <summary>
    /// Czyści dane we wszystkich tabelach (Respawn: kolejność wg kluczy obcych, bez tabeli migracji).
    /// Schemat i migracje zostają. UWAGA: baza jest wspólna – nie wywołuj równolegle z testami, które
    /// na niej pracują (serializuj je np. xUnit [Collection]).
    /// </summary>
    public async Task ResetAsync()
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();

        await _resetGate.WaitAsync();
        try
        {
            _respawner ??= await Respawner.CreateAsync(conn, new RespawnerOptions
            {
                DbAdapter = DbAdapter.SqlServer,
                TablesToIgnore = _ignoreTables.Select(t => new Respawn.Graph.Table(t)).ToArray()
            });
            await _respawner.ResetAsync(conn);
        }
        finally { _resetGate.Release(); }
    }

    public string DatabaseName { get; }

    /// <summary>Connection string do utworzonej bazy.</summary>
    public string ConnectionString { get; }

    /// <summary>Provider do <c>WithDatabase&lt;TContext&gt;</c> – wskazuje na wspólną bazę.</summary>
    public DbProvider Provider => _ => DbProviders.Custom(o => o.UseSqlServer(ConnectionString));

    /// <summary>
    /// Rejestruje w <see cref="TestSession"/> utworzenie bazy + migracje (OnStart) oraz usunięcie bazy (OnEnd).
    /// Wywołaj raz, jak najwcześniej (np. [ModuleInitializer]).
    /// </summary>
    public static SqlServerTestDatabase Register(SqlServerTestDatabaseOptions options)
    {
        if (!SafeName.IsMatch(options.DatabaseName))
            throw new ArgumentException("DatabaseName może zawierać tylko litery, cyfry i '_'.", nameof(options));

        var server = new SqlConnectionStringBuilder(options.ServerConnectionString);
        var db = new SqlServerTestDatabase(options.DatabaseName,
            new SqlConnectionStringBuilder(options.ServerConnectionString) { InitialCatalog = options.DatabaseName }
                .ConnectionString, options.ResetIgnoreTables);

        TestSession.OnStart(async () =>
        {
            await ExecuteOnServerAsync(server, $"""
                IF DB_ID(N'{options.DatabaseName}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{options.DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{options.DatabaseName}];
                END;
                CREATE DATABASE [{options.DatabaseName}];
                """);
            Migrate(db.ConnectionString, options);
        });

        if (options.DropOnEnd)
            TestSession.OnEnd(async () =>
            {
                SqlConnection.ClearAllPools();
                await ExecuteOnServerAsync(server, $"""
                    IF DB_ID(N'{options.DatabaseName}') IS NOT NULL
                    BEGIN
                        ALTER DATABASE [{options.DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                        DROP DATABASE [{options.DatabaseName}];
                    END;
                    """);
            });

        return db;
    }

    private static async Task ExecuteOnServerAsync(SqlConnectionStringBuilder server, string sql)
    {
        var csb = new SqlConnectionStringBuilder(server.ConnectionString) { InitialCatalog = "master" };
        await using var conn = new SqlConnection(csb.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static void Migrate(string connectionString, SqlServerTestDatabaseOptions options)
    {
        using var sp = new ServiceCollection()
            .AddFluentMigratorCore()
            .ConfigureRunner(r =>
            {
                r.AddSqlServer()
                 .WithGlobalConnectionString(connectionString)
                 .ScanIn(options.MigrationAssemblies.ToArray()).For.Migrations();
                options.ConfigureRunner?.Invoke(r);
            })
            .BuildServiceProvider(validateScopes: false);

        sp.GetRequiredService<IMigrationRunner>().MigrateUp();
    }
}

public static class SqlServerExtensions
{
    /// <summary>
    /// Podmienia <typeparamref name="TContext"/> na wspólną bazę SQL Server. Schemat pochodzi z migracji
    /// FluentMigrator, więc EnsureCreated jest wyłączone. <paramref name="resetBeforeStart"/> czyści dane przed
    /// seedem (czysty stan na test; tylko dla testów wykonywanych sekwencyjnie na wspólnej bazie).
    /// </summary>
    public static TestAppBuilder<TEntryPoint> WithSqlServerDatabase<TEntryPoint, TContext>(
        this TestAppBuilder<TEntryPoint> builder,
        SqlServerTestDatabase database,
        Func<TContext, Task>? seed = null,
        bool resetBeforeStart = false)
        where TEntryPoint : class where TContext : DbContext =>
        builder.WithDatabase<TContext>(database.Provider,
            async db =>
            {
                if (resetBeforeStart) await database.ResetAsync();
                if (seed is not null) await seed(db);
            },
            ensureCreated: false);
}
