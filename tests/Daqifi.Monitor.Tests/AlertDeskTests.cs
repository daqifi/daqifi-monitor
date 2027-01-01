using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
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
    private Func<IPAddress, bool> _isAllowed = _ => true;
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

            if (name == "moved")
            {
                return Results.Redirect("/landing");
            }

            _got.Add($"{name}: {message.GetProperty("text").GetString()}");
            return Results.Ok();
        });
        _hook.MapGet("/landing", () => "Welcome");
        await _hook.StartAsync();
        _client.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        await StartAsync();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        // First its writing to the folder has to end.
        await _app.StopAsync();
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
        Assert.Equal("""{"host":"127.0.0.1","canChange":true}""", await _client.GetStringAsync(Url("api/alerts")));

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
        Assert.Equal(HttpStatusCode.Conflict, await SetAsync(Hook("moved")));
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

    [Theory(DisplayName = "INV-121: Another device can't change where the alerts go, and sees where they go")]
    [InlineData("Host", "monitor.tail1234.ts.net")]
    [InlineData("X-Forwarded-For", "100.101.102.103")]
    public async Task Another_device_can_not_change_the_address(string header, string value)
    {
        await SetAsync(Hook("first"));
        foreach (var address in new[] { Hook("second"), null })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Url("api/alerts")) { Content = JsonContent.Create(new { address }) };
            request.Headers.Add(header, value);
            Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(request)).StatusCode);
        }

        using var question = new HttpRequestMessage(HttpMethod.Get, Url("api/alerts"));
        question.Headers.Add(header, value);
        Assert.Equal("""{"host":"127.0.0.1","canChange":false}""", await (await _client.SendAsync(question)).Content.ReadAsStringAsync());
        await AlertAsync("one");
        Assert.Equal(2, _got.Count);
        Assert.Equal("first: one", _got[1]);
    }

    [Fact(DisplayName = "INV-122: An address in a private network is refused from the page, at the test and at each alert, and taken from the command line")]
    public async Task An_address_in_a_private_network_needs_the_command_line()
    {
        await SetAsync(Hook("first"));
        await _app.DisposeAsync();
        _isAllowed = _ => false;
        await StartAsync();

        await Assert.ThrowsAsync<HttpRequestException>(() => AlertAsync("one"));
        Assert.Equal(HttpStatusCode.Conflict, await SetAsync(Hook("second")));
        Assert.Single(_got);

        await _app.DisposeAsync();
        await MonitorAlerts.SetUpAsync(new MonitorOptions { DataFolder = _folder }, new StringReader(Hook("own") + "\n"), TextWriter.Null);
        await StartAsync();
        await AlertAsync("two");
        Assert.Equal("own: two", _got[^1]);
    }

    [Fact(DisplayName = "INV-122: An address from the page never goes through a proxy, at the test and at each alert")]
    public async Task An_address_from_the_page_never_goes_through_a_proxy()
    {
        const string Address = "https://10.1.2.3/hook";
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var usual = HttpClient.DefaultProxy;
        // Other tests run at the same time, so it is the proxy for this address only.
        HttpClient.DefaultProxy = new ProxyFor("10.1.2.3", (IPEndPoint)listener.LocalEndpoint);
        try
        {
            await _app.DisposeAsync();
            PrivateFile.Write(Path.Combine(_folder, "alerts.json"), new AlertSettings(Address, IsFromPage: true));
            // The proxy itself is one that the monitor may reach.
            _isAllowed = a => IPAddress.IsLoopback(a) || AlertHttp.IsPublic(a);
            await StartAsync();

            var refused = await Assert.ThrowsAsync<HttpRequestException>(() => AlertAsync("one"));
            Assert.Contains("10.1.2.3 is in a private network", refused.Message);
            Assert.Equal(HttpStatusCode.Conflict, await SetAsync(Address));
            Assert.False(listener.Pending());
        }
        finally
        {
            HttpClient.DefaultProxy = usual;
        }
    }

    [Theory(DisplayName = "INV-122: Which addresses are on the internet")]
    [InlineData("3.120.0.1", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("2606:4700::1111", true)]
    [InlineData("64:ff9b::3.120.0.1", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("100.100.100.100", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("::ffff:192.168.1.1", false)]
    [InlineData("64:ff9b::10.0.0.1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("2002:a00:1::1", false)]
    public void Which_addresses_are_on_the_internet(string address, bool isPublic) => Assert.Equal(isPublic, AlertHttp.IsPublic(IPAddress.Parse(address)));

    private async Task StartAsync()
    {
        _app = await MonitorApp.CreateAsync(new MonitorOptions { Port = 0, DataFolder = _folder }, new ListFinder(), awake: new KeepAwake(), mayGetAlerts: _isAllowed);
        await _app.StartAsync();
    }

    private string Hook(string name) => $"{_hook.Urls.First()}/{name}";

    private string Url(string path) => $"{_app.Urls.First()}/{path}";

    private Task AlertAsync(string text) => _app.Services.GetRequiredService<IAlertSender>().SendAsync(text, default);

    private async Task<HttpStatusCode> SetAsync(string? address) => (await _client.PostAsJsonAsync(Url("api/alerts"), new { address })).StatusCode;

    private async Task<string?> HostAsync() => (await _client.GetFromJsonAsync<JsonElement>(Url("api/alerts"))).GetProperty("host").GetString();

    private sealed class ProxyFor(string host, IPEndPoint proxy) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }

        public Uri GetProxy(Uri destination) => new($"http://{proxy}");

        public bool IsBypassed(Uri destination) => destination.Host != host;
    }
}
