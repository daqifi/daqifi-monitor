using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;

namespace Daqifi.Monitor.Web;

/// <summary>The database that gets the samples.</summary>
/// <param name="From">Recordings that came before this time stay out of it. Null: send all.</param>
public sealed record InfluxSettings(string Address, string Organization, string Bucket, string Token, DateTimeOffset? From)
{
    /// <summary>False for a file that somebody changed by hand, or that is broken. It must not end the monitor.</summary>
    [JsonIgnore]
    public bool IsUsable => IsAddress(Address) && !string.IsNullOrEmpty(Bucket) && Organization is not null && IsToken(Token);

    /// <summary>What was sent to one bucket is not in another one.</summary>
    [JsonIgnore]
    public string Target => $"{Address} {Organization} {Bucket}";

    public static bool IsAddress(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    public static bool IsToken(string? token) => !string.IsNullOrEmpty(token) && token.All(c => c is > ' ' and <= '~');

    /// <summary>The same path works with InfluxDB 2 and 3.</summary>
    public HttpRequestMessage NewWrite(HttpContent lines) => new(
        HttpMethod.Post,
        $"{Address.TrimEnd('/')}/api/v2/write?org={Uri.EscapeDataString(Organization)}&bucket={Uri.EscapeDataString(Bucket)}&precision=ns")
    {
        Headers = { Authorization = new AuthenticationHeaderValue("Token", Token) },
        Content = lines,
    };
}

/// <summary>Asks for the database on the command line, because its address is often in the own network. The page takes only public ones.</summary>
public static class InfluxSetup
{
    public static string SettingsPath(MonitorOptions options) => Path.Combine(options.Folder, "influx.json");

    public static async Task RunAsync(MonitorOptions options, TextReader input, TextWriter output, TimeProvider? time = null)
    {
        string Ask(string question)
        {
            output.Write(question);
            return input.ReadLine()?.Trim() ?? "";
        }

        var address = Ask("Address of InfluxDB, for example http://localhost:8086 (empty to send nothing): ");
        if (address.Length == 0)
        {
            File.Delete(SettingsPath(options));
            output.WriteLine("\nFrom its next start, the monitor sends nothing to InfluxDB.");
            return;
        }

        if (!InfluxSettings.IsAddress(address))
        {
            throw new MonitorException("The address has to start with http:// or https://, and end before any question mark.");
        }

        if (!WebAddress.IsSafe(address))
        {
            output.WriteLine("This address has no HTTPS. The token and the samples cross the network without encryption.");
        }

        var organization = Ask("Organization: ");
        var bucket = Ask("Bucket: ");
        var token = Ask("Token that may write to this bucket: ");
        if (bucket.Length == 0 || !InfluxSettings.IsToken(token))
        {
            throw new MonitorException("The monitor needs the name of the bucket, and a token without spaces.");
        }

        var all = Ask("Also send the recordings that are on this computer already? (y/n): ").StartsWith("y", StringComparison.OrdinalIgnoreCase);
        var settings = new InfluxSettings(address, organization, bucket, token, all ? null : (time ?? TimeProvider.System).GetUtcNow());
        await TryAsync(settings);
        PrivateFile.Write(SettingsPath(options), settings);
        output.WriteLine("\nInfluxDB accepts the token. From its next start, the monitor sends its recordings there.");
    }

    /// <summary>A line that is only a comment. The database checks the token and the bucket, and keeps nothing.</summary>
    private static async Task TryAsync(InfluxSettings settings)
    {
        using var http = AlertHttp.Create();
        try
        {
            using var request = settings.NewWrite(new StringContent("# DAQiFi Monitor"));
            using var answer = await http.SendAsync(request);
            if (!answer.IsSuccessStatusCode)
            {
                throw new MonitorException($"{await ReasonAsync(answer, default)} Nothing was changed.");
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            throw new MonitorException($"{new Uri(settings.Address).Authority} can't be reached. Nothing was changed. {e.Message}");
        }

    }

    /// <summary>What the database has against a request, in the words of the owner where the monitor knows it.</summary>
    internal static async Task<string> ReasonAsync(HttpResponseMessage answer, CancellationToken ct)
    {
        var text = "";
        try
        {
            using var body = System.Text.Json.JsonDocument.Parse(await answer.Content.ReadAsStringAsync(ct));
            text = body.RootElement.TryGetProperty("message", out var message) ? message.ToString()
                : body.RootElement.TryGetProperty("error", out var error) ? error.ToString() : "";
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException)
        {
            // Another server, or a proxy before it. Its number has to do.
        }

        text = text.Length > 200 ? text[..200] + "…" : text;
        return answer.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "InfluxDB does not accept the token.",
            HttpStatusCode.Forbidden => "The token may not write to this bucket.",
            HttpStatusCode.NotFound => $"InfluxDB does not find the organization or the bucket. {text}".TrimEnd(),
            _ => $"InfluxDB answered {(int)answer.StatusCode}. {text}".TrimEnd(),
        };
    }
}
