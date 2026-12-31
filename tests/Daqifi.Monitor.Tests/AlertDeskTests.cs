using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Daqifi.Monitor.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Daqifi.Monitor.Tests;

/// <summary>A monitor, and a server that takes its messages.</summary>
public sealed class AlertDeskTests : IAsyncLifetime
{
    private readonly string _folder = Directory.CreateTempSubdirectory("monitor-alert-desk-").FullName;
    private readonly List<string> _got = [];
    private readonly HttpClient _client = new();
    private WebApplication _hook = null!;
    private WebApplication _app = null!;

    public async Task InitializeAsync()
    {
        _hook = WebApplication.CreateSlimBuilder().Build();
        _hook.Urls.Add("http://127.0.0.1:0");
        _hook.MapPost("/{name}", (string name, JsonElement message) =>
        {
            if (name == "refuses")
            {
                return Results.NotFound();
            }

            _got.Add($"{name}: {message.GetProperty("text").GetString()}");
            return Results.Ok();
        });
        await _hook.StartAsync();
        _client.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        await StartAsync();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        await _hook.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact(DisplayName = "INV-119, INV-120: An address from the page holds at once and after a restart, and is never shown whole")]
    public async Task An_address_from_the_page_holds_at_once_and_after_a_restart()
    {
        Assert.Null(await HostAsync());

        Assert.Equal(HttpStatusCode.OK, await SetAsync(Hook("first")));
        Assert.Contains("this is a test", Assert.Single(_got));
        await AlertAsync("one");
        Assert.Equal("first: one", _got[1]);
        Assert.Equal("""{"host":"127.0.0.1"}""", await _client.GetStringAsync(Url("api/alerts")));

        await _app.DisposeAsync();
        await StartAsync();
        await AlertAsync("two");
        Assert.Equal("first: two", _got[2]);
    }

    [Fact(DisplayName = "INV-119: An address that does not take the test leaves the settings as they were")]
    public async Task An_address_that_does_not_take_the_test_changes_nothing()
    {
        await SetAsync(Hook("first"));

        Assert.Equal(HttpStatusCode.Conflict, await SetAsync(Hook("refuses")));
        Assert.Equal(HttpStatusCode.Conflict, await SetAsync("http://example.com/hook"));
        Assert.Equal(HttpStatusCode.Conflict, await SetAsync("no address"));

        await AlertAsync("one");
        Assert.Equal("first: one", _got[^1]);
    }

    [Fact(DisplayName = "INV-119: Without an address nothing is sent, also after a restart")]
    public async Task Without_an_address_nothing_is_sent()
    {
        await SetAsync(Hook("first"));

        Assert.Equal(HttpStatusCode.OK, await SetAsync(null));
        await AlertAsync("one");
        await _app.DisposeAsync();
        await StartAsync();
        await AlertAsync("two");

        Assert.Single(_got);
        Assert.Null(await HostAsync());
    }

    [Fact(DisplayName = "INV-119: Settings that can't be read don't keep the monitor from starting")]
    public async Task Settings_that_can_not_be_read_do_not_stop_the_monitor()
    {
        await _app.DisposeAsync();
        await File.WriteAllTextAsync(Path.Combine(_folder, "alerts.json"), "{");

        await StartAsync();

        Assert.Null(await HostAsync());
        Assert.Equal(HttpStatusCode.OK, await SetAsync(Hook("first")));
    }

    private async Task StartAsync()
    {
        _app = await MonitorApp.CreateAsync(new MonitorOptions { Port = 0, DataFolder = _folder }, new ListFinder(), awake: new KeepAwake());
        await _app.StartAsync();
    }

    private string Hook(string name) => $"{_hook.Urls.First()}/{name}";

    private string Url(string path) => $"{_app.Urls.First()}/{path}";

    private Task AlertAsync(string text) => _app.Services.GetRequiredService<IAlertSender>().SendAsync(text, default);

    private async Task<HttpStatusCode> SetAsync(string? address) => (await _client.PostAsJsonAsync(Url("api/alerts"), new { address })).StatusCode;

    private async Task<string?> HostAsync() => (await _client.GetFromJsonAsync<JsonElement>(Url("api/alerts"))).GetProperty("host").GetString();
}
