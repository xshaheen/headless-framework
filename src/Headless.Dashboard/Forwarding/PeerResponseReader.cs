// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;

namespace Headless.Dashboard;

/// <summary>
/// Reads JSON payloads and problem details from forwarded peer responses without letting a peer's malformed or empty
/// body break the calling node.
/// </summary>
internal static class PeerResponseReader
{
    // A private read copy keeps RespectNullableAnnotations off CommandEndpoints.JsonOptions, which also writes JSON.
    private static readonly JsonSerializerOptions _ReadOptions = new(CommandEndpoints.JsonOptions)
    {
        RespectNullableAnnotations = true,
    };

    /// <summary>
    /// Deserializes <paramref name="body"/> as <typeparamref name="T"/>, returning <see langword="default"/> when the
    /// body is empty, is not valid JSON (such as a proxy error page returned with HTTP 200), or carries an explicit
    /// <see langword="null"/> for a non-nullable property.
    /// </summary>
    public static T? ReadJson<T>(byte[] body)
    {
        if (body.Length == 0)
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(body, _ReadOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    /// <summary>
    /// Returns the <c>detail</c> string from a JSON problem response, or <see langword="null"/> when the body is
    /// empty, not JSON, carries no string <c>detail</c> member, or its value is blank.
    /// </summary>
    public static string? Detail(ForwardResponse response)
    {
        if (response.Body.Length == 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(response.Body);

            return
                document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("detail", out var detail)
                && detail.ValueKind == JsonValueKind.String
                && detail.GetString() is { } text
                && !string.IsNullOrWhiteSpace(text)
                ? text
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Returns whether a non-success forwarded command response guarantees the peer refused the command before
    /// applying any change: a pre-flight forwarding refusal or a peer 4xx response. A lost reply or a peer 5xx
    /// response means the peer may have applied the change, so it is reported as a failed row and logged.
    /// </summary>
    public static bool IsPreMutationRefusal(ForwardResponse response) =>
        response.Answered ? response.Status < 500 : response.State != PeerState.NotAnswering;

    /// <summary>
    /// Formats the operator-facing reason for a non-success forwarded command response: the peer's problem detail when
    /// present, otherwise a message distinguishing a 4xx refusal from a 5xx server failure, or the peer's state.
    /// </summary>
    public static string CommandFailureReason(string peerName, ForwardResponse response)
    {
        if (!response.Answered)
        {
            return response.State.Describe(peerName);
        }

        if (Detail(response) is { } detail)
        {
            return detail;
        }

        var status = response.Status.ToString(CultureInfo.InvariantCulture);

        return IsPreMutationRefusal(response)
            ? $"Node {peerName} refused the command ({status})."
            : $"Node {peerName} failed to run the command ({status}).";
    }
}
