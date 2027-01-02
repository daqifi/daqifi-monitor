using Daqifi.Core.Communication.Messages;
using Daqifi.Monitor.Boards;
using Google.Protobuf;

namespace Daqifi.Monitor.Recordings;

/// <summary>The last sample of a recording that comes straight here, in the raw numbers of the board.</summary>
public sealed record LastSample(DateTimeOffset At, IReadOnlyList<int> Analog, ReadOnlyMemory<byte> Digital);

/// <summary>
/// A recording that the board sends here while it measures, for a card that can't take it. The file has the same
/// form as one from the card. It keeps the connection for as long as it runs.
/// </summary>
public sealed class LiveRecording
{
    /// <summary>The <see cref="Fault"/> when it ended because of the disk.</summary>
    public const string NotSaved = "The computer could not save all samples. Is its disk full?";

    private const int MaxFrame = 4096;

    /// <summary>One sample a second is the slowest rate, so this is no pause between two samples.</summary>
    private static readonly TimeSpan _silence = TimeSpan.FromSeconds(30);

    private readonly BoardSession _session;
    private readonly FileStream _file;
    private readonly CancellationTokenSource _end = new();
    private readonly Task _reading;
    private volatile string? _fault, _diskError;
    private readonly Func<Moment> _now;
    private readonly Action<FileStream> _toDisk;
    private readonly Action<DateTimeOffset, TimeSpan, IReadOnlyList<int>> _onSample;
    private readonly uint _ticksPerSecond;
    private uint _lastStamp;
    private long _ticks;
    private readonly Moment _started;
    private TimeSpan _clockShift;
    private long _rows = 1;
    private volatile Moment _lastRow;
    private volatile LastSample _last;

    private LiveRecording(BoardSession session, FileStream file, DaqifiOutMessage first, uint ticksPerSecond, Func<Moment> now, Action<FileStream> toDisk, Action<DateTimeOffset, TimeSpan, IReadOnlyList<int>> onSample)
    {
        (_session, _file, _now, _lastRow) = (session, file, now, now());
        (_toDisk, _onSample, _ticksPerSecond, _lastStamp) = (toDisk, onSample, ticksPerSecond, first.MsgTimeStamp);
        _last = SampleOf(first);
        FirstRow = _last.At;
        _started = _lastRow;
        _reading = Task.Run(ReadAsync);
    }

    public long Rows => Interlocked.Read(ref _rows);

    /// <summary>When the last sample came. No other stream of the board can have begun before that.</summary>
    public Moment LastRow => _lastRow;

    /// <summary>When the first sample came.</summary>
    public DateTimeOffset FirstRow { get; }

    public LastSample Last => _last;

    public bool HasEnded => _reading.IsCompleted;

    /// <summary>Is over when the last sample is in the file, after a stop or by itself.</summary>
    public Task Ended => _reading;

    /// <summary>Why it ended by itself, or null.</summary>
    public string? Fault => _fault;

    /// <summary>What this computer said when it could not save a sample, for the log. It can have a path in it. Null: it saved all.</summary>
    public string? DiskError => _diskError;

    /// <summary>Whether the board itself has said that it streams no more. Only then may the owner hear that it stopped.</summary>
    public bool IsBoardStopped { get; set; }

    /// <summary>How long the last samples may take to arrive after the stop.</summary>
    public TimeSpan LastWait { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Starts the stream. The session belongs to the recording then.</summary>
    /// <param name="onSample">Gets each sample after the first one, with its time by the count of the board. That follows the clock of the computer when it is set.
    /// The second time is the one since the first sample, and no clock changes it.</param>
    public static async Task<LiveRecording> StartAsync(
        BoardSession session, bool isUsb, RecordingRequest request, BoardStatus board, string path, TimeSpan lastWait, TimeSpan busyWait, Func<Moment> now,
        Func<string, FileStream> create, Action<FileStream> toDisk, Action<DateTimeOffset, TimeSpan, IReadOnlyList<int>> onSample, CancellationToken ct)
    {
        FileStream? file = null;
        try
        {
            await new Board(session) { BusyRetryDelay = busyWait }.StartStreamAsync(request, isUsb, ct);

            // The board begins with samples or with an error. The first byte of a sample is its length.
            var (first, sample) = await ReadFrameAsync(session, ct);
            file = create(path);
            HeaderOf(request, board).WriteDelimitedTo(file);
            await file.WriteAsync(first, ct);
            await file.FlushAsync(ct);
            return new LiveRecording(session, file, sample, board.Configuration.TimestampFrequencyHz, now, toDisk, onSample) { LastWait = lastWait };
        }
        catch
        {
            if (file is not null)
            {
                await file.DisposeAsync();
                File.Delete(path);
            }

            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>Ends the stream, and keeps what still comes.</summary>
    public async Task StopAsync()
    {
        try
        {
            if (!HasEnded)
            {
                _end.CancelAfter(LastWait);
                await _session.SendAsync("SYST:STR:STOP", CancellationToken.None);
            }
        }
        catch (BoardUnreachableException)
        {
            // Then the board ends the stream by itself.
        }

        try
        {
            await _reading;
        }
        finally
        {
            // The board takes one connection only, so one that is left open keeps everybody out.
            await _session.DisposeAsync();
            _end.Dispose();
        }
    }

    private async Task ReadAsync()
    {
        try
        {
            var flushedAt = Environment.TickCount64;
            while (true)
            {
                var (frame, sample) = await ReadFrameAsync(_session, _end.Token);
                if (!await SaveAsync(() => _file.WriteAsync(frame).AsTask()))
                {
                    return;
                }

                Interlocked.Increment(ref _rows);
                _lastRow = _now();
                _last = SampleOf(sample);
                var (at, sinceFirst) = TimeOf(sample);
                _onSample(at, sinceFirst, sample.AnalogInData);

                // So that a stop of the computer loses seconds, not hours.
                if (Environment.TickCount64 - flushedAt > 5000)
                {
                    if (!await SaveAsync(() => _file.FlushAsync()))
                    {
                        return;
                    }

                    flushedAt = Environment.TickCount64;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The stop.
        }
        catch (BoardRefusedException e)
        {
            _fault = _end.IsCancellationRequested ? null : $"The board sent an error between two samples: {e.Error}";
        }
        catch (Exception e) when (e is BoardUnreachableException or IOException or UnauthorizedAccessException)
        {
            // The connection also ends when the board closes it right after a stop.
            _fault = _end.IsCancellationRequested ? null : e.Message;
        }
        finally
        {
            await SaveAsync(() =>
            {
                _toDisk(_file);
                return Task.CompletedTask;
            });

            // Also after a failure before. What the file has can be read and moved only when it is closed.
            await SaveAsync(() => _file.DisposeAsync().AsTask());
        }
    }

    /// <summary>A step with the file. False: the disk failed, and what did not fit is lost, also after a stop.</summary>
    private async Task<bool> SaveAsync(Func<Task> save)
    {
        try
        {
            await save();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _diskError ??= e.Message;
            _fault ??= NotSaved;
            return false;
        }
    }

    /// <summary>One sample with its length in front, as it is in a file of the card.</summary>
    private static async Task<(byte[] Frame, DaqifiOutMessage Sample)> ReadFrameAsync(BoardSession session, CancellationToken ct)
    {
        while (true)
        {
            var low = await session.ReadByteAsync(_silence, ct);
            var high = low >= 0x80 ? await session.ReadByteAsync(_silence, ct) : (byte)0;
            var length = (low & 0x7F) | (high << 7);
            if (length is 0 or > MaxFrame || high >= 0x80)
            {
                throw new BoardUnreachableException("The board sent something that is not a sample.");
            }

            var prefix = low >= 0x80 ? 2 : 1;
            var frame = new byte[prefix + length];
            frame[0] = low;
            if (prefix == 2)
            {
                frame[1] = high;
            }

            var done = prefix;
            if (low == '*')
            {
                // It can also be "**ERROR: ...". A sample begins with its time, never with another '*'.
                frame[done] = await session.ReadByteAsync(_silence, ct);
                if (frame[done++] == '*')
                {
                    var text = await session.ReadLineAsync(_silence, ct);
                    throw text.StartsWith("ERROR:", StringComparison.Ordinal)
                        ? new BoardRefusedException("the start of the recording", text["ERROR:".Length..].Trim())
                        : new BoardUnreachableException("The board sent something that is not a sample.");
                }
            }

            while (done < frame.Length)
            {
                var part = await session.ReadSomeAsync(frame.Length - done, _silence, ct);
                part.CopyTo(frame.AsMemory(done));
                done += part.Length;
            }

            DaqifiOutMessage message;
            try
            {
                message = DaqifiOutMessage.Parser.ParseFrom(frame, prefix, length);
            }
            catch (InvalidProtocolBufferException e)
            {
                throw new BoardUnreachableException("The board sent something that is not a sample.", e);
            }

            // The board can also send its state in between.
            if (message.MsgTimeStamp != 0 && (message.AnalogInData.Count > 0 || message.AnalogInDataFloat.Count > 0 || message.DigitalData.Length > 0))
            {
                return (frame, message);
            }
        }
    }

    /// <summary>Not the time at which it came: after a pause of the network, many samples come at once. The count of the board starts again after about 102 s.</summary>
    private (DateTimeOffset At, TimeSpan SinceFirst) TimeOf(DaqifiOutMessage sample)
    {
        _ticks += unchecked(sample.MsgTimeStamp - _lastStamp);
        _lastStamp = sample.MsgTimeStamp;
        if (_ticksPerSecond == 0)
        {
            return (_lastRow.At, _lastRow.At - FirstRow);
        }

        // The clock of the computer can be set during a long file, by days after a power cut. The time since the computer
        // started does not jump, so the difference tells it, also when the samples come late.
        if (_lastRow is { Run: { } run, At: var now } && _started.Run is { } first && run.Start == first.Start)
        {
            var shift = now - _started.At - (run.Passed - first.Passed);
            if ((shift - _clockShift).Duration() > MonitorEngine.SmallCorrection)
            {
                _clockShift = shift;
            }
        }

        var sinceFirst = TimeSpan.FromSeconds((double)_ticks / _ticksPerSecond);
        return (FirstRow + _clockShift + sinceFirst, sinceFirst);
    }

    private LastSample SampleOf(DaqifiOutMessage message) => new(_lastRow.At, message.AnalogInData, message.DigitalData.Memory);

    /// <summary>What the board writes at the start of a file on its card. Without the serial number.</summary>
    private static DaqifiOutMessage HeaderOf(RecordingRequest request, BoardStatus board)
    {
        var mask = request.Channels.Aggregate(0, (sum, channel) => sum | (1 << channel));
        var c = board.Configuration;
        return new DaqifiOutMessage
        {
            TimestampFreq = c.TimestampFrequencyHz,
            AnalogInPortNum = (uint)c.AnalogPortCount,
            DigitalPortNum = (uint)c.DigitalPortCount,
            AnalogInRes = c.FullScaleCount,
            AnalogInPortEnabled = ByteString.CopyFrom((byte)mask, (byte)(mask >> 8)),
            DevicePn = board.Model,
            DeviceFwRev = board.Firmware,
        };
    }
}
