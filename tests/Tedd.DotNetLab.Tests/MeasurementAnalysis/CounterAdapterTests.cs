using Tedd.DotNetLab.Analysis.Runtime;
using Tedd.DotNetLab.Contracts;
using Xunit;

namespace Tedd.DotNetLab.Tests.MeasurementAnalysis;

public sealed class CounterAdapterTests
{
    private static Dictionary<string, object> Instrument(string session) => new()
    {
        ["sessionId"] = session, ["instrumentId"] = 1, ["instrumentName"] = "requests",
        ["meterName"] = "web", ["meterVersion"] = "1", ["unit"] = "requests",
        ["meterScopeHash"] = "scope", ["instrumentType"] = "Counter", ["tags"] = "route=/"
    };

    private static void Start(ModernMetricsAdapter adapter, string session, int endMilliseconds, int periodMilliseconds)
    {
        adapter.Parse("Collection/Start", 0, endMilliseconds, new Dictionary<string, object>
        {
            ["sessionId"] = session,
            ["intervalStartTime"] = DateTimeOffset.UnixEpoch.AddMilliseconds(endMilliseconds - periodMilliseconds),
            ["intervalEndTime"] = DateTimeOffset.UnixEpoch.AddMilliseconds(endMilliseconds)
        });
    }

    private static IReadOnlyList<CounterPoint> Publish(ModernMetricsAdapter adapter, string session, int value, int increment)
    {
        var payload = Instrument(session);
        payload["value"] = value;
        payload["rate"] = increment;
        return adapter.Parse("CounterRateValuePublished", 2, 9999, payload);
    }

    [Fact, Case("UT-MET-SESSION-WINDOW", "FR-025,FR-032", "M1", "Unit")]
    public void InterleavedSessionsWithTheSameInstrumentIdRetainIndependentSeriesAndPeriods()
    {
        var adapter = new ModernMetricsAdapter();
        foreach (string session in new[] { "a", "b" })
            adapter.Parse("BeginInstrumentReporting", 3, 0, Instrument(session));

        Start(adapter, "a", 1000, 1000);
        Start(adapter, "b", 2000, 2000);
        var a = Publish(adapter, "a", 40, 5);
        var b = Publish(adapter, "b", 300, 80);
        adapter.Parse("Collection/Stop", 0, 1001, Instrument("a"));
        Start(adapter, "a", 2000, 1000);
        var next = Publish(adapter, "a", 49, 9);
        var points = b.Concat(next).Concat(a).ToArray();

        Assert.NotEqual(a[0].Series, b[0].Series);
        Assert.Equal(a[0].Series, next[0].Series);
        var ambiguous = CounterAnalyzer.Analyze(points, "requests", 0, 2000, kind: "interval_increment");
        Assert.Equal(Availability.Invalid, ambiguous.Status);
        Assert.Contains("ambiguous_counter_series_or_semantics", ambiguous.Warnings);
        foreach (var (series, expected) in new[] { (a[0].Series, 14), (b[0].Series, 80) })
        {
            var window = CounterAnalyzer.Analyze(points, "requests", 0, 2000, kind: "interval_increment", series: series);
            Assert.Equal(Availability.Available, window.Status);
            Assert.Equal(expected, window.Value);
            Assert.Equal(2000, window.CoveredMilliseconds);
        }
    }

    [Theory, Case("UT-MET-SESSION-LIFETIME", "FR-025", "M1", "Unit")]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void PublicationRequiresMetadataAndAnOpenCollectionForItsOwnSession(bool register, bool start, bool stop)
    {
        var adapter = new ModernMetricsAdapter();
        adapter.Parse("BeginInstrumentReporting", 3, 0, Instrument("other"));
        Start(adapter, "other", 1000, 1000);
        if (register) adapter.Parse("BeginInstrumentReporting", 3, 0, Instrument("test"));
        if (start) Start(adapter, "test", 1000, 1000);
        if (stop) adapter.Parse("Collection/Stop", 0, 1001, Instrument("test"));

        Assert.Equal("not_collected", Assert.Throws<LabException>(() => Publish(adapter, "test", 5, 1)).Code);
        Assert.Equal(2, Publish(adapter, "other", 6, 2).Count);
    }

    [Theory, Case("UT-MET-INSTRUMENT-IDENTITY", "FR-025,FR-032", "M1", "Unit")]
    [InlineData("meterName")]
    [InlineData("meterVersion")]
    [InlineData("instrumentName")]
    [InlineData("unit")]
    public void MismatchedPublicationCannotBorrowInstrumentMetadata(string field)
    {
        var adapter = new ModernMetricsAdapter();
        var payload = Instrument("session");
        adapter.Parse("BeginInstrumentReporting", 3, 0, payload);
        Start(adapter, "session", 1000, 1000);
        payload[field] = "different";
        payload["value"] = 4;
        payload["rate"] = 1;
        var error = Assert.Throws<LabException>(() => adapter.Parse("CounterRateValuePublished", 2, 1001, payload));
        Assert.Equal("invalid_counter_payload", error.Code);
    }

    [Theory, Case("UT-MET-MODERN-DELTA", "FR-025", "M1", "Unit")]
    [InlineData("", false)]
    [InlineData("-2", true)]
    public void AbsentOrNegativeIncrementStillRetainsTheObservedMonotonicTotal(string rate, bool reset)
    {
        var adapter = new ModernMetricsAdapter();
        var payload = Instrument("session");
        adapter.Parse("BeginInstrumentReporting", 3, 0, payload);
        Start(adapter, "session", 1000, 1000);
        payload["value"] = 40;
        payload["rate"] = rate;

        var total = Assert.Single(adapter.Parse("CounterRateValuePublished", 2, 1001, payload));
        Assert.Equal("cumulative_counter", total.Kind);
        Assert.Equal(40, total.Value);
        Assert.Equal(reset, adapter.Warnings.Contains("modern_counter_reset_or_negative_delta"));
    }

    [Theory, Case("UT-MET-GAUGE-SAMPLES", "FR-025", "M1", "Unit")]
    [InlineData("GaugeValuePublished", "lastValue", "ObservableGauge")]
    [InlineData("UpDownCounterRateValuePublished", "value", "UpDownCounter")]
    public void SignedGaugeSamplesUseTheHalfOpenWindow(string eventName, string field, string instrumentType)
    {
        var adapter = new ModernMetricsAdapter();
        var payload = Instrument("session");
        payload["instrumentType"] = instrumentType;
        adapter.Parse("BeginInstrumentReporting", 3, 0, payload);
        var samples = new List<CounterPoint>();
        foreach (var (end, value) in new[] { (1000, -8), (2000, 2), (3000, 100) })
        {
            Start(adapter, "session", end, 1000);
            payload[field] = value;
            samples.Add(Assert.Single(adapter.Parse(eventName, 2, end + 1, payload)));
            adapter.Parse("Collection/Stop", 0, end + 2, payload);
        }
        var window = CounterAnalyzer.Analyze(samples, "requests", 1000, 3000);
        Assert.Equal(Availability.Partial, window.Status);
        Assert.Equal(-3, window.Value);
        Assert.Equal(0, window.CoveredMilliseconds);
        Assert.Contains("instantaneous_samples_do_not_establish_time_weighted_mean", window.Warnings);
    }

    [Theory, Case("UT-MET-EVENTCOUNTER-WINDOW", "FR-025", "M1", "Unit")]
    [InlineData("Increment", 15)]
    [InlineData("Mean", 9)]
    public void EventCountersUseTheReportedIntervalWhenAggregating(string field, double expected)
    {
        var payload = new Dictionary<string, object> { ["Name"] = "queue", ["DisplayUnits"] = "items" };
        payload["IntervalSec"] = "0.5";
        payload[field] = "3";
        var first = EventCounterAdapter.Parse(payload, 500);
        payload["IntervalSec"] = "1";
        payload[field] = "12";
        var second = EventCounterAdapter.Parse(payload, 1500);

        var window = CounterAnalyzer.Analyze([second, first], "queue", 0, 1500);
        Assert.Equal(Availability.Available, window.Status);
        Assert.Equal(expected, window.Value);
        Assert.Equal(1500, window.CoveredMilliseconds);
        Assert.Equal("items", window.Unit);
    }
}
