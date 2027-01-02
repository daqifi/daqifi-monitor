using System.Globalization;
using System.Reflection;
using Daqifi.Monitor.Alarms;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;

namespace Daqifi.Monitor.Recordings;

/// <summary>A recording on paper: what was measured, with what, if something is missing, and how to prove that a file is the same one.</summary>
public sealed class RecordingReport
{
    private const double Left = 48, Right = 564, Top = 48, Bottom = 738;
    private const double Width = Right - Left;

    /// <summary>So many alarms have their own line: the first ones. The report counts the others.</summary>
    private const int ListedAlarms = 100;

    /// <summary>A limit that somebody changes all the time must not make a book.</summary>
    private const int ListedLimits = 50;
    private const string Family = "Noto Sans";

    private static readonly XFont _text, _bold, _small, _title, _head;
    private static readonly XBrush _ink = Brush(0x1f2328), _quiet = Brush(0x59636e), _alert = Brush(0xb42318), _series = Brush(0x0a7cb0), _gap = Brush(0xe58a80);
    private static readonly XPen _line = new(Color(0xd1d9e0), 0.6);

    private readonly PdfDocument _document = new();
    private readonly RecordingSummary _recording;
    private readonly TimeZoneInfo _zone;
    private readonly ReportAlarms? _alarms;
    private readonly List<XGraphics> _pages = [];
    private double _y;

    static RecordingReport()
    {
        GlobalFontSettings.FontResolver = new EmbeddedFonts();
        (_text, _small) = (new XFont(Family, 9), new XFont(Family, 7.5));
        (_bold, _head, _title) = (new XFont(Family, 9, XFontStyleEx.Bold), new XFont(Family, 11.5, XFontStyleEx.Bold), new XFont(Family, 18, XFontStyleEx.Bold));
    }

    private RecordingReport(RecordingSummary recording, TimeZoneInfo zone, ReportAlarms? alarms) => (_recording, _zone, _alarms) = (recording, zone, alarms);

    private XGraphics Page => _pages[^1];

    /// <param name="zone">That of the computer. Each time has its distance from UTC, so a reader elsewhere can't take it wrongly.</param>
    /// <param name="alarms">Null: this computer does not have the list, for example a server before the monitor has sent it.</param>
    public static byte[] Write(RecordingSummary recording, TimeZoneInfo zone, DateTimeOffset now, ReportAlarms? alarms)
    {
        var report = new RecordingReport(recording, zone, alarms);
        report.Compose(now);
        using var stream = new MemoryStream();
        report._document.Save(stream, closeStream: false);
        return stream.ToArray();
    }

    private void Compose(DateTimeOffset now)
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version!.ToString(3);
        var infos = _recording.Files.Select(f => f.Info).ToList();
        var title = infos.Select(i => i.Label).Distinct().ToList() is [{ Length: > 0 } label] ? label : infos is [var one] ? one.Name : "All recordings";
        _document.Info.Title = $"Recording report: {title}";
        _document.Info.Creator = $"DAQiFi Monitor {version}";
        NewPage();
        Write("Recording report", _small, _quiet);
        Write(title, _title, _ink);
        _y += 6;
        ComposeFacts();
        ComposeSensors();
        ComposeCharts();
        ComposeAlarms();
        ComposeGaps();
        ComposeFiles();
        ComposeReview();
        Number($"Made on {At(now)} by DAQiFi Monitor {version}");
    }

    private void ComposeFacts()
    {
        var infos = _recording.Files.Select(f => f.Info).ToList();
        if (_recording.Scope is { From: not null } or { To: not null })
        {
            Fact("Chosen time", $"{(_recording.Scope.From is { } since ? At(since) : "The first recording")} to {(_recording.Scope.To is { } until ? At(until) : "the last one")}");
        }

        Fact("From", _recording.From is { } from ? At(from) : "No sample");
        Fact("To", _recording is { To: { } to, From: { } start } ? $"{At(to)}  ({Length(to - start)})" : "No sample");
        Fact("Rate", Join(infos.Select(i => i.RateHz is { } rate ? Text($"{rate} per second") : "not known")));
        Fact("Samples", Text($"{_recording.Rows:N0}, in {_recording.Files.Count:N0} {(_recording.Files.Count == 1 ? "file" : "files")}"));
        Fact("Board", Join(infos.Select(i => i.Board is { } board ? $"{board.Model}, serial number {board.Serial}, firmware {board.Firmware}" : "not kept with this recording")));
        var incomplete = _recording.Files.Count(f => !f.IsComplete);
        Fact("Completeness", incomplete > 0 ? Text($"{incomplete:N0} of {_recording.Files.Count:N0} files: something is missing or not known. See “Files” at the end.")
            : _recording.Missing > 0 ? "Samples are missing. See “Time without samples”." : "No sample of a recording is missing.", incomplete > 0 || _recording.Missing > 0 ? _alert : _ink);
        if (_recording.GapCount > 0)
        {
            Fact("Without samples", Text($"{Length(_recording.GapTime)} in {_recording.GapCount:N0} {(_recording.GapCount == 1 ? "place" : "places")}"));
        }

        var changed = _recording.Files.Count(f => f.Problem is not null);
        Fact("Files", changed == 0 ? "Unchanged since they came to the monitor" : Text($"{changed:N0} changed or not readable. See “Files” at the end."), changed == 0 ? _ink : _alert);
        if (_recording.HasDigital)
        {
            Fact("Digital inputs", "Recorded, and not part of this report. The CSV table has them.");
        }
    }

    private void ComposeSensors()
    {
        Head("Inputs");
        Table([("Input", 38), ("Name", 110), ("Unit", 36), ("Lowest", 72), ("Highest", 72), ("Mean", 58), ("Setup", 130)],
            _recording.Channels.Select(c => new[]
            {
                Text($"AI{c.Input}"), c.Name, c.Unit, Value(c.Lowest), Value(c.Highest), Value(c.Mean), SetupOf(c),
            }));
    }

    private static string SetupOf(SummaryChannel channel)
    {
        var setup = channel.Sensor?.Text ?? "Voltage at the input";
        if (channel.Sensor is { CalibratedOn: null })
        {
            setup += ", no calibration date given";
        }

        return channel.WithoutValue == 0 ? setup : setup + Text($". {channel.WithoutValue:N0} samples gave no value, for example because a wire was open.");
    }

    private void ComposeCharts()
    {
        if (_recording.From is not { } from || _recording.To is not { } to || _recording.Channels.All(c => c.Count == 0))
        {
            return;
        }

        Head("Values over time", room: 190);
        Write("Each picture shows the lowest and the highest value of each moment, so a short peak is not lost.", _small, _quiet);
        foreach (var channel in _recording.Channels.Where(c => c.Count > 0))
        {
            Need(150);
            _y += 6;
            Write($"{channel.Name} ({channel.Unit})", _bold, _ink);
            Write($"Lowest {Value(channel.Lowest)} {channel.Unit} at {At(channel.LowestAt)}, highest {Value(channel.Highest)} {channel.Unit} at {At(channel.HighestAt)}", _small, _quiet);
            Chart(channel, from, to);
        }
    }

    private void Chart(SummaryChannel channel, DateTimeOffset from, DateTimeOffset to)
    {
        const double axis = 44, height = 84;
        var (x0, x1, y0) = (Left + axis, Right, _y + 4);
        var (low, high) = (channel.Lowest!.Value, channel.Highest!.Value);
        var step = Nice((high - low) / 3, high);
        (low, high) = (Math.Floor(low / step) * step, Math.Ceiling(high / step) * step);
        if (high <= low)
        {
            high = low + step;
        }

        double Y(double value) => y0 + height - ((value - low) / (high - low) * height);
        var length = Math.Max((to - from).TotalSeconds, 1e-6);
        double X(double seconds) => x0 + (Math.Clamp(seconds / length, 0, 1) * (x1 - x0));
        foreach (var gap in _recording.Gaps)
        {
            var start = X((gap.From - from).TotalSeconds);
            Page.DrawRectangle(_gap, start, y0, Math.Max(X((gap.To - from).TotalSeconds) - start, 1.6), height);
        }

        for (var i = 0; low + (i * step) <= high + (step / 2); i++)
        {
            var value = low + (i * step);
            Page.DrawLine(_line, x0, Y(value), x1, Y(value));
            Page.DrawString(Tick(value, step), _small, _quiet, new XRect(Left, Y(value) - 6, axis - 5, 12), XStringFormats.CenterRight);
        }

        // A line through the middle of each moment would hide a peak, so the whole band between lowest and highest is filled.
        var slot = _recording.PictureLength.TotalSeconds / RecordingSummary.Slots;
        for (var i = 0; i < RecordingSummary.Slots; i++)
        {
            if (channel.Low[i] is not { } l || channel.High[i] is not { } h)
            {
                continue;
            }

            // The band reaches to that of the next moment, so that a steep change is one line.
            if (i + 1 < RecordingSummary.Slots && channel.Low[i + 1] is { } nextLow && channel.High[i + 1] is { } nextHigh)
            {
                (l, h) = (Math.Min(l, nextHigh), Math.Max(h, nextLow));
            }

            var (left, right) = (X(i * slot), X((i + 1) * slot));
            Page.DrawRectangle(_series, left, Y(h) - 0.5, Math.Max(right - left, 0.4) + 0.1, Y(l) - Y(h) + 1);
        }

        foreach (var at in Ticks(from, to))
        {
            var words = at.ToString(at.TimeOfDay == TimeSpan.Zero && to - from > TimeSpan.FromHours(12) ? "MM-dd" : to - from < TimeSpan.FromMinutes(5) ? "HH:mm:ss" : "HH:mm", CultureInfo.InvariantCulture);
            var x = X((at - from).TotalSeconds);
            Page.DrawLine(_line, x, y0 + height, x, y0 + height + 3);
            Page.DrawString(words, _small, _quiet, new XPoint(Math.Clamp(x, x0 + 10, x1 - 12), y0 + height + 4), XStringFormats.TopCenter);
        }

        _y = y0 + height + 18;
    }

    /// <summary>Round times of the clock on the wall, at most seven.</summary>
    private IEnumerable<DateTimeOffset> Ticks(DateTimeOffset from, DateTimeOffset to)
    {
        int[] steps = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200];
        var length = (to - from).TotalSeconds;
        var days = Math.Max(1, Math.Ceiling(length / 86400 / 7));
        var step = TimeSpan.FromSeconds(steps.Cast<int?>().FirstOrDefault(s => length / s <= 7) ?? days * 86400);

        // From midnight by the clock on the wall. After a change to summer time, the steps go on evenly.
        var local = TimeZoneInfo.ConvertTime(from, _zone);
        var at = new DateTimeOffset(local.Date, local.Offset);
        for (at += step * Math.Ceiling((local - at) / step); at <= to; at += step)
        {
            yield return TimeZoneInfo.ConvertTime(at, _zone);
        }
    }

    /// <summary>Never says that all values were good: nobody knows for which time the owner had set a limit.</summary>
    private void ComposeAlarms()
    {
        Head("Alarms");
        ComposeLimits();
        _y += 6;
        if (_alarms is null)
        {
            Write("This server does not have the list of alarms yet. A report made by the monitor that recorded has it.", _text, _ink);
            return;
        }

        Write(_alarms.Alarms.Count > 0 ? "Each time at which a sensor was outside its limits. “Confirmed by” is the name that this person wrote."
            : "The list of the monitor has no alarm from this time. It has alarms only from times in which a limit was set.", _alarms.Alarms.Count > 0 ? _small : _text, _alarms.Alarms.Count > 0 ? _quiet : _ink);
        if (_alarms.AsOf is { } asOf)
        {
            Write($"The list is a copy on this server, as the monitor had it at {At(asOf)}.", _small, _quiet);
            if (_alarms.IsOld)
            {
                Write("The monitor has reported since then, but its newest list is not here yet. Later alarms and confirmations can be missing. A report in a few minutes will have them.", _text, _alert);
            }
        }

        if (_alarms.Unread > 0)
        {
            Write(Text($"{_alarms.Unread:N0} {(_alarms.Unread == 1 ? "file was" : "files were")} not read for alarms yet, so some can be missing here."), _text, _alert);
        }

        if (_alarms.IsCut)
        {
            Write("The list does not reach back to the first sample, so older alarms can be missing here.", _text, _alert);
        }

        if (_alarms.Alarms.Count == 0)
        {
            return;
        }

        Table([("Sensor", 92), ("Outside", 104), ("From", 102), ("To", 102), ("Confirmed by", 116)],
            _alarms.Alarms.Take(ListedAlarms).Select(a => new[]
            {
                Text($"{a.Name} (AI{a.Input})"),
                a.Side is AlarmSide.High or AlarmSide.Low
                    ? $"{(a.Side == AlarmSide.High ? "Above" : "Below")} {ValueAlarm.Exact(a.Limit ?? 0)} {a.Unit}{(a.Worst is { } worst ? $", {(a.Side == AlarmSide.High ? "highest" : "lowest")} {ValueAlarm.Rounded(worst)}" : "")}"
                    : "No value",
                At(a.Began),
                a.Ended is { } end ? At(end) + (a.EndedBecause is { } because ? $", {because}" : "") : "Still open",
                a is { ConfirmedBy: { } name, ConfirmedAt: { } at } ? $"{name}, {At(at)}" : "Nobody",
            }));
        if (_alarms.Alarms.Count > ListedAlarms)
        {
            Write(Text($"These are the first {ListedAlarms}. {_alarms.Alarms.Count - ListedAlarms:N0} later ones are not in this table. “Save all alarms as CSV” on the page has them."), _text, _alert);
        }
    }

    private void ComposeLimits()
    {
        var limits = WatchedTime.Of(_recording.Files);
        if (limits.Count == 0)
        {
            Write("These files do not say that the monitor compared their values with a limit.", _text, _ink);
            return;
        }

        Write("The monitor compared the mean of each second with these limits. A pause of up to 5 minutes, as for a copy from the card, does not divide a time. For other inputs and other times, the files name no limit.", _small, _quiet);
        Table([("Sensor", 126), ("Alarm if", 166), ("First sample compared", 112), ("Last sample compared", 112)],
            limits.Take(ListedLimits).Select(l => new[] { Text($"{l.Limits.Name} (AI{l.Limits.Input})"), l.Limits.Text, At(l.From), At(l.To) }));
        if (limits.Count > ListedLimits)
        {
            Write(Text($"These are the first {ListedLimits}. {limits.Count - ListedLimits:N0} others are not in this table."), _text, _alert);
        }
    }

    private void ComposeGaps()
    {
        if (_recording.GapCount == 0)
        {
            return;
        }

        Head("Time without samples");
        Write("The pictures show it in red.", _small, _quiet);
        Table([("Last sample before", 168), ("First sample after", 168), ("Length", 74), ("Why", 106)],
            _recording.Gaps.Select(g => new[]
            {
                At(g.From, exact: true), At(g.To, exact: true), Length(g.To - g.From), g.Missing > 0 ? Text($"{g.Missing:N0} samples are lost") : "Between two files",
            }));
        if (_recording.GapCount > _recording.Gaps.Count)
        {
            Write(Text($"These are the {_recording.Gaps.Count} longest. {_recording.GapCount - _recording.Gaps.Count:N0} shorter ones are not in this list."), _small, _quiet);
        }
    }

    private void ComposeFiles()
    {
        Head("Files");
        Write("The SHA-256 checksum belongs to the original file. Whoever has the file can calculate it again: the same checksum means the same file.", _small, _quiet);
        Table([("File", 124), ("Bytes", 58), ("SHA-256", 334)],
            _recording.Files.Select(f => new[] { f.Info.Name, Text($"{f.Info.Size:N0}"), f.Sha256 ?? "None, because the file can't be read" }), _small);
        foreach (var file in _recording.Files.Where(f => !f.IsComplete))
        {
            _y += 4;
            var health = file.Info.Health is { State: HealthState.Complete } ? null : file.Info.Health?.Text ?? "Nobody has checked yet if samples are missing.";
            Write($"{file.Info.Name}: {string.Join(' ', new[] { file.Problem, health }.OfType<string>())}", _text, _alert);
        }
    }

    private void ComposeReview()
    {
        Head("Review", room: 110);
        Write("This report shows what the files contain. It does not say that a process, a sensor or this computer meets a standard or a regulation. "
            + "The times come from the clock of this computer at the start, and from the clock of the board after that.", _small, _quiet);
        _y += 34;
        foreach (var (x, words) in new[] { (Left, "Name"), (Left + 180, "Signature"), (Left + 400, "Date") })
        {
            Page.DrawLine(_line, x, _y, words == "Date" ? Right : x + (words == "Name" ? 160 : 200), _y);
            Page.DrawString(words, _small, _quiet, new XPoint(x, _y + 10));
        }

        _y += 16;
    }

    private void Number(string made)
    {
        for (var i = 0; i < _pages.Count; i++)
        {
            _pages[i].DrawString(made, _small, _quiet, new XRect(Left, 750, Width, 10), XStringFormats.BottomLeft);
            _pages[i].DrawString(Text($"Page {i + 1} of {_pages.Count}"), _small, _quiet, new XRect(Left, 750, Width, 10), XStringFormats.BottomRight);
        }
    }

    private void Fact(string name, string words, XBrush? brush = null)
    {
        const double at = 92;
        var lines = Wrap(words, _text, Width - at);
        Need(lines.Count * 13);
        Page.DrawString(name, _text, _quiet, new XPoint(Left, _y + 9));
        foreach (var line in lines)
        {
            Page.DrawString(line, _text, brush ?? _ink, new XPoint(Left + at, _y + 9));
            _y += 13;
        }

        _y += 2;
    }

    private void Head(string words, double room = 60)
    {
        Need(room);
        _y += 14;
        Write(words, _head, _ink);
        _y += 2;
    }

    private void Table((string Title, double Width)[] columns, IEnumerable<string[]> rows, XFont? font = null)
    {
        // The names of the columns need a row below them.
        Need(60);
        Row(columns, [.. columns.Select(c => c.Title)], _small, _quiet);
        foreach (var row in rows)
        {
            Row(columns, row, font ?? _text, _ink);
        }
    }

    private void Row((string Title, double Width)[] columns, string[] cells, XFont font, XBrush brush)
    {
        var lines = cells.Select((c, i) => Wrap(c, font, columns[i].Width - 6)).ToList();
        var height = (lines.Max(l => l.Count) * 12) + 5;
        Need(height);
        var x = Left;
        for (var i = 0; i < columns.Length; i++)
        {
            for (var j = 0; j < lines[i].Count; j++)
            {
                Page.DrawString(lines[i][j], font, brush, new XPoint(x, _y + 10 + (j * 12)));
            }

            x += columns[i].Width;
        }

        _y += height;
        Page.DrawLine(_line, Left, _y, Right, _y);
    }

    private void Write(string words, XFont font, XBrush brush)
    {
        var height = font.Size * 1.4;
        foreach (var line in Wrap(words, font, Width))
        {
            Need(height);
            Page.DrawString(line, font, brush, new XPoint(Left, _y + font.Size));
            _y += height;
        }
    }

    /// <summary>A word that is longer than the line goes on in the next one.</summary>
    private List<string> Wrap(string words, XFont font, double width)
    {
        var lines = new List<string>();
        var line = "";
        foreach (var word in words.Split(' '))
        {
            var rest = word;
            while (true)
            {
                var longer = line.Length == 0 ? rest : $"{line} {rest}";
                if (Page.MeasureString(longer, font).Width <= width)
                {
                    line = longer;
                    break;
                }

                if (line.Length > 0)
                {
                    lines.Add(line);
                    line = "";
                    continue;
                }

                var fits = rest.Length;
                while (fits > 1 && Page.MeasureString(rest[..fits], font).Width > width)
                {
                    fits--;
                }

                if (fits == rest.Length)
                {
                    line = rest;
                    break;
                }

                lines.Add(rest[..fits]);
                rest = rest[fits..];
            }
        }

        lines.Add(line);
        return lines;
    }

    private void Need(double height)
    {
        if (_y + height > Bottom)
        {
            NewPage();
        }
    }

    private void NewPage()
    {
        var page = _document.AddPage();
        (page.Width, page.Height) = (XUnit.FromPoint(612), XUnit.FromPoint(792));
        _pages.Add(XGraphics.FromPdfPage(page));
        _y = Top;
    }

    private string At(DateTimeOffset at, bool exact = false) =>
        TimeZoneInfo.ConvertTime(at, _zone).ToString(exact ? "yyyy-MM-dd HH:mm:ss.fff zzz" : "yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);

    private static string Length(TimeSpan time) =>
        time.TotalDays >= 1 ? Text($"{(int)time.TotalDays} d {time.Hours} h {time.Minutes} min")
        : time.TotalHours >= 1 ? Text($"{time.Hours} h {time.Minutes} min {time.Seconds} s")
        : time.TotalMinutes >= 1 ? Text($"{time.Minutes} min {time.Seconds} s") : Text($"{time.TotalSeconds:0.###} s");

    private static string Value(double? value) => value is not { } v ? "none"
        : v.ToString(Math.Abs(v) switch { >= 1000 => "0", >= 100 => "0.0", >= 10 => "0.00", >= 1 => "0.000", >= 0.001 or 0 => "0.0000", _ => "0.###E0" }, CultureInfo.InvariantCulture);

    private static string Tick(double value, double step) =>
        Math.Abs(value) < step / 2 ? "0" : value.ToString(step >= 1e7 || step < 1e-5 ? "0.###E0" : "F" + Math.Max(0, (int)-Math.Floor(Math.Log10(step) + 1e-9)), CultureInfo.InvariantCulture);

    /// <summary>1, 2 or 5 times a power of ten.</summary>
    private static double Nice(double step, double value)
    {
        // A value that stays the same needs a scale too, with numbers that differ in the digits that are shown.
        step = Math.Max(step, Math.Max(Math.Abs(value) * 1e-4, 1e-9));
        var power = Math.Pow(10, Math.Floor(Math.Log10(step)));
        return power * ((step / power) switch { <= 1 => 1, <= 2 => 2, <= 5 => 5, _ => 10 });
    }

    private static string Join(IEnumerable<string> words)
    {
        var text = string.Join("; ", words.Distinct());
        return text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
    }

    private static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
    private static XBrush Brush(int rgb) => new XSolidBrush(Color(rgb));
    private static XColor Color(int rgb) => XColor.FromArgb((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);

    /// <summary>The fonts come with the program: a Raspberry Pi without a screen has none.</summary>
    private sealed class EmbeddedFonts : IFontResolver
    {
        public FontResolverInfo ResolveTypeface(string familyName, bool isBold, bool isItalic) => new(isBold ? "NotoSans-Bold" : "NotoSans-Regular");

        public byte[] GetFont(string faceName)
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Fonts/{faceName}.ttf")
                               ?? throw new InvalidOperationException($"{faceName} is missing in the program.");
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
    }
}
