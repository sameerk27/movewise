using System.Net;
using System.Text.Json.Nodes;

namespace Movewise.Core.Export;

/// <summary>An error response from Microsoft Graph.</summary>
public sealed class GraphException(HttpStatusCode status, string code, string message)
    : Exception($"Microsoft Graph returned {(int)status} {code}: {message}")
{
    public HttpStatusCode Status { get; } = status;
    public string Code { get; } = code;

    public static async Task<GraphException> FromResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        try
        {
            // Usually an object with a code and message, but some services and gateways send only text, or no object at all.
            var error = (JsonNode.Parse(text) as JsonObject)?["error"];
            var details = error as JsonObject;
            return new GraphException(response.StatusCode,
                Text(details?["code"]) ?? response.ReasonPhrase ?? "Error",
                Text(details?["message"]) ?? Text(error) ?? text);
        }
        catch (System.Text.Json.JsonException)
        {
            return new GraphException(response.StatusCode, response.ReasonPhrase ?? "Error", text);
        }

        static string? Text(JsonNode? node) => node is JsonValue value ? value.ToString() : null;
    }
}
