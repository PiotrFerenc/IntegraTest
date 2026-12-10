using System.Linq.Expressions;
using Hangfire;
using Hangfire.Common;
using Hangfire.Storage;

namespace IntegraTest;

/// <summary>Stan joba widziany przez test.</summary>
public sealed record HangfireJob(string Id, string State, Job? Job, string? Error)
{
    public bool IsSucceeded => State == "Succeeded";
    public bool IsFailed => State == "Failed";
    public override string ToString() =>
        $"{Id}: {Job?.Type.Name}.{Job?.Method.Name}({string.Join(", ", Job?.Args ?? [])}) -> {State}";
}

/// <summary>Wyjątek zgłaszany, gdy job przeprocesowany w Hangfire zakończył się błędem.</summary>
public sealed class HangfireJobFailedException(string message) : Exception(message);

/// <summary>Dostęp do jobów Hangfire uruchomionych w aplikacji testowej: <c>app.Hangfire()</c>.</summary>
public sealed class HangfireTestHarness
{
    // Stany końcowe (Succeeded/Deleted) nie zmieniają się, więc nie odpytujemy o nie storage przy każdym Snapshot().
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, HangfireJob> _final = new();
    // Zserializowane argumenty jobów (Find) – liczone raz na job.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string[]> _serializedArgs = new();
    private readonly JobStorage _storage;
    private readonly JobTracker _tracker;
    private readonly TimeSpan _defaultTimeout;

    internal HangfireTestHarness(JobStorage storage, JobTracker tracker, TimeSpan defaultTimeout)
    {
        _storage = storage;
        _tracker = tracker;
        _defaultTimeout = defaultTimeout;
    }

    /// <summary>Wszystkie joby utworzone w tej aplikacji (w kolejności utworzenia) z aktualnym stanem.</summary>
    public IReadOnlyList<HangfireJob> Jobs => Snapshot();

    public IReadOnlyList<HangfireJob> Succeeded => Jobs.Where(j => j.IsSucceeded).ToList();
    public IReadOnlyList<HangfireJob> Failed => Jobs.Where(j => j.IsFailed).ToList();

    /// <summary>Joby wskazanej metody (typ, metoda i argumenty jak w wyrażeniu), niezależnie od stanu.</summary>
    public IReadOnlyList<HangfireJob> Find<T>(Expression<Func<T, Task>> call) => Match(Job.FromExpression(call));
    public IReadOnlyList<HangfireJob> Find<T>(Expression<Action<T>> call) => Match(Job.FromExpression(call));

    /// <summary>
    /// Czeka, aż WSZYSTKIE joby utworzone w aplikacji (łącznie z tworzonymi przez inne joby) osiągną stan końcowy.
    /// Rzuca <see cref="HangfireJobFailedException"/> natychmiast, gdy któryś job się nie powiódł,
    /// oraz <see cref="TimeoutException"/> (ze stanem jobów), gdy nie zdąży. Joby zaplanowane na później (Scheduled) są pomijane.
    /// </summary>
    public async Task WaitForIdleAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var limit = timeout ?? _defaultTimeout;
        var started = DateTime.UtcNow;
        var delay = 1;   // ms; narasta do 25 – krótkie joby kończą się szybko, długie nie obciążają storage
        while (true)
        {
            var jobs = Snapshot();

            var failed = jobs.Where(j => j.IsFailed).ToList();
            if (failed.Count > 0)
                throw new HangfireJobFailedException(
                    "IntegraTest: job Hangfire zakończył się błędem:\n" +
                    string.Join("\n\n", failed.Select(j => $"{j}\n{j.Error}")));

            if (jobs.All(j => j.State is "Succeeded" or "Deleted" or "Scheduled")) return;

            if (DateTime.UtcNow - started > limit)
            {
                var diagnostics = await DiagnosticsAsync();
                throw new TimeoutException(
                    $"IntegraTest: joby Hangfire nie zakończyły się w {limit.TotalSeconds:0.#}s " +
                    "(czy w aplikacji działa serwer Hangfire?). Stan:\n" + string.Join("\n", jobs) + "\n" + diagnostics);
            }

            await Task.Delay(delay, ct);
            delay = Math.Min(delay * 2, 25);
        }
    }

    /// <summary>Diagnostyka z limitem 2 s, na dedykowanym wątku (pula może być wyczerpana – to częsty powód braku serwera) – przy własnym, wolnym lub niedostępnym storage nie opóźnia komunikatu o timeoucie.</summary>
    private async Task<string> DiagnosticsAsync()
    {
        try { return await Task.Factory.StartNew(Diagnostics, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { return "Diagnostyka storage nie odpowiedziała w 2 s."; }
    }

    /// <summary>Stan serwerów i kolejek w storage – pomaga ustalić, czy worker w ogóle działa.</summary>
    private string Diagnostics()
    {
        try
        {
            var api = _storage.GetMonitoringApi();
            var servers = api.Servers();
            var now = DateTime.UtcNow;
            return $"Serwery w storage: {servers.Count}" +
                string.Concat(servers.Select(s =>
                    $"\n  - workers={s.WorkersCount}, queues=[{string.Join(",", s.Queues)}], " +
                    $"start={now - s.StartedAt:g} temu, heartbeat={(s.Heartbeat is { } h ? (now - h).ToString("g") + " temu" : "brak")}")) +
                string.Concat(api.Queues().Select(q => $"\n  kolejka {q.Name}: długość={q.Length}, pobrane={q.Fetched}")) +
                $"\n  wątki puli={ThreadPool.ThreadCount}, oczekujące zadania={ThreadPool.PendingWorkItemCount}";
        }
        catch (Exception e) { return "Diagnostyka niedostępna: " + e.GetType().Name + ": " + e.Message; }
    }

    private IReadOnlyList<HangfireJob> Match(Job expected)
    {
        string[]? expectedArgs = null;
        var result = new List<HangfireJob>();
        foreach (var j in Jobs)
        {
            // najpierw tanie porównanie typu i metody; argumenty serializujemy tylko dla kandydatów (i tylko raz na job)
            if (j.Job is not { } a || a.Type != expected.Type || a.Method != expected.Method) continue;
            expectedArgs ??= expected.Args.Select(SerializationHelper.Serialize).ToArray()!;
            var actual = _serializedArgs.GetOrAdd(j.Id, _ => a.Args.Select(SerializationHelper.Serialize).ToArray()!);
            if (actual.SequenceEqual(expectedArgs)) result.Add(j);
        }
        return result;
    }

    private IReadOnlyList<HangfireJob> Snapshot()
    {
        var ids = _tracker.Ids;
        var result = new List<HangfireJob>(ids.Count);
        IStorageConnection? connection = null;
        IMonitoringApi? api = null;
        try
        {
            foreach (var id in ids)
            {
                if (_final.TryGetValue(id, out var done)) { result.Add(done); continue; }

                connection ??= _storage.GetConnection();   // połączenie tylko, gdy jest job w stanie nieostatecznym
                var data = connection.GetJobData(id);
                if (data is null) { result.Add(_final[id] = new(id, "Deleted", null, null)); continue; }

                string? error = null;
                if (data.State == "Failed")
                {
                    api ??= _storage.GetMonitoringApi();    // monitoring API tylko dla jobów, które się nie powiodły
                    var entry = api.JobDetails(id)?.History.FirstOrDefault(h => h.StateName == "Failed");
                    if (entry is not null && entry.Data.TryGetValue("ExceptionDetails", out var d)) error = d;
                }
                var job = new HangfireJob(id, data.State ?? "Unknown", data.Job, error);
                if (job.State == "Succeeded") _final[id] = job;
                result.Add(job);
            }
        }
        finally { connection?.Dispose(); }
        return result;
    }
}
