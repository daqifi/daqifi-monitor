using System.Globalization;
using Daqifi.Monitor.Boards;

namespace Daqifi.Monitor;

/// <summary>
/// The proof that a stream is the recording of the monitor, from what the board and the clock of the computer tell.
/// It only calculates: it asks no board and changes nothing.
/// </summary>
internal static class StreamProof
{
    /// <summary>
    /// How much the clocks of the board and of the computer may differ. Up to 1,000 Hz, the timer of the board adds less
    /// than 0.0001: it counts at 10.5 MHz.
    /// </summary>
    private const double ClockError = 0.0005;

    /// <summary>How late the answer with the samples of a stream may come. The greeting over USB can take some seconds.</summary>
    private static readonly TimeSpan _slack = TimeSpan.FromSeconds(10);

    /// <summary>A clock that Linux calls synchronized is off by less than this.</summary>
    private static readonly TimeSpan _syncedWithin = TimeSpan.FromSeconds(16);

    /// <summary>
    /// Whether a stream is the recording that the monitor started last. The board does not tell the name
    /// of its file during a stream. So the board has to be the same one, the stream has to go where ours went, the mark and
    /// the rate of our start have to be on the board. Then either the stream began at the same place on the counter of the board,
    /// or it has more samples than a stream could have that began after the monitor last saw ours. In all other cases the owner decides.
    /// </summary>
    /// <param name="current">The recording that the monitor started last.</param>
    /// <param name="facts">What the same board tells about its stream.</param>
    /// <param name="now">The time after the board told it.</param>
    internal static Verdict Judge(StartedFile current, StreamFacts facts, Moment now)
    {
        if (current.Mark is null || facts is not { Mark: { } mark, RateHz: { } rate, Interface: { } target, Counters: { } counters })
        {
            return Unproven(
                current.Mark is null ? "a later stream has replaced it"
                : $"the board did not tell {(facts.Interface is null ? "where it streams" : facts.Mark is null ? "the largest file" : facts.RateHz is null ? "the rate" : "the counters")}. {facts.Refusal}");
        }

        // When the board loses its card, it goes on over USB, to nobody. Then this same stream has written to the card.
        var isAround = target == StreamTarget.Usb && current.Interface == StreamTarget.Card && counters is not { WrittenBytes: <= 0, WriteErrors: <= 0 };
        // The samples that came here can be one more than the board counts.
        if (mark != current.Mark || rate != current.RateHz || (target != current.Interface && !isAround) || counters.Samples + 1 < current.SeenSamples)
        {
            return Replaced(string.Create(
                CultureInfo.InvariantCulture,
                $"mark {mark} for {current.Mark}, rate {rate} for {current.RateHz}, target {target} for {current.Interface}, {counters.Samples} samples after {current.SeenSamples}"));
        }

        if (current is not { SeenSamples: { } seen, Seen: { } seenAt })
        {
            return Unproven("its samples were not seen after the start");
        }

        // A program that sets no largest file leaves our mark there. So the stream has to have begun where ours did, or it must
        // have more samples than one that began after the last look. Lost samples don't count here: the board can count one in two places.
        var clock = SameStart(current, facts.Clock, seenAt, now);
        if (now.Since(seenAt) is var (least, most))
        {
            var numbers = string.Create(
                CultureInfo.InvariantCulture,
                $"{counters.Samples} samples and {counters.LostSamples} lost, after {seen} samples {least.TotalSeconds:0.0} to {most.TotalSeconds:0.0} seconds before");
            double Samples(TimeSpan time) => time.TotalSeconds * current.RateHz;
            var error = Samples(most) * ClockError;
            var slack = Samples(_slack) + error;
            var isAhead = counters.Samples - seen - Samples(most) > slack;
            var isBehind = counters.Samples + counters.LostSamples - seen - Samples(least) < -slack;
            if (isAhead || isBehind)
            {
                return Replaced(numbers);
            }

            if (clock is null && counters.Samples <= MostSamples(most, current.RateHz))
            {
                return Unproven(numbers);
            }
        }
        else if (clock is null)
        {
            // After a restart of the computer, only its clock tells how long that took. A wrong one can be right at a later look.
            return Unproven(!current.GoesOnAfterRestart
                ? "the computer restarted, and the owner has not allowed to go on alone then"
                : "the computer restarted, and the starting stamp does not prove it together with a clock that follows a time server");
        }

        return new(Doubt: null, IsReplaced: false, clock ?? facts.Clock);

        static Verdict Unproven(string reason) => new(reason, IsReplaced: false, Clock: null);

        static Verdict Replaced(string reason) => new(reason, IsReplaced: true, Clock: null);
    }

    /// <summary>
    /// Whether the counters that the board has after a stream are those of <paramref name="file"/>. A stream of another program
    /// can begin and end between two looks and leave our mark there. So there have to be more samples than it could have.
    /// </summary>
    internal static bool CountsAreOf(StartedFile file, StreamFacts facts, Moment now) =>
        file is { Mark: { } mark, SeenSamples: { } seen, Seen: { } seenAt }
        && facts.Mark == mark && facts.RateHz == file.RateHz && facts.Counters is { } counters && counters.Samples + 1 >= seen
        && now.Since(seenAt) is var (_, most) && counters.Samples > MostSamples(most, file.RateHz);

    /// <summary>
    /// The place of a stream on the counter of the board, if it began where ours did. The counter begins again after about 102 s,
    /// so a stream that began exactly so much later looks the same. It lasts that much less, and the time since the last look shows this.
    /// After a restart that time is from the clock of the computer, which could be wrong by just a turn. So it counts only when the owner allowed it, and when it
    /// followed a time server at both looks. Then that time is off by 32 s at most.
    /// </summary>
    private static StreamClock? SameStart(StartedFile file, StreamClock? stream, Moment seenAt, Moment now)
    {
        if (file.Clock is not { } earlier || stream?.After(earlier) is not { } clock)
        {
            return null;
        }

        var clocks = TimeSpan.Zero;
        if (now.Since(seenAt)?.Most is not { } passed)
        {
            clocks = 2 * _syncedWithin;
            if (!file.GoesOnAfterRestart || !now.IsSynced || !seenAt.IsSynced)
            {
                return null;
            }

            passed = now.At - seenAt.At;
        }

        // All errors can come together and make the other stream look right. So they count twice: in what we accept, and in what it shows.
        var error = _slack + (passed * ClockError);
        var canBeOff = (2 * error) + clocks + TimeSpan.FromSeconds(StreamClock.MostSeconds);
        return passed >= TimeSpan.Zero && canBeOff < clock.Turn && (clock.Since(earlier) - passed).Duration() <= error ? clock : null;
    }

    /// <summary>What a stream can have at most that began after the last look at ours.</summary>
    private static double MostSamples(TimeSpan time, int rate) => (time.TotalSeconds * rate * (1 + ClockError)) + 1;

    /// <param name="Doubt">Why nothing proves that the stream is ours, for the log. Null: it is ours.</param>
    /// <param name="IsReplaced">Whether it is certainly another stream, so that ours has ended.</param>
    /// <param name="Clock">Where the stream that is ours began on the counter of the board.</param>
    internal readonly record struct Verdict(string? Doubt, bool IsReplaced, StreamClock? Clock);
}
