using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Daqifi.Monitor.Web;

/// <summary>What survives a restart. It has the hash of the token only, so a copy of the file opens nothing.</summary>
/// <param name="ForOthers">Whether other computers can reach the port.</param>
public sealed record ValuesSettings(int Port, bool ForOthers, string TokenHash)
{
    public static bool IsPort(int port) => port is >= 1024 and <= 65535;

    /// <summary>False for a file that somebody changed by hand, or that is broken. It must not end the monitor.</summary>
    [JsonIgnore]
    public bool IsUsable => IsPort(Port) && TokenHash is not null
        && Convert.TryFromBase64String(TokenHash, new byte[SHA256.HashSizeInBytes], out var size) && size == SHA256.HashSizeInBytes;
}

/// <summary>
/// Gives the values to Prometheus, on a port of its own. Nothing else of the monitor is there, so that an open port can't
/// reach a command or a recording.
/// </summary>
public sealed class ValuesDesk(string path, Fleet fleet, TimeProvider time, ILogger<ValuesDesk> log) : BackgroundService
{
    public const int UsualPort = 8789;

    private readonly SemaphoreSlim _change = new(1, 1);
    private volatile ValuesSettings? _settings;
    private volatile string? _problem;
    private WebApplication? _door;

    public static string SettingsPath(MonitorOptions options) => Path.Combine(options.Folder, "values.json");

    public ValuesSettings? Settings => _settings;

    /// <summary>Why the port is not open although it should be, or null.</summary>
    public string? Problem => _problem;

    /// <summary>Opens the port, and only then keeps the choice. Returns the token, which nobody can read again later.</summary>
    public async Task<string> TurnOnAsync(int port, bool forOthers, CancellationToken ct)
    {
        if (!ValuesSettings.IsPort(port))
        {
            throw new MonitorException("Choose a port from 1024 to 65535.");
        }

        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var settings = new ValuesSettings(port, forOthers, HashOf(token));
        await _change.WaitAsync(ct);
        try
        {
            await CloseAsync();
            try
            {
                await OpenAsync(settings);
                PrivateFile.Write(path, settings);
            }
            catch (Exception e) when (IsExpected(e))
            {
                await CloseAsync();
                await TryOpenAsync();
                throw new MonitorException($"The values can't be offered on port {port}. {e.Message}");
            }

            (_settings, _problem) = (settings, null);
            return token;
        }
        finally
        {
            _change.Release();
        }
    }

    public async Task TurnOffAsync(CancellationToken ct)
    {
        await _change.WaitAsync(ct);
        try
        {
            File.Delete(path);
            (_settings, _problem) = (null, null);
            await CloseAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new MonitorException($"The choice could not be kept. {e.Message}");
        }
        finally
        {
            _change.Release();
        }
    }

    /// <summary>Another program can have the port when the monitor starts. It gets new tries, and the recordings go on.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var saved = PrivateFile.Read<ValuesSettings>(path);
            if (saved is { IsUsable: false })
            {
                throw new JsonException();
            }

            _settings = saved;
        }
        catch (Exception e) when (e is JsonException || IsExpected(e))
        {
            _problem = "The settings can't be read, so no program gets the values. Turn them on again.";
            log.LogError("The settings for the values can't be read. Turn them on again on the page.");
        }

        try
        {
            while (true)
            {
                await _change.WaitAsync(stoppingToken);
                try
                {
                    await TryOpenAsync();
                }
                finally
                {
                    _change.Release();
                }

                await Task.Delay(TimeSpan.FromMinutes(1), time, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            await _change.WaitAsync(CancellationToken.None);
            await CloseAsync();
            _change.Release();
        }
    }

    private async Task TryOpenAsync()
    {
        if (_settings is not { } settings || _door is not null)
        {
            return;
        }

        try
        {
            await OpenAsync(settings);
            _problem = null;
        }
        catch (Exception e) when (IsExpected(e))
        {
            await CloseAsync();
            if (_problem is null)
            {
                log.LogWarning("The values can't be offered on port {Port}: {Reason}", settings.Port, e.Message);
            }

            _problem = $"The values can't be offered on port {settings.Port}. {e.Message}";
        }
    }

    private async Task OpenAsync(ValuesSettings settings)
    {
        // Not the builder of the monitor: a second program part must not take the place of its service on Windows.
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IHostLifetime, NoLifetime>();
        builder.WebHost.ConfigureKestrel(k => k.Listen(settings.ForOthers ? IPAddress.Any : IPAddress.Loopback, settings.Port));
        _door = builder.Build();
        _door.Run(context => AnswerAsync(context, settings));
        await _door.StartAsync();
    }

    private async Task CloseAsync()
    {
        if (_door is { } door)
        {
            _door = null;
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await door.StopAsync(patience.Token);
            await door.DisposeAsync();
        }
    }

    private Task AnswerAsync(HttpContext context, ValuesSettings settings)
    {
        const string Scheme = "Bearer ";
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers.XContentTypeOptions = "nosniff";
        var given = context.Request.Headers.Authorization.ToString();
        if (!given.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)
            || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(HashOf(given[Scheme.Length..].Trim())), Encoding.ASCII.GetBytes(settings.TokenHash)))
        {
            headers.WWWAuthenticate = "Bearer";
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        if (!HttpMethods.IsGet(context.Request.Method) || context.Request.Path != "/metrics")
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        context.Response.ContentType = ValuesText.ContentType;
        return context.Response.WriteAsync(ValuesText.Write(fleet.Stations), context.RequestAborted);
    }

    // The token is random and long, so it needs no slow hash.
    private static string HashOf(string token) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static bool IsExpected(Exception e) => e is IOException or SocketException or UnauthorizedAccessException;

    /// <summary>The end of the program is the matter of the monitor, which then closes this port.</summary>
    private sealed class NoLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
