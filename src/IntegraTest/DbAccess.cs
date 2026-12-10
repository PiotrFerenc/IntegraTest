using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IntegraTest;

/// <summary>Proste CRUD na DbContext aplikacji. Każda operacja działa we własnym scope (świeży kontekst, bez cache'u śledzenia).</summary>
public sealed class DbAccess<TContext>(IServiceProvider services) where TContext : DbContext
{
    /// <summary>Uniwersalny escape hatch: własna operacja na kontekście (bez zapisu).</summary>
    public async Task<T> Use<T>(Func<TContext, Task<T>> action)
    {
        await using var scope = services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<TContext>());
    }

    /// <summary>Własna operacja na kontekście, po której następuje SaveChanges.</summary>
    public Task Commit(Func<TContext, Task> action) => Use(async db =>
    {
        await action(db);
        return await db.SaveChangesAsync();
    });

    // ---- Create ----
    public async Task<TEntity> Create<TEntity>(TEntity entity) where TEntity : class
    {
        await Commit(db => { db.Add(entity); return Task.CompletedTask; });
        return entity;
    }

    public Task CreateMany<TEntity>(IEnumerable<TEntity> entities) where TEntity : class =>
        Commit(db => db.AddRangeAsync(entities.Cast<object>()));

    /// <summary>Wstawia dowolne encje (różnych typów) naraz.</summary>
    public Task Seed(params object[] entities) => Commit(db => db.AddRangeAsync(entities));

    // ---- Read ----
    public Task<TEntity?> Find<TEntity>(params object[] keys) where TEntity : class =>
        Use(db => db.Set<TEntity>().FindAsync(keys).AsTask());

    public Task<List<TEntity>> All<TEntity>() where TEntity : class =>
        Use(db => db.Set<TEntity>().AsNoTracking().ToListAsync());

    public Task<List<TResult>> Query<TEntity, TResult>(Func<IQueryable<TEntity>, IQueryable<TResult>> query)
        where TEntity : class =>
        Use(db => query(db.Set<TEntity>().AsNoTracking()).ToListAsync());

    public Task<int> Count<TEntity>(Func<IQueryable<TEntity>, IQueryable<TEntity>>? filter = null) where TEntity : class =>
        Use(db => (filter?.Invoke(db.Set<TEntity>()) ?? db.Set<TEntity>()).CountAsync());

    public Task<bool> Exists<TEntity>(Func<IQueryable<TEntity>, IQueryable<TEntity>> filter) where TEntity : class =>
        Use(db => filter(db.Set<TEntity>()).AnyAsync());

    // ---- Update ----
    public async Task<TEntity> Update<TEntity>(TEntity entity) where TEntity : class
    {
        await Commit(db => { db.Update(entity); return Task.CompletedTask; });
        return entity;
    }

    /// <summary>Wczytuje encję po kluczu, modyfikuje i zapisuje. Zwraca zaktualizowaną encję.</summary>
    public async Task<TEntity> Update<TEntity>(object key, Action<TEntity> mutate) where TEntity : class
    {
        TEntity? result = null;
        await Commit(async db =>
        {
            result = await db.Set<TEntity>().FindAsync(key)
                     ?? throw new InvalidOperationException($"{typeof(TEntity).Name} o kluczu '{key}' nie istnieje.");
            mutate(result);
        });
        return result!;
    }

    // ---- Delete ----
    public Task Delete<TEntity>(TEntity entity) where TEntity : class =>
        Commit(db => { db.Remove(entity); return Task.CompletedTask; });

    /// <summary>Usuwa po kluczu; zwraca false, jeśli encji nie było.</summary>
    public async Task<bool> DeleteByKey<TEntity>(params object[] keys) where TEntity : class
    {
        var found = false;
        await Commit(async db =>
        {
            var e = await db.Set<TEntity>().FindAsync(keys);
            if (e is null) return;
            found = true;
            db.Remove(e);
        });
        return found;
    }

    /// <summary>Czyści całą tabelę.</summary>
    public Task Clear<TEntity>() where TEntity : class =>
        Commit(async db => db.Set<TEntity>().RemoveRange(await db.Set<TEntity>().ToListAsync()));
}
