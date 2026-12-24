// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.Tus;
using Microsoft.AspNetCore.Http;

namespace Tests;

public sealed class TusDeclaredMetadataTests : TestBase
{
    [Fact]
    public void should_read_filename_and_filetype_when_the_client_sends_them()
    {
        // given
        var upload = _Upload(new() { ["filename"] = "clip.mp4", ["filetype"] = "video/mp4" });

        // then
        upload.FileName.Should().Be("clip.mp4");
        upload.ContentType.Should().Be("video/mp4");
    }

    [Fact]
    public void should_fall_back_to_name_and_type_when_filename_and_filetype_are_blank()
    {
        // given - Uppy sends name and type; a blank filename must not hide them
        var upload = _Upload(
            new()
            {
                ["filename"] = " ",
                ["name"] = "photo.png",
                ["filetype"] = "",
                ["type"] = "image/png",
            }
        );

        // then
        upload.FileName.Should().Be("photo.png");
        upload.ContentType.Should().Be("image/png");
    }

    [Fact]
    public void should_drop_content_type_parameters_when_the_client_declares_them()
    {
        // given
        var upload = _Upload(new() { ["filetype"] = " text/plain ; charset=utf-8" });

        // then
        upload.ContentType.Should().Be("text/plain");
    }

    [Fact]
    public void should_return_null_when_the_client_declares_neither_field()
    {
        // given - a type of only parameters declares no type
        var upload = _Upload(new() { ["filetype"] = "; charset=utf-8" });

        // then
        upload.FileName.Should().BeNull();
        upload.ContentType.Should().BeNull();
    }

    [Fact]
    public void should_read_the_same_fields_when_a_validator_receives_the_request()
    {
        // given
        var request = new TusUploadValidationRequest
        {
            Length = 10,
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["name"] = "report.pdf",
                ["type"] = "application/pdf;version=1.7",
            },
            TenantId = null,
            OwnerKey = "alice",
            HttpContext = new DefaultHttpContext(),
        };

        // then
        request.FileName.Should().Be("report.pdf");
        request.ContentType.Should().Be("application/pdf");
    }

    private static TusUpload _Upload(Dictionary<string, string> metadata)
    {
        return new TusUpload(
            _ => Task.FromResult<Stream>(Stream.Null),
            _ => Task.CompletedTask,
            _ => Task.CompletedTask
        )
        {
            FileId = "file",
            Length = 0,
            Metadata = metadata,
            EndpointName = "",
            TenantId = null,
            OwnerKey = "alice",
        };
    }
}
