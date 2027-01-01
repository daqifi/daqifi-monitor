using System.Net;
using System.Text.Json;

namespace Daqifi.Monitor.Web;

/// <summary>Where the alerts of this monitor go. The owner can change it on the page while the monitor runs.</summary>
public sealed class AlertDesk : IAlertSender
{
    private readonly string _path;
    private readonly HttpClient _http = AlertHttp.Create();
    private readonly HttpClient _publicHttp;
    private readonly ILogger<WebhookAlertSender> _log;
    private readonly SemaphoreSlim _change = new(1, 1);
    private volatile AlertSettings? _settings;

    public AlertDesk(string path, ILogger<WebhookAlertSender> log, Func<IPAddress, bool>? isAllowed = null)
    {
        (_path, _publicHttp, _log) = (path, AlertHttp.CreateForPublic(isAllowed), log);
        try
        {
            _settings = PrivateFile.Read<AlertSettings>(path);
        }
        catch (JsonException)
        {
            // Recordings matter more than alerts, so the monitor starts all the same.
            log.LogError("The address for alerts can't be read. Set it again on the page.");
        }
    }

    /// <summary>
    /// The server that gets the alerts, or null for none. Never the whole address: whoever has it can send messages there.
    /// </summary>
    public string? Host => _settings is { } settings && Uri.TryCreate(settings.Address, UriKind.Absolute, out var uri) ? uri.Host : null;

    public Task SendAsync(string text, CancellationToken ct) => SenderTo(_settings).SendAsync(text, ct);

    private WebhookAlertSender SenderTo(AlertSettings? settings) =>
        new(settings?.Address, settings is { IsFromPage: true } ? _publicHttp : _http, _log);

    /// <summary>Tries the address with a message, and only then keeps it. An empty one turns the alerts off.</summary>
    public async Task SetAsync(string? address, CancellationToken ct)
    {
        address = address?.Trim();
        await _change.WaitAsync(ct);
        try
        {
            if (string.IsNullOrEmpty(address))
            {
                File.Delete(_path);
                _settings = null;
                return;
            }

            var settings = new AlertSettings(address, IsFromPage: true);
            await TryAsync(address, SenderTo(settings), ct);
            PrivateFile.Write(_path, settings);
            _settings = settings;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new MonitorException($"The address could not be kept. {e.Message}");
        }
        finally
        {
            _change.Release();
        }
    }

    internal static async Task TryAsync(string address, IAlertSender sender, CancellationToken ct)
    {
        if (!WebAddress.IsSafe(address))
        {
            throw new MonitorException("The address for alerts has to start with https://.");
        }

        try
        {
            await sender.SendAsync("DAQiFi Monitor: this is a test. Alerts about a recording come here.", ct);
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new MonitorException($"The test message did not go out, so the address is not kept. {e.Message}");
        }
    }
}
