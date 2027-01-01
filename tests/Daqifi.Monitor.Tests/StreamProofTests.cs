using Daqifi.Monitor.Boards;
using Xunit;

namespace Daqifi.Monitor.Tests;

/// <summary>
/// Each rule of the proof on its own. In the tests with a board, a second rule often notices the same stream, so a rule that is
/// gone would not show there. And a wrong answer here can end the recording of another program.
/// </summary>
public sealed class StreamProofTests
{
    private const int Rate = 100;
    private const long Mark = 900_000_000;
    private const long Seen = 360_000;
    private static readonly DateTimeOffset _seenAt = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A recording that ran for an hour when the monitor last saw it.</summary>
    private static readonly StartedFile _file = new("log_20261231_110000.bin", _seenAt.AddHours(-1), null)
    {
        RateHz = Rate, Mark = Mark, Interface = StreamTarget.Card, SeenSamples = Seen, Seen = At(0),
    };

    public static TheoryData<string, int, long, int, long, long, long, bool> Streams => new()
    {
        // What differs, seconds later, mark, target, samples, lost samples, written bytes, is it ours?
        { "nothing", 60, Mark, StreamTarget.Card, Seen + 6000, 0, 5_000_000, true },
        { "another mark", 60, Mark + 1, StreamTarget.Card, Seen + 6000, 0, 5_000_000, false },
        { "to WiFi", 60, Mark, StreamTarget.Wifi, Seen + 6000, 0, 5_000_000, false },
        { "to USB after the card", 60, Mark, StreamTarget.Usb, Seen + 6000, 0, 5_000_000, true },
        { "to USB and never to the card", 60, Mark, StreamTarget.Usb, Seen + 6000, 0, 0, false },
        { "one sample less", 1, Mark, StreamTarget.Card, Seen - 1, 0, 5_000_000, true },
        { "two samples less", 1, Mark, StreamTarget.Card, Seen - 2, 0, 5_000_000, false },
        { "11 seconds too many", 60, Mark, StreamTarget.Card, Seen + 7100, 0, 5_000_000, false },
        { "11 seconds too few", 60, Mark, StreamTarget.Card, Seen + 4900, 0, 5_000_000, false },
        { "11 seconds lost", 60, Mark, StreamTarget.Card, Seen + 4900, 1100, 5_000_000, true },
    };

    [Theory(DisplayName = "INV-099, INV-070: Each sign of another stream is enough to leave it alone")]
    [MemberData(nameof(Streams))]
    public void Each_sign_of_another_stream_is_enough(
        string what, int seconds, long mark, int target, long samples, long lost, long written, bool isOurs)
    {
        var facts = new StreamFacts("1234", target, mark, Rate, new StreamCounters(samples, lost, written, written, 0, 0));

        var verdict = StreamProof.Judge(_file, facts, At(seconds));

        Assert.True(isOurs == verdict.Doubt is null, $"{what}: {verdict.Doubt ?? "ours"}");
        Assert.Equal(!isOurs, verdict.IsReplaced);
    }

    [Theory(DisplayName = "INV-099: The counters after a stream are ours only with our mark, our rate and no fewer samples")]
    [InlineData(Mark, Rate, Seen + 50, true)]
    [InlineData(Mark + 1, Rate, Seen + 50, false)]
    [InlineData(Mark, Rate + 1, Seen + 50, false)]
    [InlineData(Mark, Rate, Seen - 2, false)]
    public void The_counters_after_a_stream_are_ours_only_with_our_signs(long mark, int rate, long samples, bool areOurs)
    {
        var facts = new StreamFacts("1234", null, mark, rate, new StreamCounters(samples, 0, 0, 0, 0, 0));

        Assert.Equal(areOurs, StreamProof.CountsAreOf(_file, facts, At(60)));
    }

    [Theory(DisplayName = "INV-099, INV-124: After a restart of the computer, a clock that went back proves nothing")]
    [InlineData(5, true)]
    [InlineData(-5, false)]
    public void After_a_restart_a_clock_that_went_back_proves_nothing(int seconds, bool isOurs)
    {
        var clock = new StreamClock(Stamp: 1000, First: Seen, Last: Seen, PerSample: 420_000, Hz: 42_000_000);
        var file = _file with { Clock = clock, GoesOnAfterRestart = true };
        var facts = new StreamFacts("1234", StreamTarget.Card, Mark, Rate, new StreamCounters(Seen, 0, 5_000_000, 5_000_000, 0, 0)) { Clock = clock };
        var now = new Moment(_seenAt.AddSeconds(seconds), new RunTime("second", TimeSpan.FromMinutes(1)), IsSynced: true);

        Assert.Equal(isOurs, StreamProof.Judge(file, facts, now).Doubt is null);
    }

    private static Moment At(int seconds) =>
        new(_seenAt.AddSeconds(seconds), new RunTime("first", TimeSpan.FromHours(2) + TimeSpan.FromSeconds(seconds)), IsSynced: true);
}
