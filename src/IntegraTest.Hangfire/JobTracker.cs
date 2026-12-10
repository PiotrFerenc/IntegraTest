using Hangfire;
using Hangfire.Client;
using Hangfire.Common;

namespace IntegraTest;

/// <summary>
/// Filtr klienta zapamiętujący identyfikatory wszystkich jobów utworzonych w danej aplikacji
/// (także tych tworzonych przez inne joby i continuations). Dzięki temu czekamy dokładnie na „nasze” joby.
/// </summary>
internal sealed class JobTracker : IClientFilter
{
    private readonly object _gate = new();
    private readonly List<string> _ids = new();

    public IReadOnlyList<string> Ids
    {
        get { lock (_gate) return _ids.ToList(); }
    }

    public void OnCreating(CreatingContext context) { }

    public void OnCreated(CreatedContext context)
    {
        var id = context.BackgroundJob?.Id;
        if (id is null || context.Exception is not null) return;
        lock (_gate) _ids.Add(id);
    }
}

/// <summary>
/// Provider filtrów per aplikacja: filtry globalne Hangfire (bez automatycznych ponowień, żeby błąd joba był
/// widoczny od razu), plus tracker. Atrybut [AutomaticRetry] na samej metodzie nadal działa.
/// </summary>
internal sealed class TestFilterProvider(JobTracker tracker) : IJobFilterProvider
{
    private static readonly AutomaticRetryAttribute NoRetry = new() { Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail };

    public IEnumerable<JobFilter> GetFilters(Job job)
    {
        foreach (var f in JobFilterProviders.Providers.GetFilters(job))
        {
            if (f.Instance is AutomaticRetryAttribute && f.Scope == JobFilterScope.Global) continue;
            yield return f;
        }
        yield return new JobFilter(NoRetry, JobFilterScope.Global, null);
        yield return new JobFilter(tracker, JobFilterScope.Global, null);
    }
}
