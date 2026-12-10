using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IntegraTest;

/// <summary>Uruchomiona aplikacja testowa. Zwolnij po teście (await using).</summary>
public sealed class TestApp<TEntryPoint> : IAsyncDisposable where TEntryPoint : class
{
    private readonly IReadOnlyList<IAsyncDisposable> _resources;

    internal TestApp(WebApplicationFactory<TEntryPoint> factory, IReadOnlyList<IAsyncDisposable> resources)
    {
        Factory = factory;
        _resources = resources;
    }

    public WebApplicationFactory<TEntryPoint> Factory { get; }
    public IServiceProvider Services => Factory.Services;

    public HttpClient CreateClient() => Factory.CreateClient();

    /// <summary>Zwraca mock zarejestrowany przez <c>WithMock&lt;T&gt;</c> (lub dowolny singleton) – do Received()/Returns().</summary>
    public T Mock<T>() where T : class => Services.GetRequiredService<T>();

    /// <summary>Stuby i zarejestrowane żądania wychodzące (wymaga <c>WithHttpStub</c>).</summary>
    public HttpStubs Http => Services.GetRequiredService<HttpStubs>();

    /// <summary>Operacje CRUD na wskazanym DbContext (każda w osobnym scope).</summary>
    public DbAccess<TContext> Db<TContext>() where TContext : DbContext => new(Services);

    /// <summary>Wykonuje akcję w scope DI, np. do pobrania serwisu.</summary>
    public async Task<T> InScope<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    public async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync();
        foreach (var r in _resources.Reverse()) await r.DisposeAsync();
    }
}
