namespace Daqifi.Monitor.Web;

public interface IAlertSender
{
    Task SendAsync(string text, CancellationToken ct);
}

/// <summary>Posts the text to a webhook, in the form that Slack takes. Without an address, the alert is only in the log.</summary>
public sealed class WebhookAlertSender(string? address, HttpClient http, ILogger<WebhookAlertSender> log) : IAlertSender
{
    public async Task SendAsync(string text, CancellationToken ct)
    {
        log.LogWarning("{Alert}", text);
        if (address is not null)
        {
            // Nobody reads the body of the answer, so it can be as long as it likes.
            using var message = new HttpRequestMessage(HttpMethod.Post, address) { Content = JsonContent.Create(new { text }) };
            using var answer = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            answer.EnsureSuccessStatusCode();
        }
    }
}
