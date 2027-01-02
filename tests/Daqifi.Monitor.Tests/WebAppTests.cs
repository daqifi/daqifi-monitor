using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Daqifi.Monitor.Alarms;
using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Recordings;
using Daqifi.Monitor.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Daqifi.Monitor.Tests;

internal sealed class AlertList : IAlertSender
{
    public List<string> Sent { get; } = [];
    public bool Fails { get; set; }

    public Task SendAsync(string text, CancellationToken ct)
    {
        if (Fails)
        {
            throw new HttpRequestException("No network.");
        }

        Sent.Add(text);
        return Task.CompletedTask;
    }
}

/// <summary>A monitor with a simulated board, and the server that it sends to.</summary>
public sealed class WebAppTests : IAsyncLifetime
{
    private const string Password = "a long password";

    private readonly string _folder = Directory.CreateTempSubdirectory("monitor-web-").FullName;
    private readonly TestSetup _setup = new();
    private readonly AlertList _alerts = new();
    private readonly HttpClient _http = new();
    private MonitorOptions _options = null!;
    private string _key = null!;
    private WebApplication _app = null!;

    private WebDesk Desk => _app.Services.GetRequiredService<WebFleet>().First.Desk;

    private RecordingLibrary Library => _app.Services.GetRequiredService<WebFleet>().First.Library;

    public async Task InitializeAsync()
    {
        _options = new MonitorOptions { Web = true, Port = 0, DataFolder = _folder };
        var output = new StringWriter();
        WebApp.SetUp(_options, new StringReader(Password + "\n\n"), output);
        _key = output.ToString().Split('\n').Select(l => l.Trim()).Single(l => l.Length == 64);
        await StartAsync();
        await _setup.ConnectAsync();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await StopAsync();
        await _setup.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact(DisplayName = "INV-044, INV-045: The setup keeps hashes only and refuses a password that is too short or too long")]
    public void The_setup_keeps_hashes_only_and_refuses_a_password_that_is_too_short_or_too_long()
    {
        var saved = File.ReadAllText(Path.Combine(_folder, "web-settings.json"));

        Assert.DoesNotContain(Password, saved);
        Assert.DoesNotContain(_key, saved);
        Assert.Throws<MonitorException>(() => WebSettings.Create("elevenchars", null));
        Assert.Throws<MonitorException>(() => WebSettings.Create(new string('a', 1_001), null));
    }

    [Theory(DisplayName = "INV-046: The key goes only over HTTPS or to the same computer")]
    [InlineData("https://monitor.example.com", true)]
    [InlineData("http://localhost:8788", true)]
    [InlineData("http://monitor.example.com", false)]
    [InlineData("http://192.168.1.40", false)]
    public void The_key_goes_only_over_https_or_to_the_same_computer(string address, bool isGood) =>
        Assert.Equal(isGood, MonitorOptions.Parse(["--link", address], out _) is not null);

    [Fact(DisplayName = "INV-050, INV-051, INV-052: A recording comes to the server as it is, also a second time")]
    public async Task A_recording_comes_to_the_server_as_it_is_also_a_second_time()
    {
        await RecordAsync();
        var sender = Sender();

        var name = Assert.Single(await sender.ReportAsync(default));
        await sender.SendAsync(name, default);

        Assert.Empty(await sender.ReportAsync(default));
        Assert.Equal(File.ReadAllBytes(_setup.Library.PathOf(name)), File.ReadAllBytes(Library.PathOf(name)));
        Assert.Equal("", Desk.State.Monitor!.Board!.Serial);
        Assert.Equal("Greenhouse", Library.List()[0].Label);

        File.Delete(Library.PathOf(name));
        Assert.Equal([name], await sender.ReportAsync(default));
    }

    [Fact(DisplayName = "INV-153: The list of recordings goes to the server only until it has all of them")]
    public async Task The_list_of_recordings_goes_to_the_server_only_until_it_has_all_of_them()
    {
        await RecordAsync();
        var line = new Listener();
        using var sender = new WebSender(
            new WebLink(_app.Urls.First(), _key), _setup.Engine, _setup.Library, new HttpClient(line), TimeSpan.FromHours(1), NullLogger<WebSender>.Instance);
        var name = Assert.Single(await sender.ReportAsync(default));
        Assert.Equal([name], await sender.ReportAsync(default));
        await sender.SendAsync(name, default);
        Assert.Empty(await sender.ReportAsync(default));
        Assert.Equal([true, true, true], line.HadList);

        Assert.Empty(await sender.ReportAsync(default));
        Assert.False(line.HadList[^1]);

        // The server loses the file, and the same report finds it.
        File.Delete(Library.PathOf(name));
        Assert.Equal([name], await sender.ReportAsync(default));
        Assert.Equal([false, true], line.HadList.TakeLast(2));
        await sender.SendAsync(name, default);
        Assert.Empty(await sender.ReportAsync(default));

        await RecordAsync();
        Assert.Single(await sender.ReportAsync(default));
    }

    [Fact(DisplayName = "INV-201: The server gets the list of alarms once, and then only what changed")]
    public async Task The_server_gets_the_list_of_alarms_once_and_then_what_changed()
    {
        var line = new Listener();
        WebSender Sends() => new(
            new WebLink(_app.Urls.First(), _key), _setup.Engine, _setup.Library, new HttpClient(line, disposeHandler: false), TimeSpan.FromHours(1), NullLogger<WebSender>.Instance);
        var sender = Sends();
        var book = _setup.Engine.Alarms;
        var (first, second) = (book.Begin(Alarm(0)), book.Begin(Alarm(1)));

        // The answer to the first report says that this server takes alarms.
        await sender.ReportAsync(default);
        Assert.Null(line.Alarms[^1]);
        Assert.Null(Desk.ValueAlarms.Kept);
        await sender.ReportAsync(default);
        Assert.Equal(book.All(), Desk.ValueAlarms.Kept!.Alarms);

        await sender.ReportAsync(default);
        Assert.Null(line.Alarms[^1]);
        book.Confirm(first, "Ana Ruiz");
        await sender.ReportAsync(default);
        Assert.Equal(first, Assert.Single(line.Alarms[^1]!.Changed).Id);
        Assert.Equal(book.All(), Desk.ValueAlarms.Kept!.Alarms);

        // The server starts again and has its list still. The monitor starts again and sends all once.
        await StopAsync();
        await StartAsync();
        Assert.Equal(book.All(), Desk.ValueAlarms.Kept!.Alarms);
        sender = Sends();
        await sender.ReportAsync(default);
        await sender.ReportAsync(default);
        Assert.Equal(2, line.Alarms[^1]!.Changed.Count);

        // The server loses its list, and gets it again.
        await StopAsync();
        foreach (var file in Directory.GetFiles(_folder, "web-alarms.json", SearchOption.AllDirectories))
        {
            File.Delete(file);
        }

        await StartAsync();
        sender = Sends();
        await sender.ReportAsync(default);
        await sender.ReportAsync(default);
        book.End(second, _setup.Time.GetUtcNow());
        await sender.ReportAsync(default);
        Assert.Equal(book.All(), Desk.ValueAlarms.Kept!.Alarms);
    }

    [Fact(DisplayName = "INV-201: Changes of a list that the server does not have change nothing there, and all of it follows")]
    public void Changes_of_another_list_change_nothing()
    {
        var path = Path.Combine(_folder, "alarms-alone.json");
        var (sends, server) = (new AlarmsToSend(), new WebAlarms(path));
        List<ValueAlarm> list = [Alarm(0) with { Id = 1 }, Alarm(1) with { Id = 2 }];
        SentAlarms? Next() => sends.Next(list, null, []);
        var now = _setup.Time.GetUtcNow();
        var isNow = false;
        string Give(SentAlarms? sent)
        {
            (var mark, isNow) = server.Take(sent, sends.SameMark, now);
            return mark;
        }

        // An older server does not answer with a mark, and it gets no list each minute.
        sends.Answered(null);
        Assert.Null(Next());

        sends.Answered(Give(Next()));
        sends.Answered(Give(Next()));
        Assert.Equal(list, server.Kept!.Alarms);

        // One goes and one comes, and the answer to that is lost.
        list = [list[1], Alarm(2) with { Id = 3 }];
        var sent = Next()!;
        Assert.Equal(([1L], [3L]), (sent.Gone, sent.Changed.Select(a => a.Id).ToList()), (a, b) => a.Item1.SequenceEqual(b.Item1) && a.Item2.SequenceEqual(b.Item2));
        Give(sent);
        Assert.Equal(list, server.Kept!.Alarms);
        list = [list[1]];
        sends.Answered(Give(Next()));
        Assert.Equal((2, false), (server.Kept!.Alarms.Count, isNow));
        sends.Answered(Give(Next()));
        Assert.Equal(list, server.Kept!.Alarms);
        Assert.True(isNow);

        // Without a change, the monitor says only that it has the same list.
        Assert.Null(Next());
        Give(null);
        Assert.True(isNow);
    }

    [Fact(DisplayName = "INV-201, INV-054: The report and the table of the web version have the alarms, and say from when the list is")]
    public async Task The_report_of_the_web_version_has_the_alarms()
    {
        await RecordAsync();
        var file = Assert.Single(_setup.Library.List());
        var id = _setup.Engine.Alarms.Begin(Alarm(0) with { Began = file.SamplesFrom!.Value.AddSeconds(1), Ended = file.SamplesFrom.Value.AddSeconds(2) });
        _setup.Engine.Alarms.Confirm(id, "Ana Ruiz");
        var sender = Sender();
        await sender.SendAsync(Assert.Single(await sender.ReportAsync(default)), default);
        await sender.ReportAsync(default);
        var summary = await RecordingSummary.ReadAsync(Library, new ReportScope(null), default);

        var alarms = Desk.ValueAlarms.Of(summary, Desk.State)!;
        Assert.Equal("Ana Ruiz", Assert.Single(alarms.Alarms).ConfirmedBy);
        Assert.Equal((0, false, Desk.State.ReportedAt, false), (alarms.Unread, alarms.IsCut, alarms.AsOf, alarms.IsOld));

        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync("/api/alarms.csv")).StatusCode);
        _http.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        await LogInAsync(Password);
        Assert.Contains("Ana Ruiz", await _http.GetStringAsync("/api/alarms.csv"));
        Assert.Equal("application/pdf", (await _http.GetAsync("/api/report")).Content.Headers.ContentType!.MediaType);
    }

    [Fact(DisplayName = "INV-201: A list that the monitor has not confirmed keeps its old time, also after a restart of both")]
    public async Task An_old_list_does_not_look_new()
    {
        await RecordAsync();
        var file = Assert.Single(_setup.Library.List());
        var id = _setup.Engine.Alarms.Begin(Alarm(0) with { Began = file.SamplesFrom!.Value.AddSeconds(1), Ended = file.SamplesFrom.Value.AddSeconds(2) });
        var sender = Sender();
        await sender.SendAsync(Assert.Single(await sender.ReportAsync(default)), default);
        await sender.ReportAsync(default);
        var summary = await RecordingSummary.ReadAsync(Library, new ReportScope(null), default);
        ReportAlarms Now() => Desk.ValueAlarms.Of(summary, Desk.State)!;
        string Text() => ReportTests.TextOf(RecordingReport.Write(summary, TimeZoneInfo.Utc, _setup.Time.GetUtcNow(), Now())).Replace('\n', ' ');

        // Nothing changes, and the monitor says so.
        _setup.Time.Skip(TimeSpan.FromMinutes(1));
        await sender.ReportAsync(default);
        var synced = _setup.Time.GetUtcNow();
        Assert.Equal((synced, false), (Now().AsOf, Now().IsOld));
        Assert.DoesNotContain("its newest list is not here yet", Text());

        // Ana confirms it while both are off. The first report after that does not have the list.
        _setup.Engine.Alarms.Confirm(id, "Ana Ruiz");
        await StopAsync();
        await StartAsync();
        sender = Sender();
        _setup.Time.Skip(TimeSpan.FromMinutes(3));
        await sender.ReportAsync(default);
        Assert.Equal((synced, true, null), (Now().AsOf, Now().IsOld, Assert.Single(Now().Alarms).ConfirmedBy));
        Assert.Contains("its newest list is not here yet", Text());

        _setup.Time.Skip(TimeSpan.FromMinutes(1));
        await sender.ReportAsync(default);
        Assert.Equal((_setup.Time.GetUtcNow(), false, "Ana Ruiz"), (Now().AsOf, Now().IsOld, Assert.Single(Now().Alarms).ConfirmedBy));
    }

    private ValueAlarm Alarm(int minute) => new()
    {
        Id = 0, Input = 5, Name = "Печь 2", Unit = "°C", Setup = "", Side = AlarmSide.High, Limit = 200, Began = _setup.Time.GetUtcNow().AddMinutes(minute),
    };

    [Fact(DisplayName = "INV-153: A file that goes away while the server compares the lists is asked for again")]
    public async Task A_file_that_goes_away_while_the_server_compares_the_lists_is_asked_for_again()
    {
        await RecordAsync();
        using var sender = Sender();
        var name = Assert.Single(await sender.ReportAsync(default));
        await sender.SendAsync(name, default);
        var here = Assert.Single(Library.List());

        IEnumerable<OfferedRecording> Offer()
        {
            yield return new OfferedRecording(here.Name, here.Size, here.Crc32);
            File.Delete(Library.PathOf(name));
        }

        var report = new WebReport(Desk.State.Monitor!, new LateList(Offer()), Mark: "a");
        Assert.Empty(Desk.Take(report).Missing);

        Assert.Null(Desk.Take(report with { Recordings = [], HasList = false }).Settled);
        Assert.Equal([name], Desk.Take(report with { Recordings = [new OfferedRecording(here.Name, here.Size, here.Crc32)] }).Missing);
    }

    /// <summary>Makes its items while the server reads them.</summary>
    private sealed class LateList(IEnumerable<OfferedRecording> items) : IReadOnlyList<OfferedRecording>
    {
        public OfferedRecording this[int index] => throw new NotSupportedException();
        public int Count => throw new NotSupportedException();
        public IEnumerator<OfferedRecording> GetEnumerator() => items.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Theory(DisplayName = "INV-200, INV-050: The server gets the limits of a recording, and a file with too many of them comes without")]
    [InlineData(32, true)]
    [InlineData(5_000, false)]
    public async Task The_server_gets_the_limits_of_a_recording(int count, bool comes)
    {
        await RecordAsync();
        var random = new Random(1);
        var limits = Enumerable.Range(0, count).Select(i => new WatchedTime(i % 16, $"Печь {i % 16}", "°C", random.Next(100), 200.5, 60, TimeSpan.FromSeconds(i), TimeSpan.FromSeconds(i + 0.95))).ToList();
        _setup.Library.SetWatched(_setup.Library.List()[0], limits);
        var sender = Sender();

        await sender.SendAsync(Assert.Single(await sender.ReportAsync(default)), default);

        Assert.Equal(comes ? limits : [], Assert.Single(Library.List()).Watched);
        Assert.Empty(await sender.ReportAsync(default));
    }

    [Theory(DisplayName = "INV-051, INV-053: A file that is damaged or has a bad name leaves nothing behind")]
    [InlineData("log_1.bin", 3, "00000000")]
    [InlineData("log_1.bin", 4, "55BC801D")]
    [InlineData("log_1.bin", 2, "55BC801D")]
    [InlineData("../web-settings.json", 3, "55BC801D")]
    [InlineData("log_1.bin.info.json", 3, "55BC801D")]
    public async Task A_file_that_is_damaged_or_has_a_bad_name_leaves_nothing_behind(string name, long size, string crc)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/link/recordings/" + Uri.EscapeDataString(name));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        var info = new RecordingInfo { Name = name, CardPath = name, Size = size, Crc32 = crc };
        request.Headers.Add(WebSender.InfoHeader, Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(info, JsonSerializerOptions.Web)));
        request.Content = new ByteArrayContent([1, 2, 3]);

        var answer = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        Assert.Empty(Directory.GetFiles(Library.Folder));
    }

    [Fact(DisplayName = "INV-048: Without the key nothing is accepted")]
    public async Task Without_the_key_nothing_is_accepted()
    {
        var sender = Sender(new string('0', 64));

        var refusal = await Assert.ThrowsAsync<HttpRequestException>(() => sender.ReportAsync(default));

        Assert.Equal(HttpStatusCode.Unauthorized, refusal.StatusCode);
        Assert.Null(Desk.State.Monitor);
    }

    [Fact(DisplayName = "INV-047, INV-049: The monitor sends by itself, and goes on when the server is back")]
    public async Task The_monitor_sends_by_itself_and_goes_on_when_the_server_is_back()
    {
        var port = new Uri(_app.Urls.First()).Port;
        await StopAsync();
        using var sender = Sender(every: TimeSpan.FromMilliseconds(100), address: $"http://127.0.0.1:{port}");
        await sender.StartAsync(default);

        // No server: the board records, and its file is collected as always.
        await RecordAsync();
        Assert.Single(_setup.Library.List());

        _options = _options with { Port = port };
        await StartAsync();
        await UntilAsync(() => Library.List().Count == 1);
        await sender.StopAsync(default);
    }

    [Fact(DisplayName = "INV-047, INV-095: A server that takes a file and never answers does not hold up the next ones")]
    public async Task A_server_that_takes_a_file_and_never_answers_does_not_hold_up_the_next_ones()
    {
        await RecordAsync();
        await RecordAsync();
        var server = new FirstPutHangs();
        using var sender = new WebSender(
            new WebLink(_app.Urls.First(), _key), _setup.Engine, _setup.Library, new HttpClient(server) { Timeout = Timeout.InfiniteTimeSpan },
            TimeSpan.FromMilliseconds(50), NullLogger<WebSender>.Instance)
        {
            GiveUpAfter = TimeSpan.FromMilliseconds(500),
        };

        await sender.StartAsync(default);
        await UntilAsync(() => Library.List().Count == 2);
        await sender.StopAsync(default);

        // The first file took a second try, and the reports went on during the first one.
        Assert.Equal(3, server.Puts.Count);
        Assert.NotEqual(server.Puts[0], server.Puts[1]);
        Assert.Equal(server.Puts[0], server.Puts[2]);
        Assert.True(server.ReportsDuringTheFirstPut > 1);
    }

    [Fact(DisplayName = "INV-089, INV-096: A mark that changes later changes on the server too, without the file")]
    public async Task A_mark_that_changes_later_changes_on_the_server_too()
    {
        await RecordAsync();
        var recording = _setup.Library.List()[0].Recording!;
        await _setup.Library.CheckAsync(recording, isWhole: false, default);
        var sender = Sender();
        var name = Assert.Single(await sender.ReportAsync(default));
        await sender.SendAsync(name, default);
        Assert.Equal(HealthState.Unknown, Library.Find(name)!.Health!.State);
        var sentAt = File.GetLastWriteTimeUtc(Library.PathOf(name));

        await _setup.Library.CheckAsync(recording, isWhole: true, default);

        Assert.Empty(await sender.ReportAsync(default));
        Assert.Equal(new RecordingHealth(HealthState.Complete), _setup.Library.Find(name)!.Health);
        Assert.Equal(new RecordingHealth(HealthState.Complete), Library.Find(name)!.Health);
        Assert.Equal(sentAt, File.GetLastWriteTimeUtc(Library.PathOf(name)));
    }

    [Fact(DisplayName = "INV-095: A slow file that still moves is not given up")]
    public async Task A_slow_file_that_still_moves_is_not_given_up()
    {
        var bytes = new byte[2_000_000];
        var info = new RecordingInfo
        {
            Name = "slow.bin", CardPath = "slow.bin", Size = bytes.Length,
            Crc32 = System.IO.Hashing.Crc32.HashToUInt32(bytes).ToString("X8", System.Globalization.CultureInfo.InvariantCulture),
        };
        await _setup.Library.ReceiveAsync(info, new MemoryStream(bytes), default);
        var line = new SlowLine();
        using var sender = new WebSender(
            new WebLink(_app.Urls.First(), _key), _setup.Engine, _setup.Library, new HttpClient(line) { Timeout = Timeout.InfiniteTimeSpan },
            TimeSpan.FromHours(1), NullLogger<WebSender>.Instance)
        {
            GiveUpAfter = TimeSpan.FromSeconds(2),
        };

        await sender.SendAsync(info.Name, default);

        Assert.True(line.Took > 2 * sender.GiveUpAfter, $"It took {line.Took}.");
    }

    [Fact(DisplayName = "INV-047, INV-052: A file that another program holds ends neither the reports nor the transfers")]
    public async Task A_file_that_another_program_holds_ends_neither_the_reports_nor_the_transfers()
    {
        await RecordAsync();
        using var sender = new WebSender(
            new WebLink(_app.Urls.First(), _key), _setup.Engine, _setup.Library, new HttpClient(new HeldTwice()),
            TimeSpan.FromMilliseconds(100), NullLogger<WebSender>.Instance);

        await sender.StartAsync(default);

        await UntilAsync(() => Library.List().Count == 1);
        Assert.False(sender.ExecuteTask!.IsCompleted);
        await sender.StopAsync(default);
    }

    /// <summary>Fails the first report and the first transfer as Windows does while a virus scanner has the file.</summary>
    private sealed class HeldTwice() : DelegatingHandler(new HttpClientHandler())
    {
        private readonly HashSet<HttpMethod> _failed = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_failed)
            {
                return _failed.Add(request.Method)
                    ? throw new UnauthorizedAccessException("Access to the path is denied.")
                    : base.SendAsync(request, cancellationToken);
            }
        }
    }

    [Fact(DisplayName = "INV-054, INV-056: Without a login there is nothing to see, and the logout ends it")]
    public async Task Without_a_login_there_is_nothing_to_see_and_the_logout_ends_it()
    {
        await RecordAsync();
        var sender = Sender();
        var name = Assert.Single(await sender.ReportAsync(default));
        await sender.SendAsync(name, default);
        string[] paths = ["/api/state", $"/api/recordings/{name}", $"/api/recordings/{name}/csv", $"/api/recordings/{name}/preview", $"/api/months/{Library.List()[0].Month}/zip", "/api/recordings/none.bin"];
        foreach (var path in paths)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync(path)).StatusCode);
        }

        _http.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        var answer = await LogInAsync(Password);

        var cookie = Assert.Single(answer.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", cookie);
        Assert.Contains("samesite=strict", cookie);
        foreach (var path in paths[..^1])
        {
            Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync(path)).StatusCode);
        }

        (await _http.PostAsync("/api/logout", null)).EnsureSuccessStatusCode();
        _http.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync("/api/state")).StatusCode);
    }

    [Fact(DisplayName = "INV-055, INV-056: Many wrong passwords wait, and a login ends after 30 days")]
    public async Task Many_wrong_passwords_wait_and_a_login_ends_after_30_days()
    {
        _http.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        Assert.Equal(HttpStatusCode.OK, (await LogInAsync(Password)).StatusCode);
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await LogInAsync("wrong")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await LogInAsync(Password)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/api/state")).StatusCode);

        _setup.Time.Pass(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, (await LogInAsync(Password)).StatusCode);
        _setup.Time.Pass(TimeSpan.FromDays(30));
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync("/api/state")).StatusCode);
    }

    [Theory(DisplayName = "INV-055: A login has a limit of its size")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_login_has_a_limit_of_its_size(bool isInChunks)
    {
        _http.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        using var login = new HttpRequestMessage(HttpMethod.Post, "/api/login")
        {
            Content = JsonContent.Create(new { Password = new string('a', 100_000) }),
            Headers = { TransferEncodingChunked = isInChunks },
        };

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await _http.SendAsync(login)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LogInAsync(Password)).StatusCode);
    }

    [Fact(DisplayName = "INV-045, INV-055: The longest password works, whatever its characters are")]
    public async Task The_longest_password_works()
    {
        var password = new string('"', WebSettings.MaxPasswordLength);
        await StopAsync();
        WebApp.SetUp(_options, new StringReader(password + "\n\n"), TextWriter.Null);
        await StartAsync();
        // It has another port now.
        using var http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()), DefaultRequestHeaders = { { MonitorApp.RequestHeader, "1" } } };
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsJsonAsync("/api/login", new LoginForm(password))).StatusCode);
    }

    [Fact(DisplayName = "INV-050: A long report and a long recording come to the server")]
    public async Task A_long_report_and_a_long_recording_come_to_the_server()
    {
        using var key = new HttpClient { BaseAddress = new Uri(_app.Urls.First()), DefaultRequestHeaders = { { "Authorization", $"Bearer {_key}" } } };
        var offered = Enumerable.Range(0, 2_000).Select(i => new OfferedRecording($"log_{i:D8}.bin", 1, "00000000")).ToList();
        var answer = await key.PostAsJsonAsync("/link/report", new WebReport(_setup.Engine.View(), offered));
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal(2_000, (await answer.Content.ReadFromJsonAsync<WebWishes>())!.Missing.Count);

        var content = new byte[200_000];
        var crc = System.IO.Hashing.Crc32.HashToUInt32(content).ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
        var info = new RecordingInfo { Name = "long.bin", CardPath = "long.bin", Size = content.Length, Crc32 = crc };
        using var put = new HttpRequestMessage(HttpMethod.Put, "/link/recordings/long.bin")
        {
            Content = new ByteArrayContent(content),
            Headers = { { WebSender.InfoHeader, Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(info, JsonSerializerOptions.Web)) } },
        };
        Assert.Equal(HttpStatusCode.OK, (await key.SendAsync(put)).StatusCode);
        Assert.Equal(content.Length, new FileInfo(Library.PathOf("long.bin")).Length);
    }

    [Theory(DisplayName = "INV-058: The web version refuses to control the board")]
    [InlineData("start")]
    [InlineData("stop")]
    [InlineData("collect")]
    [InlineData("board")]
    [InlineData("confirm-alarm")]
    public async Task The_web_version_refuses_to_control_the_board(string action)
    {
        _http.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        await LogInAsync(Password);

        Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsync("/api/" + action, null)).StatusCode);
    }

    [Fact(DisplayName = "INV-057, INV-059, INV-060: A silent monitor is reported once, and once when it is back")]
    public async Task A_silent_monitor_is_reported_once_and_once_when_it_is_back()
    {
        await _setup.Engine.StartAsync(TestSetup.Plan(), default);
        var sender = Sender();
        await sender.ReportAsync(default);
        await LookAfterAsync(14);
        Assert.True(Desk.IsSilent);
        Assert.Empty(_alerts.Sent);

        await LookAfterAsync(1);
        await LookAfterAsync(60);
        Assert.Contains("silent", Assert.Single(_alerts.Sent));

        await StopAsync();
        await StartAsync();
        await LookAfterAsync(1);
        await LookAfterAsync(60);
        Assert.Single(_alerts.Sent);

        await Sender().ReportAsync(default);
        await LookAfterAsync(0);
        await LookAfterAsync(1);
        Assert.Equal(2, _alerts.Sent.Count);
        Assert.Contains("well again", _alerts.Sent[1]);
    }

    [Fact(DisplayName = "INV-059, INV-061: A board out of reach is reported, also when the first message fails")]
    public async Task A_board_out_of_reach_is_reported_also_when_the_first_message_fails()
    {
        await _setup.Engine.StartAsync(TestSetup.Plan(), default);
        await _setup.Board.GoOfflineAsync();
        _alerts.Fails = true;
        for (var minute = 0; minute < 16; minute++)
        {
            await _setup.PassAsync(TimeSpan.FromMinutes(1));
            await Sender().ReportAsync(default);
            try
            {
                await Desk.WatchAsync(default);
            }
            catch (HttpRequestException)
            {
                Assert.True(minute >= 14, $"An alert after {minute + 1} minutes.");
            }
        }

        _alerts.Fails = false;
        await LookAfterAsync(1);
        Assert.Contains("no contact with the board", Assert.Single(_alerts.Sent));
    }

    [Fact(DisplayName = "INV-062: After a stop by the owner no alert comes")]
    public async Task After_a_stop_by_the_owner_no_alert_comes()
    {
        await RecordAsync();
        await Sender().ReportAsync(default);

        await LookAfterAsync(600);

        Assert.Empty(_alerts.Sent);
    }

    [Fact(DisplayName = "INV-081, INV-082, INV-083: A link opens one recording without a password, until the owner or its date ends it")]
    public async Task A_link_opens_one_recording_until_the_owner_or_its_date_ends_it()
    {
        await RecordAsync();
        var sender = Sender();
        var name = Assert.Single(await sender.ReportAsync(default));
        await sender.SendAsync(name, default);
        _http.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        Task<HttpResponseMessage> ShareAsync(int days) => _http.PostAsJsonAsync($"/api/recordings/{name}/share", new ShareForm(days));
        Assert.Equal(HttpStatusCode.Unauthorized, (await ShareAsync(7)).StatusCode);
        await LogInAsync(Password);
        Assert.Equal(HttpStatusCode.BadRequest, (await ShareAsync(0)).StatusCode);
        var links = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            links.Add("/" + (await (await ShareAsync(7)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("path").GetString());
        }

        // The file of the server does not give a link away.
        Assert.All(links, l => Assert.DoesNotContain(l.Split('/')[2], File.ReadAllText(Path.Combine(_folder, "shares.json"))));
        using var visitor = new HttpClient { BaseAddress = _http.BaseAddress };
        async Task<bool> OpensAsync(string link) => (await visitor.GetAsync(link + "data")).IsSuccessStatusCode && (await visitor.GetAsync(link + "csv")).IsSuccessStatusCode;
        Assert.True(await OpensAsync(links[0]));
        var data = await visitor.GetStringAsync(links[0] + "data");
        Assert.Contains("Greenhouse", data);
        Assert.Contains("Complete", data);
        Assert.DoesNotContain("cardPath", data, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.Unauthorized, (await visitor.GetAsync($"/api/recordings/{name}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync("/shared/1234/data")).StatusCode);

        var state = await _http.GetFromJsonAsync<JsonElement>("/api/state");
        var id = state.GetProperty("shares")[0].GetProperty("id").GetString();
        (await _http.PostAsJsonAsync("/api/unshare", new EndForm(id))).EnsureSuccessStatusCode();
        Assert.Single(new[] { await OpensAsync(links[0]), await OpensAsync(links[1]) }, opens => opens);
        _setup.Time.Pass(TimeSpan.FromDays(7));
        Assert.False(await OpensAsync(links[0]) || await OpensAsync(links[1]));
    }

    [Fact(DisplayName = "INV-081, INV-097: A link ends when another recording gets the name of its own")]
    public async Task A_link_ends_when_another_recording_gets_the_name_of_its_own()
    {
        await RecordAsync();
        var sender = Sender();
        var name = Assert.Single(await sender.ReportAsync(default));
        await sender.SendAsync(name, default);
        var first = Library.Find(name)!;
        _http.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        await LogInAsync(Password);
        async Task<string> ShareAsync() => "/" + (await (await _http.PostAsJsonAsync($"/api/recordings/{name}/share", new ShareForm(7)))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("path").GetString();
        var link = await ShareAsync();
        using var visitor = new HttpClient { BaseAddress = _http.BaseAddress };
        async Task<(HttpStatusCode Data, HttpStatusCode Csv)> OpenAsync(string l) =>
            ((await visitor.GetAsync(l + "data")).StatusCode, (await visitor.GetAsync(l + "csv")).StatusCode);
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), await OpenAsync(link));
        var firstPreview = await Library.GetPreviewAsync(first, default);

        // The same file again, as after a transfer whose answer got lost: the link stays.
        await sender.SendAsync(name, default);
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), await OpenAsync(link));

        // Another recording, with the name of the first.
        await _setup.Engine.StartAsync(TestSetup.Plan() with { Label = "Secret" }, default);
        await _setup.PassMinutesAsync(3);
        await _setup.StopAsync();
        var second = _setup.Library.List().Single(r => r.Label == "Secret");
        var bytes = File.ReadAllBytes(_setup.Library.PathOf(second.Name));
        using var request = new HttpRequestMessage(HttpMethod.Put, "/link/recordings/" + name);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        request.Headers.Add(WebSender.InfoHeader, Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(second with { Name = name }, JsonSerializerOptions.Web)));
        request.Content = new ByteArrayContent(bytes);
        (await _http.SendAsync(request)).EnsureSuccessStatusCode();

        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.NotFound), await OpenAsync(link));
        Assert.Equal(0, (await _http.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("shares").GetArrayLength());
        // A visitor who came a moment before the change gets nothing of the new recording either.
        await Assert.ThrowsAsync<FileNotFoundException>(() => Library.WriteCsvAsync(first, new StringWriter(), default));
        Assert.NotEqual(firstPreview.Rows, (await Library.GetPreviewAsync(Library.Find(name)!, default)).Rows);

        var newLink = await ShareAsync();
        Assert.Contains("Secret", await visitor.GetStringAsync(newLink + "data"));
        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.NotFound), await OpenAsync(link));
    }

    [Fact(DisplayName = "INV-083, INV-084: A saved page has all that it needs in it, and no name can break it")]
    public async Task A_saved_page_has_all_that_it_needs_in_it()
    {
        await RecordAsync(TestSetup.Plan() with { Label = "</script><b>x" });
        var recording = Assert.Single(_setup.Library.List());

        var page = SharedPage.ForFile(await SharedRecording.FromAsync(_setup.Library, recording, default));

        Assert.DoesNotContain("src=", page);
        Assert.DoesNotContain("<link", page);
        Assert.DoesNotContain("</script><b>", page);
        Assert.DoesNotContain("cardPath", page);
    }

    /// <summary>A server that takes each part of a file after a pause.</summary>
    private sealed class SlowLine : HttpMessageHandler
    {
        public TimeSpan Took { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await request.Content!.CopyToAsync(new SlowStream(), cancellationToken);
            Took = watch.Elapsed;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        private sealed class SlowStream : MemoryStream
        {
            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                await Task.Delay(400, cancellationToken);
        }
    }

    /// <summary>Notes which reports had the list of recordings.</summary>
    private sealed class Listener : DelegatingHandler
    {
        public Listener() => InnerHandler = new HttpClientHandler();

        public List<bool> HadList { get; } = [];

        /// <summary>The alarms of each report. Null: none was in it.</summary>
        public List<SentAlarms?> Alarms { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                var report = await request.Content!.ReadAsStringAsync(cancellationToken);
                HadList.Add(report.Contains("crc32", StringComparison.Ordinal));
                Alarms.Add(JsonSerializer.Deserialize<WebReport>(report, JsonSerializerOptions.Web)!.Alarms);
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>Takes the whole body of the first file, and then says nothing.</summary>
    private sealed class FirstPutHangs() : DelegatingHandler(new SocketsHttpHandler())
    {
        private readonly TaskCompletionSource _reportsWentOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _hangs;

        public List<string> Puts { get; } = [];

        public int ReportsDuringTheFirstPut { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Put)
            {
                if (_hangs && ++ReportsDuringTheFirstPut == 2)
                {
                    _reportsWentOn.TrySetResult();
                }

                return await base.SendAsync(request, cancellationToken);
            }

            Puts.Add(request.RequestUri!.AbsolutePath);
            if (Puts.Count == 1)
            {
                await request.Content!.CopyToAsync(Stream.Null, cancellationToken);
                _hangs = true;
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                finally
                {
                    // A slow computer may send no second report before the sender gives up, so the end of the put waits for it.
                    await _reportsWentOn.Task;
                    _hangs = false;
                }
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    private async Task StartAsync()
    {
        _app = WebApp.Create(_options, _alerts, _setup.Time, watchEvery: TimeSpan.FromHours(1));
        await _app.StartAsync();
        _http.BaseAddress ??= new Uri(_app.Urls.First());
    }

    private async Task StopAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private async Task RecordAsync(RecordingPlan? plan = null)
    {
        await _setup.Engine.StartAsync(plan ?? TestSetup.Plan(), default);
        _setup.Time.Pass(TimeSpan.FromMinutes(1));
        await _setup.Engine.StopAsync(default);
        // The check for gaps comes with the next look.
        await _setup.Engine.TickAsync(default);
    }

    private async Task LookAfterAsync(int minutes)
    {
        _setup.Time.Pass(TimeSpan.FromMinutes(minutes));
        await Desk.WatchAsync(default);
    }

    private WebSender Sender(string? key = null, TimeSpan? every = null, string? address = null) => new(
        new WebLink(address ?? _app.Urls.First(), key ?? _key), _setup.Engine, _setup.Library, new HttpClient(),
        every ?? TimeSpan.FromHours(1), NullLogger<WebSender>.Instance);

    private Task<HttpResponseMessage> LogInAsync(string password) => _http.PostAsJsonAsync("/api/login", new LoginForm(password));

    private static async Task UntilAsync(Func<bool> isDone)
    {
        for (var i = 0; i < 200 && !isDone(); i++)
        {
            await Task.Delay(50);
        }

        Assert.True(isDone());
    }
}
