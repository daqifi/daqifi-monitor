using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Opc.Ua;

namespace Daqifi.Monitor.Web;

/// <summary>What survives a restart. It has the hash of the password only, so a copy of the file opens nothing.</summary>
/// <param name="ForOthers">Whether other computers can reach the port.</param>
public sealed record OpcSettings(int Port, bool ForOthers, string PasswordHash)
{
    /// <summary>False for a file that somebody changed by hand, or that is broken. It must not end the monitor.</summary>
    [JsonIgnore]
    public bool IsUsable => new ValuesSettings(Port, ForOthers, PasswordHash).IsUsable;
}

/// <summary>Gives the state and the inputs of the boards to the programs of a factory, with OPC UA. They can only read.</summary>
public sealed class OpcDesk(string path, Fleet fleet, TimeProvider time, ILogger<OpcDesk> log) : BackgroundService
{
    public const int UsualPort = 4840;
    public const string User = "daqifi";

    private readonly SemaphoreSlim _change = new(1, 1);
    private volatile OpcSettings? _settings;
    private volatile string? _problem;
    private volatile OpcServer? _server;

    public static string SettingsPath(MonitorOptions options) => Path.Combine(options.Folder, "opcua.json");

    /// <summary>How often it looks for a free port and for a new address of this computer.</summary>
    public TimeSpan LookEvery { get; set; } = TimeSpan.FromMinutes(1);

    public Func<IReadOnlyCollection<string>> FindAddresses { get; set; } = OpcServer.AddressesOfThisComputer;

    public OpcSettings? Settings => _settings;

    public OpcFingerprint? Fingerprint => _server?.Fingerprint;

    /// <summary>Why the server does not run although it should, or null.</summary>
    public string? Problem => _problem;

    private string Keys => Path.Combine(Path.GetDirectoryName(path)!, "opcua");

    /// <summary>Opens the port, and only then keeps the choice. Returns the password, which nobody can read again later.</summary>
    public async Task<string> TurnOnAsync(int port, bool forOthers, CancellationToken ct)
    {
        if (!ValuesSettings.IsPort(port))
        {
            throw new MonitorException("Choose a port from 1024 to 65535.");
        }

        var password = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var settings = new OpcSettings(port, forOthers, HashOf(password));
        await _change.WaitAsync(ct);
        try
        {
            await CloseAsync();
            try
            {
                await OpenAsync(settings, ct);
                PrivateFile.Write(path, settings);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                await CloseAsync();
                await TryOpenAsync(ct);
                throw new MonitorException($"The OPC UA server can't start on port {port}. {ReasonOf(e)}");
            }

            (_settings, _problem) = (settings, null);
            return password;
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
        await Task.Yield();
        try
        {
            var saved = PrivateFile.Read<OpcSettings>(path);
            if (saved is { IsUsable: false })
            {
                throw new JsonException();
            }

            _settings = saved;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            _problem = "The settings can't be read, so the OPC UA server is off. Turn it on again.";
            log.LogError("The settings for OPC UA can't be read. Turn it on again on the page.");
        }

        try
        {
            var lastLook = time.GetTimestamp();
            await ChangeAsync(TryOpenAsync, stoppingToken);
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), time, stoppingToken);
                if (time.GetElapsedTime(lastLook) >= LookEvery)
                {
                    lastLook = time.GetTimestamp();
                    await ChangeAsync(TryOpenAsync, stoppingToken);
                }

                await ChangeAsync(UpdateAsync, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            await ChangeAsync(_ => CloseAsync(), CancellationToken.None);
        }
    }

    private async Task ChangeAsync(Func<CancellationToken, Task> change, CancellationToken ct)
    {
        await _change.WaitAsync(ct);
        try
        {
            await change(ct);
        }
        finally
        {
            _change.Release();
        }
    }

    private async Task UpdateAsync(CancellationToken ct)
    {
        if (_server is not { } server)
        {
            return;
        }

        try
        {
            await server.UpdateAsync(ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // Better no server than one with old values. It starts again in a minute.
            await CloseAsync();
            _problem = $"The OPC UA server stopped. {ReasonOf(e)}";
            log.LogError(e, "The OPC UA server stopped.");
        }
    }

    /// <summary>It runs beside the recordings, so nothing but the end of the monitor may leave it as an exception.</summary>
    private async Task TryOpenAsync(CancellationToken ct)
    {
        if (_settings is not { } settings)
        {
            return;
        }

        try
        {
            if (_server is { } server && !AddressesFor(settings).Except(server.Addresses).Any())
            {
                _problem = null;
                return;
            }

            await CloseAsync();
            await OpenAsync(settings, ct);
            _problem = null;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // A server that runs goes on with the addresses that it knows.
            var problem = _server is null
                ? $"The OPC UA server can't start on port {settings.Port}. {ReasonOf(e)}"
                : $"The OPC UA server can't look for new addresses of this computer. {ReasonOf(e)}";
            if (_problem is null)
            {
                log.LogWarning("{Problem}", problem);
            }

            _problem = problem;
        }
    }

    private async Task OpenAsync(OpcSettings settings, CancellationToken ct) =>
        _server = await OpcServer.StartAsync(settings, Keys, AddressesFor(settings), fleet, p => IsPassword(p, settings), LoggerFactory.Create(_ => { }), ct);

    private IReadOnlyCollection<string> AddressesFor(OpcSettings settings) => settings.ForOthers ? FindAddresses() : [];

    private async Task CloseAsync()
    {
        if (_server is { } server)
        {
            _server = null;
            try
            {
                await server.DisposeAsync();
            }
            catch (Exception e)
            {
                // If it still has the port, the next start says so.
                log.LogWarning(e, "The OPC UA server did not stop properly.");
            }
        }
    }

    private static string ReasonOf(Exception e) => (e as SocketException ?? e.InnerException as SocketException ?? e).Message;

    private static bool IsPassword(string given, OpcSettings settings) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(HashOf(given)), Encoding.ASCII.GetBytes(settings.PasswordHash));

    // The password is random and long, so it needs no slow hash.
    private static string HashOf(string password) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(password)));
}
