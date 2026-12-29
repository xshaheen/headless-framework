// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.Tus;

namespace Tests.FileSystem;

public sealed class TusFileSystemStoreOptionsTests : TestBase
{
    private static readonly string _Root = Path.Combine(Path.GetTempPath(), "headless-tus-options");

    [Fact]
    public void should_keep_the_folder_private_check_no_free_space_and_wait_a_day_for_orphans_by_default()
    {
        // when
        var options = new TusFileSystemStoreOptions();

        // then
        options.RestrictDirectoryAccess.Should().BeTrue();
        options.MinimumFreeBytes.Should().BeNull();
        options.OrphanGracePeriod.Should().Be(TimeSpan.FromHours(24));
    }

    [Fact]
    public void should_accept_an_absolute_folder()
    {
        // when
        var result = new TusFileSystemStoreOptionsValidator().Validate(
            new TusFileSystemStoreOptions { BaseDirectoryPath = _Root, MinimumFreeBytes = 1 }
        );

        // then
        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(0L, 24.0)]
    [InlineData(-1L, 24.0)]
    [InlineData(1L, 0.0)]
    public void should_refuse_a_free_space_floor_or_orphan_grace_period_that_is_not_positive(long floor, double hours)
    {
        // when
        var result = new TusFileSystemStoreOptionsValidator().Validate(
            new TusFileSystemStoreOptions
            {
                BaseDirectoryPath = _Root,
                MinimumFreeBytes = floor,
                OrphanGracePeriod = TimeSpan.FromHours(hours),
            }
        );

        // then
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void should_validate_the_options_of_a_store_constructed_by_hand()
    {
        // when
        var act = () => new TusFileSystemStore(new TusFileSystemStoreOptions { BaseDirectoryPath = "uploads" });

        // then
        act.Should().Throw<FluentValidation.ValidationException>().WithMessage("*absolute*");
    }

    [Fact]
    public void should_report_validation_error_without_throwing_when_base_directory_path_is_null()
    {
        // when
        var result = new TusFileSystemStoreOptionsValidator().Validate(
            new TusFileSystemStoreOptions { BaseDirectoryPath = null! }
        );

        // then
        result.IsValid.Should().BeFalse();
        result
            .Errors.Should()
            .ContainSingle(e =>
                string.Equals(
                    e.PropertyName,
                    nameof(TusFileSystemStoreOptions.BaseDirectoryPath),
                    StringComparison.Ordinal
                )
            );
    }
}
