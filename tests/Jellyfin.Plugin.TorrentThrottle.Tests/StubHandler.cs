using System.Net;
using System.Text.Json;

namespace Jellyfin.Plugin.TorrentThrottle.Tests;

/// <summary>Answers requests from a function, which is given the request and its JSON body.</summary>
internal sealed class StubHandler(Func<HttpRequestMessage, JsonElement, HttpResponseMessage> respond) : HttpMessageHandler
{
    public static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => respond(request, JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(cancellationToken)));
}
