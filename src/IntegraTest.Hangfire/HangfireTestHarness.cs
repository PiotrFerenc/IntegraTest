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

            await Task.Delay(10, ct);
        }
    }

    /// <summary>Diagnostyka z limitem 2 s – przy własnym, wolnym lub niedostępnym storage nie opóźnia komunikatu o timeoucie.</summary>
    private async Task<string> DiagnosticsAsync()
    {
        try { return await Task.Run(Diagnostics).WaitAsync(TimeSpan.FromSeconds(2)); }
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
        var args = expected.Args.Select(SerializationHelper.Serialize).ToArray();
        return Jobs.Where(j => j.Job is { } a
            && a.Type == expected.Type
            && a.Method == expected.Method
            && a.Args.Select(SerializationHelper.Serialize).SequenceEqual(args)).ToList();
    }

    private IReadOnlyList<HangfireJob> Snapshot()
    {
        using var connection = _storage.GetConnection();
        var api = _storage.GetMonitoringApi();
        var result = new List<HangfireJob>();
        foreach (var id in _tracker.Ids)
        {
            var data = connection.GetJobData(id);
            if (data is null) { result.Add(new(id, "Deleted", null, null)); continue; }

            string? error = null;
            if (data.State == "Failed")
            {
                var entry = api.JobDetails(id)?.History.FirstOrDefault(h => h.StateName == "Failed");
                if (entry is not null && entry.Data.TryGetValue("ExceptionDetails", out var d)) error = d;
            }
            result.Add(new(id, data.State ?? "Unknown", data.Job, error));
        }
        return result;
    }
}
