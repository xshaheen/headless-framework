// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Testing.Tests;

namespace Tests;

public sealed class PathValidationTests : TestBase
{
    #region ThrowIfPathTraversal Tests

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("folder/file.txt")]
    [InlineData("./file.txt")]
    [InlineData("file..name.txt")]
    public void should_allow_valid_paths_when_checking_path_traversal(string? path)
    {
        var act = () => PathValidation.ThrowIfPathTraversal(path);

        act.Should().NotThrow();
    }

    [Fact]
    public void should_include_param_name_in_exception_when_path_is_invalid()
    {
        const string badPath = "../secret";

        var act = () => PathValidation.ThrowIfPathTraversal(badPath);

        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("badPath");
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("..\\secret.txt")]
    [InlineData("folder/../secret.txt")]
    [InlineData("folder\\..\\secret.txt")]
    [InlineData("folder/..")]
    [InlineData("folder\\..")]
    [InlineData("..")]
    [InlineData("a/../b")]
    [InlineData("a/..\\b")]
    [InlineData("a\\../b")]
    [InlineData("..\\a")]
    [InlineData("a/b/..")]
    [InlineData("a\\b\\..")]
    public void should_throw_for_traversal_patterns_when_path_contains_parent_directory(string path)
    {
        var act = () => PathValidation.ThrowIfPathTraversal(path);

        act.Should().Throw<ArgumentException>().WithMessage("*traversal*");
    }

    #endregion

    #region ThrowIfAbsolutePath Tests

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("folder/file.txt")]
    [InlineData("folder/subfolder")]
    public void should_allow_non_absolute_paths_when_checking_absolute_path(string? path)
    {
        var act = () => PathValidation.ThrowIfAbsolutePath(path);

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("\\Windows\\system32")]
    public void should_throw_for_absolute_paths(string path)
    {
        var act = () => PathValidation.ThrowIfAbsolutePath(path);

        act.Should().Throw<ArgumentException>().WithMessage("*Absolute*");
    }

    [Fact]
    public void should_include_param_name_in_absolute_path_exception_when_path_is_absolute()
    {
        const string absolutePath = "/root/secret";

        var act = () => PathValidation.ThrowIfAbsolutePath(absolutePath);

        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("absolutePath");
    }

    #endregion

    #region ThrowIfControlCharacters Tests

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("folder/file.txt")]
    [InlineData("file name.txt")]
    public void should_allow_paths_without_control_characters(string? path)
    {
        var act = () => PathValidation.ThrowIfControlCharacters(path);

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("\0")] // Null
    [InlineData("\x01")] // Start of Heading
    [InlineData("\n")]
    [InlineData("\r")]
    [InlineData("\t")]
    [InlineData("\a")]
    [InlineData("\x1F")] // Unit Separator (char 31, just below space)
    public void should_throw_for_control_chars_when_path_contains_low_ascii(string controlChar)
    {
        var path = $"file{controlChar}.txt";

        var act = () => PathValidation.ThrowIfControlCharacters(path);

        act.Should().Throw<ArgumentException>().WithMessage("*Control*");
    }

    #endregion

    #region ValidatePathSegment Tests

    [Theory]
    [InlineData("../secret", "*traversal*")]
    [InlineData("/root", "*Absolute*")]
    [InlineData("file\t.txt", "*Control*")]
    public void should_throw_for_invalid_path_segment(string path, string expectedMessage)
    {
        var act = () => PathValidation.ValidatePathSegment(path);

        act.Should().Throw<ArgumentException>().WithMessage(expectedMessage);
    }

    [Fact]
    public void should_allow_valid_segment_when_path_is_clean()
    {
        var act = () => PathValidation.ValidatePathSegment("folder/subfolder/file.txt");

        act.Should().NotThrow();
    }

    #endregion

    #region ValidateContainer Tests

    public static TheoryData<string[]> ValidContainers =>
        [new(["folder", "subfolder"]), new(["bucket", "users", "uploads"]), new([])];

    [Theory]
    [MemberData(nameof(ValidContainers))]
    public void should_allow_valid_containers(string[] container)
    {
        var act = () => PathValidation.ValidateContainer(container);

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData(new[] { "folder", "../secret", "another" }, "*traversal*")]
    [InlineData(new[] { "folder", "/absolute" }, "*Absolute*")]
    [InlineData(new[] { "folder", "bad\0name" }, "*Control*")]
    public void should_throw_for_invalid_container_segment(string[] container, string expectedMessage)
    {
        var act = () => PathValidation.ValidateContainer(container);

        act.Should().Throw<ArgumentException>().WithMessage(expectedMessage);
    }

    #endregion
}
