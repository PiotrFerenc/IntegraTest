using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace IntegraTest;

/// <summary>Wynik utworzenia bazy dla jednej instancji aplikacji: konfiguracja EF + zasób do zwolnienia.</summary>
public sealed record DbSession(Action<DbContextOptionsBuilder> Configure, IAsyncDisposable? Resource = null);

/// <summary>Fabryka sesji bazy. Argument to unikalna nazwa instancji testu (izolacja przy równoległości).</summary>
public delegate DbSession DbProvider(string uniqueName);

public static class DbProviders
{
    /// <summary>EF InMemory – osobna baza (unikalna nazwa) dla każdej aplikacji.</summary>
    public static DbProvider InMemory { get; } =
        name => new(o => o.UseInMemoryDatabase(name));

    /// <summary>SQLite in-memory – prawdziwy SQL relacyjny; połączenie żyje tyle co aplikacja.</summary>
    public static DbProvider SqliteInMemory { get; } = _ =>
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        return new(o => o.UseSqlite(conn), conn);
    };

    /// <summary>SQLite w pliku tymczasowym; plik jest usuwany po teście.</summary>
    public static DbProvider SqliteFile { get; } = name =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"integratest_{name}.db");
        return new(o => o.UseSqlite($"DataSource={path}"), new Cleanup(() =>
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }));
    };

    /// <summary>
    /// Dowolny provider (SQL Server, PostgreSQL, Testcontainers...): podajesz konfigurację zależną od nazwy instancji
    /// i opcjonalnie sprzątanie, np. <c>name =&gt; DbProviders.Custom(o =&gt; o.UseSqlServer(cs($"t_{name}")), dropDb)</c>.
    /// </summary>
    public static DbSession Custom(Action<DbContextOptionsBuilder> configure, Func<Task>? cleanup = null) =>
        new(configure, cleanup is null ? null : new Cleanup(cleanup));

    private sealed class Cleanup(Func<Task> action) : IAsyncDisposable
    {
        public Cleanup(Action action) : this(() => { action(); return Task.CompletedTask; }) { }
        public ValueTask DisposeAsync() => new(action());
    }
}
