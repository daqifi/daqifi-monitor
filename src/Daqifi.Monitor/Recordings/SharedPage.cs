using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Daqifi.Monitor.Recordings;

/// <summary>What others see of a recording: no address, no path on the card and no serial number.</summary>
public sealed record SharedRecording(string? Label, RecordingHealth? Health, Preview Preview)
{
    public static async Task<SharedRecording> FromAsync(RecordingLibrary library, RecordingInfo info, CancellationToken ct) =>
        new(info.Label, info.Health, await library.GetPreviewAsync(info, ct));
}

/// <summary>The page of a shared recording, as the server shows it or as one file with everything in it.</summary>
public static class SharedPage
{
    // The files of the server are two levels above a link.
    private const string Style = "<link rel=\"stylesheet\" href=\"style.css\">";
    private const string Scripts = "<script src=\"chart.js\"></script>\n  <script src=\"shared.js\"></script>";

    public static string ForLink() => Read("shared.html").Replace("=\"style.css\"", "=\"../../style.css\"", StringComparison.Ordinal)
        .Replace("src=\"", "src=\"../../", StringComparison.Ordinal);

    public static string ForFile(SharedRecording recording)
    {
        // This serializer writes < and > as escapes, so that no name can end the script.
        var data = JsonSerializer.Serialize(recording, JsonSerializerOptions.Web);
        var scripts = $"<script type=\"application/json\" id=\"data\">{data}</script>\n  <script>\n{Read("chart.js")}</script>\n  <script>\n{Read("shared.js")}</script>";
        var page = Read("shared.html");
        return page.Contains(Style, StringComparison.Ordinal) && page.Contains(Scripts, StringComparison.Ordinal)
            ? page.Replace(Style, $"<style>\n{Read("style.css")}</style>", StringComparison.Ordinal).Replace(Scripts, scripts, StringComparison.Ordinal)
            : throw new InvalidOperationException("The page of a shared recording does not have its style and scripts.");
    }

    public static string Read(string file)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Page/" + file)
                           ?? throw new InvalidOperationException($"{file} is missing in the program.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }
}
