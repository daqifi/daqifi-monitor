using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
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

    private WebDesk Desk => _app.Services.GetRequiredService<WebDesk>();

    private RecordingLibrary Library => _app.Services.GetRequiredService<RecordingLibrary>();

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

    [Fact(DisplayName = "INV-044, INV-045: The setup keeps hashes only and refuses a short password")]
    public void The_setup_keeps_hashes_only_and_refuses_a_short_password()
    {
        var saved = File.ReadAllText(Path.Combine(_folder, "web-settings.json"));

        Assert.DoesNotContain(Password, saved);
        Assert.DoesNotContain(_key, saved);
        Assert.Throws<MonitorException>(() => WebSettings.Create("elevenchars", null));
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
        var bytes = new byte[1_000_000];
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
            GiveUpAfter = TimeSpan.FromMilliseconds(600),
        };

        await sender.SendAsync(info.Name, default);

        Assert.True(line.Took > 2 * sender.GiveUpAfter, $"It took {line.Took}.");
    }

    [Fact(DisplayName = "INV-054, INV-056: Without a login there is nothing to see, and the logout ends it")]
    public async Task Without_a_login_there_is_nothing_to_see_and_the_logout_ends_it()
    {
        await RecordAsync();
        var sender = Sender();
        var name = Assert.Single(await sender.ReportAsync(default));
        await sender.SendAsync(name, default);
        string[] paths = ["/api/state", $"/api/recordings/{name}", $"/api/recordings/{name}/csv", $"/api/recordings/{name}/preview", "/api/recordings/none.bin"];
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

    [Theory(DisplayName = "INV-058: The web version refuses to control the board")]
    [InlineData("start")]
    [InlineData("stop")]
    [InlineData("collect")]
    [InlineData("board")]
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
                await Task.Delay(150, cancellationToken);
        }
    }

    /// <summary>Takes the whole body of the first file, and then says nothing.</summary>
    private sealed class FirstPutHangs() : DelegatingHandler(new SocketsHttpHandler())
    {
        private volatile bool _hangs;

        public List<string> Puts { get; } = [];

        public int ReportsDuringTheFirstPut { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Put)
            {
                ReportsDuringTheFirstPut += _hangs ? 1 : 0;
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

    private async Task RecordAsync()
    {
        await _setup.Engine.StartAsync(TestSetup.Plan(), default);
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
