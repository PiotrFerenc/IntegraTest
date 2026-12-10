namespace IntegraTest;

/// <summary>
/// Globalny cykl życia sesji testowej: akcja "przed wszystkimi testami" (raz) i "po wszystkich testach" (raz).
/// Niezależne od frameworka testowego. Rejestrację wykonaj jak najwcześniej, np. w [ModuleInitializer].
/// </summary>
public static class TestSession
{
    private static readonly object Gate = new();
    private static readonly List<Func<Task>> Before = new();
    private static readonly List<Func<Task>> After = new();
    private static Task? _started;
    private static int _shutdownDone;

    static TestSession() =>
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ShutdownAsync().GetAwaiter().GetResult();

    /// <summary>Rejestruje akcję wykonywaną jednokrotnie przed pierwszym testem (w kolejności rejestracji).</summary>
    public static void OnStart(Func<Task> action)
    {
        lock (Gate)
        {
            if (_started is not null)
                throw new InvalidOperationException("Sesja testowa już wystartowała – zarejestruj OnStart wcześniej.");
            Before.Add(action);
        }
    }

    public static void OnStart(Action action) => OnStart(() => { action(); return Task.CompletedTask; });

    /// <summary>Rejestruje akcję wykonywaną jednokrotnie po ostatnim teście (w odwrotnej kolejności rejestracji).</summary>
    public static void OnEnd(Func<Task> action)
    {
        lock (Gate) After.Add(action);
    }

    public static void OnEnd(Action action) => OnEnd(() => { action(); return Task.CompletedTask; });

    /// <summary>Bezpieczne wątkowo – akcje startowe wykonają się raz, pozostałe testy czekają na wynik.</summary>
    public static Task EnsureStartedAsync()
    {
        lock (Gate)
            return _started ??= RunAll(Before.ToArray());
    }

    /// <summary>Uruchamia akcje końcowe (tylko jeśli sesja wystartowała, tylko raz). Wywoływane też przy zamknięciu procesu.</summary>
    public static async Task ShutdownAsync()
    {
        Task? started;
        Func<Task>[] actions;
        lock (Gate)
        {
            started = _started;
            if (started is null || Interlocked.Exchange(ref _shutdownDone, 1) == 1) return;
            actions = After.AsEnumerable().Reverse().ToArray();
        }

        try { await started.ConfigureAwait(false); } catch { /* start się nie udał – i tak sprzątamy */ }
        await RunAll(actions).ConfigureAwait(false);
    }

    private static async Task RunAll(IEnumerable<Func<Task>> actions)
    {
        foreach (var a in actions) await a().ConfigureAwait(false);
    }
}
