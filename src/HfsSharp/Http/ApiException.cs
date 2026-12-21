using System.Text.Json.Nodes;

namespace HfsSharp.Http;

/// <summary>Error thrown by API handlers; mapped to an HTTP status code by the dispatcher (HFS ApiError).</summary>
public sealed class ApiException : Exception
{
    public ApiException(int statusCode, string? message = null, JsonNode? data = null)
        : base(message ?? "")
    {
        StatusCode = statusCode;
        Payload = data;
    }

    public int StatusCode { get; }

    /// <summary>Optional structured payload (e.g. { possible: bool } for 401 admin responses).</summary>
    public JsonNode? Payload { get; }
}
