using System.Linq.Expressions;
using System.Reflection;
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

    // Hangfire nie udostępnia publicznie bieżącego providera; czytamy jego prywatne pole skompilowanym delegatem
    // (jednorazowy koszt). Gdyby pole zniknęło w nowszej wersji, wracamy do bezwarunkowego zapisu.
    private static readonly Func<ILogProvider?>? ReadCurrent = CreateReader();

    private static Func<ILogProvider?>? CreateReader()
    {
        try
        {
            var field = typeof(LogProvider).GetField("_currentLogProvider", BindingFlags.Static | BindingFlags.NonPublic);
            if (field is null || !typeof(ILogProvider).IsAssignableFrom(field.FieldType)) return null;
            return Expression.Lambda<Func<ILogProvider?>>(Expression.Convert(Expression.Field(null, field), typeof(ILogProvider))).Compile();
        }
        catch { return null; }
    }

    /// <summary>Idempotentne: gdy wyciszony provider jest już ustawiony, tylko odczyt (bez zapisu i zdarzenia zmiany providera).</summary>
    public static void Apply()
    {
        if (ReadCurrent is not null && ReferenceEquals(ReadCurrent(), Instance)) return;
        LogProvider.SetCurrentLogProvider(Instance);
    }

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
