using Hangfire.Logging;

namespace IntegraTest;

/// <summary>
/// Hangfire trzyma logger w stanie globalnym (statycznym). AddHangfire ustawia tam LoggerFactory aplikacji,
/// który po jej zwolnieniu jest martwy – kolejna aplikacja w tym samym procesie wywaliłaby się na
/// ObjectDisposedException. W testach logi Hangfire są więc wyciszone providerem, którego nie da się zwolnić.
/// </summary>
internal sealed class QuietLogProvider : ILogProvider
{
    public static readonly QuietLogProvider Instance = new();

    public static void Apply() => LogProvider.SetCurrentLogProvider(Instance);

    public ILog GetLogger(string name) => QuietLog.Instance;

    public IDisposable OpenNestedContext(string message) => Noop.Instance;
    public IDisposable OpenMappedContext(string key, string value, bool destructure = false) => Noop.Instance;

    private sealed class QuietLog : ILog
    {
        public static readonly QuietLog Instance = new();
        public bool Log(LogLevel logLevel, Func<string>? messageFunc, Exception? exception = null) => false;
    }

    private sealed class Noop : IDisposable
    {
        public static readonly Noop Instance = new();
        public void Dispose() { }
    }
}
