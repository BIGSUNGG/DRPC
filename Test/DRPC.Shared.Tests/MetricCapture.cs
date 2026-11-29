using System.Diagnostics.Metrics;

namespace DRPC.Shared.Tests;

/// <summary>One recorded measurement: the instrument name, its value and the tags it carried.</summary>
internal sealed record Measurement(string Name, double Value, IReadOnlyDictionary<string, object?> Tags)
{
    public string? Tag(string key) => Tags.TryGetValue(key, out object? value) ? value as string : null;
}

/// <summary>
/// Subscribes to the <c>DRPC</c> meter for the lifetime of a test and keeps every measurement, so the fixed instrument
/// names and tags can be asserted instead of assumed.
/// </summary>
internal sealed class MetricCapture : IDisposable
{
    readonly MeterListener _listener = new();
    readonly List<Measurement> _measurements = new();

    public MetricCapture()
        : this(Array.Empty<string>())
    {
    }

    /// <summary>
    /// Subscribes to the <c>DRPC</c> meter, or to just the named instruments — a partial collector is a real dashboard
    /// (one graph per instrument) and it is what exercises the per-instrument guards.
    /// </summary>
    public MetricCapture(params string[] instruments)
    {
        var wanted = instruments.Where(static name => !string.IsNullOrEmpty(name)).ToHashSet(StringComparer.Ordinal);
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "DRPC" && (wanted.Count == 0 || wanted.Contains(instrument.Name)))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };

        _listener.SetMeasurementEventCallback<long>(OnMeasured);
        _listener.SetMeasurementEventCallback<double>(OnMeasured);
        _listener.Start();
    }

    void OnMeasured<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
        where T : struct
    {
        var copy = new Dictionary<string, object?>(tags.Length, StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            copy[tag.Key] = tag.Value;
        }

        lock (_measurements)
        {
            _measurements.Add(new Measurement(instrument.Name, Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture), copy));
        }
    }

    IReadOnlyList<Measurement> Snapshot()
    {
        lock (_measurements)
        {
            return _measurements.ToArray();
        }
    }

    /// <summary>Total of every measurement recorded under <paramref name="instrumentName"/> (0 when there was none).</summary>
    public double Sum(string instrumentName) => Snapshot().Where(m => m.Name == instrumentName).Sum(m => m.Value);

    /// <summary>The single measurement recorded under <paramref name="instrumentName"/> — fails when there was not exactly one.</summary>
    public Measurement Single(string instrumentName)
    {
        Measurement[] matches = Snapshot().Where(m => m.Name == instrumentName).ToArray();
        Xunit.Assert.Single(matches);
        return matches[0];
    }

    public void Dispose() => _listener.Dispose();
}
