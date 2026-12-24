// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure;
using Azure.Core;
using Headless.Blobs;
using Headless.Blobs.Azure;

namespace Tests;

/// <summary>
/// Pins the <c>AzureBlobStorage.MapDeleteResponse</c> contract deterministically. The live Azurite integration path
/// cannot exercise the 404 branch — Azurite reports an already-absent blob as success, not 404 — so the two
/// <c>bulk_delete_reports_*</c> conformance tests are skipped there. This unit test drives the mapping directly with a
/// fake batch sub-response so the 404 → not found and error → failure branches stay covered.
/// </summary>
public sealed class AzureBlobStorageDeleteMappingTests
{
    private static readonly BlobLocation _Location = new("reports", "2026/total.csv");

    [Theory]
    [InlineData(200)] // deleted
    [InlineData(202)] // Azure batch delete accepts with 202
    public void maps_a_successful_subresponse_to_deleted(int status)
    {
        using var response = new FakeResponse(status);
        var result = AzureBlobStorage.MapDeleteResponse(_Location, response);

        result.Should().Be(BlobBulkResult.Succeeded(_Location), "a non-error sub-response means the blob was deleted");
    }

    [Fact]
    public void maps_a_404_subresponse_to_not_found()
    {
        using var response = new FakeResponse(404);
        var result = AzureBlobStorage.MapDeleteResponse(_Location, response);

        result.Should().Be(BlobBulkResult.NotFound(_Location), "a 404 is a benign 'already gone', not a failure");
    }

    [Theory]
    [InlineData(403)] // forbidden
    [InlineData(429)] // throttled
    [InlineData(500)] // server error
    public void maps_a_non_404_error_subresponse_to_a_failure(int status)
    {
        using var response = new FakeResponse(status);
        var result = AzureBlobStorage.MapDeleteResponse(_Location, response);

        result.Outcome.Should().Be(BlobBulkOutcome.Failed);
        result.Location.Should().Be(_Location);
        result
            .Exception.Should()
            .BeOfType<RequestFailedException>(
                "a non-404 error must surface the real cause, not a misleading 'not found'"
            )
            .Which.Status.Should()
            .Be(status);
    }

    // Minimal hand-rolled Azure.Response so the mapping can be driven off a chosen status without a live backend.
    // IsError mirrors HTTP semantics (>= 400) because the real batch pipeline sets it from the response classifier.
    private sealed class FakeResponse(int status) : Response
    {
        public override int Status => status;

        public override string ReasonPhrase => "fake";

        public override bool IsError => Status >= 400;

        public override Stream? ContentStream { get; set; }

        public override string ClientRequestId { get; set; } = "fake";

        public override void Dispose() { }

        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
        {
            value = null;

            return false;
        }

        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            values = null;

            return false;
        }

        protected override bool ContainsHeader(string name)
        {
            return false;
        }

        protected override IEnumerable<HttpHeader> EnumerateHeaders()
        {
            return [];
        }
    }
}
