// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests;

public sealed class FileViewTests : TestBase
{
    private static readonly DateTimeOffset _UploadedAt = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public void should_map_the_public_members_when_a_stored_file_is_converted()
    {
        var file = new StoredFile
        {
            Id = "f1",
            DisplayName = "invoice.pdf",
            SavedName = "a1b2.pdf",
            Url = "https://files.example.com/a1b2.pdf",
            Container = ["invoices"],
            ContentType = "application/pdf",
            UploadedAt = _UploadedAt,
            Length = 1024,
            Private = false,
        };

        FileView view = file;

        view.Should()
            .BeEquivalentTo(
                new FileView
                {
                    Id = "f1",
                    FileName = "invoice.pdf",
                    Url = "https://files.example.com/a1b2.pdf",
                    Length = 1024,
                    ContentType = "application/pdf",
                    UploadedAt = _UploadedAt,
                }
            );
        FileView.FromFile(file).Should().BeEquivalentTo(view);
    }

    [Fact]
    public void should_map_the_image_members_when_a_stored_image_is_converted()
    {
        var image = new StoredImage
        {
            Id = "i1",
            DisplayName = "photo.png",
            SavedName = "c3d4.png",
            Url = "https://files.example.com/c3d4.png",
            Container = ["photos"],
            ContentType = "image/png",
            UploadedAt = _UploadedAt,
            Length = 2048,
            Private = false,
            Caption = "Front door",
            Width = 640,
            Height = 480,
        };

        ImageView view = image;

        view.Should()
            .BeEquivalentTo(
                new ImageView
                {
                    Id = "i1",
                    FileName = "photo.png",
                    Url = "https://files.example.com/c3d4.png",
                    Length = 2048,
                    ContentType = "image/png",
                    UploadedAt = _UploadedAt,
                    Caption = "Front door",
                    Width = 640,
                    Height = 480,
                }
            );
        ImageView.FromImage(image).Should().BeEquivalentTo(view);
    }

    [Fact]
    public void should_return_null_when_there_is_no_file_or_image_to_convert()
    {
        FileView.FromFile(null).Should().BeNull();
        ImageView.FromImage(null).Should().BeNull();
    }
}
