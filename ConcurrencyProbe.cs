namespace Comparison;

public static class ConcurrencyProbe
{
    private static int _active;
    private static int _maximum;
    public static int Maximum => _maximum;

    public static async Task<string> Run(string source, string value, CancellationToken cancellationToken = default)
    {
        int active = Interlocked.Increment(ref _active);
        int previous;
        do { previous = _maximum; }
        while (active > previous && Interlocked.CompareExchange(ref _maximum, active, previous) != previous);
        try
        {
            await Task.Delay(40, cancellationToken); // Simulated I/O, inside an executor/activity only.
            return $"{source}:{value}";
        }
        finally { Interlocked.Decrement(ref _active); }
    }
}
