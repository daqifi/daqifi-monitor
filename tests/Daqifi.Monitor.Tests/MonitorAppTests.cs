using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Web;
using Microsoft.AspNetCore.Builder;

namespace Daqifi.Monitor.Tests;

public sealed class MonitorAppTests : IAsyncLifetime
{
    private readonly string _folder = Directory.CreateTempSubdirectory("monitor-app-").FullName;
    private readonly HttpClient _client = new();
    private readonly Awake _awake = new();
    private WebApplication _app = null!;

    public async Task InitializeAsync()
    {
        _app = await MonitorApp.CreateAsync(new MonitorOptions { Demo = true, Port = 0, DataFolder = _folder }, new ListFinder(), lookEvery: TimeSpan.FromMilliseconds(100), awake: _awake);
        await _app.StartAsync();
        _client.BaseAddress = new Uri(_app.Urls.First());
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Theory(DisplayName = "INV-189: A second monitor on the same port ends with one sentence")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_second_monitor_on_the_same_port_ends_with_one_sentence(bool web)
    {
        var port = _client.BaseAddress!.Port;
        var folder = Path.Combine(_folder, "second");
        if (web)
        {
            WebApp.SetUp(new MonitorOptions { WebSetup = true, DataFolder = folder }, new StringReader("a long password\n\n"), TextWriter.Null);
        }

        var options = new MonitorOptions { Port = port, DataFolder = folder, Web = web };
        var error = web
            ? Assert.Throws<MonitorException>(() => { WebApp.Create(options); })
            : await Assert.ThrowsAsync<MonitorException>(() => MonitorApp.CreateAsync(options, new ListFinder()));

        Assert.StartsWith($"Another program uses port {port}. ", error.Message);
        Assert.Contains($"http://localhost:{port}", error.Message);
        Assert.Contains("--port", error.Message);
        Assert.DoesNotContain("\n", error.Message);
    }

    [Fact(DisplayName = "INV-190, INV-192: The page gets a line for each reading, and the board is free again after the page is closed")]
    public async Task The_page_gets_a_line_for_each_reading()
    {
        Assert.False((await _client.PostAsync("/api/inputs", null)).IsSuccessStatusCode);
        _client.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        using (var answer = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/inputs"), HttpCompletionOption.ResponseHeadersRead))
        {
            using var lines = new StreamReader(await answer.Content.ReadAsStreamAsync());
            for (var i = 0; i < 2; i++)
            {
                var line = JsonSerializer.Deserialize<JsonElement>((await lines.ReadLineAsync())!);
                Assert.Equal(16, line.GetProperty("inputs").GetArrayLength());
                Assert.True(line.GetProperty("inputs")[3].GetProperty("volts").GetDouble() >= 0);
            }
        }

        (await _client.PostAsJsonAsync("/api/start", TestSetup.Plan())).EnsureSuccessStatusCode();
        var refused = await (await _client.PostAsync("/api/inputs", null)).Content.ReadAsStringAsync();
        Assert.Contains("does not record", JsonSerializer.Deserialize<JsonElement>(refused).GetProperty("message").GetString());
    }

    [Fact(DisplayName = "INV-031: From the page, a recording starts, stops and is downloaded")]
    public async Task From_the_page_a_recording_starts_stops_and_is_downloaded()
    {
        _client.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        (await _client.PostAsJsonAsync("/api/start", TestSetup.Plan() with { RateHz = 100 })).EnsureSuccessStatusCode();
        await Task.Delay(300);
        (await _client.PostAsync("/api/stop", null)).EnsureSuccessStatusCode();

        // The copy begins at once, not with the look of the next minute.
        JsonElement state = default;
        for (var i = 0; i < 100 && (i == 0 || state.GetProperty("recordings").GetArrayLength() == 0); i++)
        {
            await Task.Delay(100);
            state = await _client.GetFromJsonAsync<JsonElement>("/api/state");
        }

        var name = Assert.Single(state.GetProperty("recordings").EnumerateArray()).GetProperty("name").GetString();

        Assert.Equal(JsonValueKind.Null, state.GetProperty("monitor").GetProperty("plan").ValueKind);
        Assert.NotEmpty(await _client.GetByteArrayAsync($"/api/recordings/{name}"));
        Assert.StartsWith("Time,AI0 (V),AI5 (V)", await _client.GetStringAsync($"/api/recordings/{name}/csv"));
        Assert.Equal(2, (await _client.GetFromJsonAsync<JsonElement>($"/api/recordings/{name}/preview")).GetProperty("series").GetArrayLength());
    }

    [Fact(DisplayName = "INV-183, INV-184: The page gets the free space, and a month as a ZIP, or nothing for a month without recordings")]
    public async Task The_page_gets_the_free_space_and_a_month_as_a_zip()
    {
        _client.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        (await _client.PostAsJsonAsync("/api/start", TestSetup.Plan() with { RateHz = 100 })).EnsureSuccessStatusCode();
        await Task.Delay(300);
        (await _client.PostAsync("/api/stop", null)).EnsureSuccessStatusCode();
        JsonElement state = default;
        await WaitUntilAsync(() => (state = _client.GetFromJsonAsync<JsonElement>("/api/state").Result).GetProperty("recordings").GetArrayLength() > 0);
        Assert.InRange(state.GetProperty("freeSpace").GetInt64(), 1, long.MaxValue);
        var recording = Assert.Single(state.GetProperty("recordings").EnumerateArray());
        var (name, month) = (recording.GetProperty("name").GetString()!, recording.GetProperty("startedAt").GetString()![..7]);

        var answer = await _client.GetAsync($"/api/months/{month}/zip");

        Assert.Equal($"recordings-{month}.zip", answer.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
        using var zip = new ZipArchive(await answer.Content.ReadAsStreamAsync(), ZipArchiveMode.Read);
        Assert.Equal([name, name + ".info.json"], zip.Entries.Select(e => e.FullName));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/months/2001-01/zip")).StatusCode);

        // A file that is not as it arrived breaks the download off. Without that, the browser would call half a ZIP a good one.
        await File.AppendAllTextAsync(Directory.EnumerateFiles(_folder, name, SearchOption.AllDirectories).Single(), "x");
        await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetAsync($"/api/months/{month}/zip"));
    }

    [Fact(DisplayName = "INV-188: An open page sees from each look which version runs")]
    public async Task An_open_page_sees_which_version_runs()
    {
        var answer = await _client.GetAsync("/api/fleet");

        Assert.Equal(MonitorOptions.Version, Assert.Single(answer.Headers.GetValues(MonitorApp.VersionHeader)));
    }

    [Fact(DisplayName = "INV-194, INV-197: A month is deleted from the page of the computer, and from no other device")]
    public async Task A_month_is_deleted_from_the_page_of_the_computer_only()
    {
        _client.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        (await _client.PostAsJsonAsync("/api/start", TestSetup.Plan() with { RateHz = 100 })).EnsureSuccessStatusCode();
        await Task.Delay(300);
        (await _client.PostAsync("/api/stop", null)).EnsureSuccessStatusCode();
        JsonElement State() => _client.GetFromJsonAsync<JsonElement>("/api/state").Result;
        await WaitUntilAsync(() => State().GetProperty("recordings") is var all && all.GetArrayLength() > 0 && !all[0].GetProperty("toCheck").GetBoolean());
        Assert.True(State().GetProperty("canDelete").GetBoolean());
        var month = $"/api/months/{State().GetProperty("recordings")[0].GetProperty("startedAt").GetString()![..7]}";
        var question = await _client.GetFromJsonAsync<JsonElement>($"{month}/to-delete");
        var answer = new { Mark = question.GetProperty("mark").GetString() };

        _client.DefaultRequestHeaders.Add("X-Forwarded-For", "100.64.0.2");
        Assert.False(State().GetProperty("canDelete").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.PostAsJsonAsync($"{month}/delete", answer)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.PostAsJsonAsync($"{month}/check", answer)).StatusCode);
        Assert.Equal(1, State().GetProperty("recordings").GetArrayLength());

        _client.DefaultRequestHeaders.Remove("X-Forwarded-For");
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync($"{month}/delete", answer)).StatusCode);
        Assert.Contains("have changed", await (await _client.PostAsJsonAsync($"{month}/check", new { Mark = "other" })).Content.ReadAsStringAsync());
        var check = (await (await _client.PostAsJsonAsync($"{month}/check", answer)).Content.ReadAsStringAsync()).TrimEnd().Split('\n');
        Assert.Equal(["{\"percent\":0}", "{\"percent\":100}", "{\"isChecked\":true}"], [check[0], check[^2], check[^1]]);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync($"{month}/delete", new { Mark = "other" })).StatusCode);
        var done = await _client.PostAsJsonAsync($"{month}/delete", answer);
        Assert.Contains("1 file of", (await done.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
        Assert.Equal(0, State().GetProperty("recordings").GetArrayLength());
    }

    [Fact(DisplayName = "INV-104: The computer stays awake until the last file is here")]
    public async Task The_computer_stays_awake_until_the_last_file_is_here()
    {
        _client.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        await WaitUntilAsync(() => _awake.IsOn == false);

        (await _client.PostAsJsonAsync("/api/start", TestSetup.Plan() with { RateHz = 100 })).EnsureSuccessStatusCode();
        await WaitUntilAsync(() => _awake.IsOn == true);
        (await _client.PostAsync("/api/stop", null)).EnsureSuccessStatusCode();
        await WaitUntilAsync(() => _awake.IsOn == false);

        var state = await _client.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Single(state.GetProperty("recordings").EnumerateArray());
    }

    [Fact(DisplayName = "INV-152: A page that has the list does not get it again")]
    public async Task A_page_that_has_the_list_does_not_get_it_again()
    {
        var first = await _client.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Equal(JsonValueKind.Array, first.GetProperty("recordings").ValueKind);

        Assert.Equal(JsonValueKind.Null, (await AskAsync(first.GetProperty("recordingsMark").GetString()!)).GetProperty("recordings").ValueKind);
        Assert.Equal(JsonValueKind.Array, (await AskAsync("another")).GetProperty("recordings").ValueKind);

        async Task<JsonElement> AskAsync(string mark)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/state") { Headers = { { "X-DAQiFi-Recordings", mark } } };
            using var answer = await _client.SendAsync(request);
            return await answer.Content.ReadFromJsonAsync<JsonElement>();
        }
    }

    [Fact(DisplayName = "INV-010, INV-011: A page of another site can not control the board")]
    public async Task A_page_of_another_site_can_not_control_the_board()
    {
        Assert.StartsWith("http://127.0.0.1:", Assert.Single(_app.Urls));
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.PostAsync("/api/stop", null)).StatusCode);

        using var renamed = new HttpRequestMessage(HttpMethod.Get, "/api/state") { Headers = { Host = "evil.example" } };
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(renamed)).StatusCode);

        using var tailscale = new HttpRequestMessage(HttpMethod.Get, "/api/state") { Headers = { Host = "mac.tail1234.ts.net" } };
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(tailscale)).StatusCode);
    }

    [Theory(DisplayName = "INV-010: A request of another site is refused, and one of the page or of a program is not")]
    [InlineData("/api/state", "cross-site", HttpStatusCode.Forbidden)]
    [InlineData("/api/state", "same-site", HttpStatusCode.Forbidden)]
    [InlineData("/at/1/api/state", "cross-site", HttpStatusCode.Forbidden)]
    [InlineData("/API/boards", "cross-site", HttpStatusCode.Forbidden)]
    [InlineData("/api/state", "same-origin", HttpStatusCode.OK)]
    [InlineData("/api/state", "none", HttpStatusCode.OK)]
    [InlineData("/api/state", null, HttpStatusCode.OK)]
    [InlineData("/", "cross-site", HttpStatusCode.OK)]
    public async Task A_request_of_another_site_is_refused(string address, string? site, HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        if (site is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", site);
        }

        Assert.Equal(expected, (await _client.SendAsync(request)).StatusCode);
    }

    [Fact(DisplayName = "INV-010: A key of a server changes nothing here")]
    public async Task A_key_of_a_server_changes_nothing_here()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/stop") { Headers = { { "Authorization", "Bearer 1" } } };
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task A_request_that_can_not_be_done_says_why()
    {
        _client.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");

        var answer = await _client.PostAsJsonAsync("/api/start", TestSetup.Plan() with { Channels = [] });

        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        Assert.Contains("at least one input", await answer.Content.ReadAsStringAsync());
    }

    private static async Task WaitUntilAsync(Func<bool> isTrue)
    {
        for (var i = 0; i < 200 && !isTrue(); i++)
        {
            await Task.Delay(50);
        }

        Assert.True(isTrue());
    }

    private sealed class Awake : KeepAwake
    {
        public bool? IsOn { get; private set; }

        public override void Set(bool isOn) => IsOn = isOn;
    }
}
