// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;

namespace Tests;

/// <summary>
/// The OpenAPI documents of one API, built once for all the tests that only read them. A build starts and stops a
/// whole web host, and the same API publishes the same documents every time.
/// </summary>
/// <param name="build">Starts the host and reads its documents by name.</param>
internal sealed class SharedDocuments(Func<CancellationToken, Task<Dictionary<string, JsonNode>>> build)
{
    // Text, so that every test parses nodes of its own. No test's token, because the documents outlive the test that
    // asks for them first.
    private readonly Lazy<Task<Dictionary<string, string>>> _json = new(async () =>
    {
        var documents = await build(CancellationToken.None);

        return documents.ToDictionary(x => x.Key, x => x.Value.ToJsonString(), StringComparer.Ordinal);
    });

    /// <summary>Returns the calling test's own copy of a document.</summary>
    public async Task<JsonNode> ReadAsync(string documentName, CancellationToken cancellationToken)
    {
        var json = await _json.Value.WaitAsync(cancellationToken);

        return JsonNode.Parse(json[documentName])!;
    }

    /// <summary>Builds the documents anew, for a test that compares two builds.</summary>
    public Task<Dictionary<string, JsonNode>> BuildAsync(CancellationToken cancellationToken)
    {
        return build(cancellationToken);
    }
}
