// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.IO;
using Headless.Testing.Tests;

namespace Tests.IO;

public sealed class DirectoryHelperTests : TestBase
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    [InlineData("foo:bar")]
    [InlineData("foo*bar")]
    [InlineData("foo?bar")]
    [InlineData("foo\"bar")]
    [InlineData("foo<bar")]
    [InlineData("foo>bar")]
    [InlineData("foo|bar")]
    [InlineData("foo\0bar")]
    [InlineData("foo\nbar")]
    [InlineData("foo\tbar")]
    [InlineData("trailing.")]
    [InlineData("trailing ")]
    public void should_return_false_when_directory_name_is_invalid(string directoryName)
    {
        DirectoryHelper.IsValidDirectoryName(directoryName).Should().BeFalse();
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("my.folder")]
    [InlineData("v1.0.2")]
    [InlineData(".git")]
    [InlineData(".hidden")]
    [InlineData("my folder")]
    [InlineData(" leading")]
    [InlineData("مجلد")]
    [InlineData("フォルダ")]
    [InlineData("données")]
    public void should_return_true_when_directory_name_is_valid(string directoryName)
    {
        DirectoryHelper.IsValidDirectoryName(directoryName).Should().BeTrue();
    }

    [Fact]
    public void should_throw_argument_null_when_directory_name_is_null()
    {
        var act = () => DirectoryHelper.IsValidDirectoryName(null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("directoryName");
    }

    [Fact]
    public void should_return_true_when_parent_or_child_has_trailing_separator()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        var sep = Path.DirectorySeparatorChar;
        var parent = Path.Combine(root, "data", "app");
        var child = Path.Combine(parent, "sub", "leaf");
        var parentWithSep = parent + sep;
        var childWithSep = child + sep;

        _AssertSubDirectory(parentWithSep, child, expected: true);
        _AssertSubDirectory(parent, childWithSep, expected: true);
        _AssertSubDirectory(parentWithSep, childWithSep, expected: true);
        _AssertSubDirectory(parent, parent, expected: true);
        _AssertSubDirectory(parentWithSep, parent, expected: true);
        _AssertSubDirectory(parent, parentWithSep, expected: true);
        _AssertSubDirectory(parentWithSep, parentWithSep, expected: true);
        _AssertSubDirectory(Path.GetTempPath(), Path.Combine(Path.GetTempPath(), "sub"), expected: true);
    }

    [Fact]
    public void should_return_true_when_parent_is_root()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        var child = Path.Combine(root, "data", "app");

        _AssertSubDirectory(root, child, expected: true);
        _AssertSubDirectory(root, root, expected: true);
    }

    [Fact]
    public void should_return_false_when_directory_is_sibling_or_ancestor()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        var sep = Path.DirectorySeparatorChar;
        var parent = Path.Combine(root, "data", "app");
        var sibling = Path.Combine(root, "data", "app2");
        var child = Path.Combine(parent, "sub");

        _AssertSubDirectory(parent, sibling, expected: false);
        _AssertSubDirectory(parent + sep, sibling, expected: false);
        _AssertSubDirectory(child, parent, expected: false);
        _AssertSubDirectory(child + sep, parent, expected: false);
    }

    private static void _AssertSubDirectory(string parentPath, string childPath, bool expected)
    {
        DirectoryHelper.IsSubDirectoryOf(parentPath, childPath).Should().Be(expected);
        DirectoryHelper
            .IsSubDirectoryOf(new DirectoryInfo(parentPath), new DirectoryInfo(childPath))
            .Should()
            .Be(expected);
    }
}
