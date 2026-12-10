namespace IntegraTest.Tests;

/// <summary>Zlicza wywołania callbacka <c>AddHangfire</c> aplikacji (sample: <see cref="IHangfireConfigProbe"/>).</summary>
internal sealed class CountingProbe : IHangfireConfigProbe
{
    public int Calls;
    public void Called() => Interlocked.Increment(ref Calls);
}
