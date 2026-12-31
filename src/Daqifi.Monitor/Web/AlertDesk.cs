using System.Text.Json;

namespace Daqifi.Monitor.Web;

/// <summary>Where the alerts of this monitor go. The owner can change it on the page while the monitor runs.</summary>
public sealed class AlertDesk : IAlertSender
{
    private readonly string _path;
    private readonly HttpClient _http;
    private readonly ILogger<WebhookAlertSender> _log;
    private readonly SemaphoreSlim _change = new(1, 1);
    private volatile string? _address;

    public AlertDesk(string path, HttpClient http, ILogger<WebhookAlertSender> log)
    {
        (_path, _http, _log) = (path, http, log);
        try
        {
            _address = PrivateFile.Read<AlertSettings>(path)?.Address;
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
    public string? Host => _address is { } address && Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri.Host : null;

    public Task SendAsync(string text, CancellationToken ct) => new WebhookAlertSender(_address, _http, _log).SendAsync(text, ct);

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
                _address = null;
                return;
            }

            await TryAsync(address, new WebhookAlertSender(address, _http, _log), ct);
            PrivateFile.Write(_path, new AlertSettings(address));
            _address = address;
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
