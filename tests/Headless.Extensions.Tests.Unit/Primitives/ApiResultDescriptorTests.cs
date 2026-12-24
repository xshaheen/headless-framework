// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests.Primitives;

public sealed class ApiResultDescriptorTests : TestBase
{
    [Fact]
    public void should_find_the_first_matching_leaf_in_depth_first_order()
    {
        var first = new ErrorDescriptor("user:taken", "Taken.", ValidationSeverity.Warning, ("field", "email"));
        var second = new ErrorDescriptor(first.Code, "Taken.", ("field", "phone"));
        var other = new ErrorDescriptor("user:required", "Required.");
        var validation = ValidationError.FromErrorDescriptors(
            new Dictionary<string, IReadOnlyList<ErrorDescriptor>>(StringComparer.Ordinal)
            {
                ["name"] = [other],
                ["email"] = [other, first, second],
            }
        );
        var conflict = new ConflictError(other, second);
        var error = new AggregateError { Errors = [new AggregateError { Errors = [validation] }, conflict] };

        error.FindDescriptor(first.Code).Should().BeSameAs(first);
        conflict.FindDescriptor(first.Code).Should().BeSameAs(second);
        error.FindDescriptor("user:TAKEN").Should().BeNull();
        error.FindDescriptor(error.Code).Should().BeNull();
        error.FindDescriptor(validation.Code).Should().BeNull();
        error.FindDescriptor(conflict.Code).Should().BeNull();
        error.ToErrorDescriptors().Should().Equal(other, other, first, second, other, second);
    }

    [Fact]
    public void should_keep_the_original_descriptor_on_single_errors()
    {
        var descriptor = new ErrorDescriptor("app:locked", "Locked.", ValidationSeverity.Warning, ("id", 17));
        ApiResultError[] errors =
        [
            new ForbiddenError(descriptor),
            new UnauthorizedError(descriptor),
            new PreconditionFailedError(descriptor),
            new TooManyRequestsError(TimeSpan.FromSeconds(5), descriptor),
            new ServiceUnavailableError(descriptor),
        ];

        foreach (var error in errors)
        {
            error.FindDescriptor(descriptor.Code).Should().BeSameAs(descriptor);
            error.FindDescriptor("app:missing").Should().BeNull();
        }
    }

    [Fact]
    public void should_project_default_messages_and_custom_metadata_only_for_matching_leaves()
    {
        var error = new AggregateError
        {
            Errors =
            [
                UnauthorizedError.Instance,
                PreconditionFailedError.Instance,
                new TooManyRequestsError(TimeSpan.FromSeconds(5)),
                ServiceUnavailableError.Instance,
                new CustomError(),
            ],
        };

        foreach (var leaf in error.Errors)
        {
            var match = error.FindDescriptor(leaf.Code);
            match.Should().NotBeNull();
            match.Code.Should().Be(leaf.Code);
            match.Description.Should().Be(leaf.Message);
            match.Params.Should().BeEquivalentTo(leaf.Metadata);
        }

        error.ToErrorDescriptors().Should().BeEquivalentTo(error.Errors.Select(leaf => leaf.ToErrorDescriptor()));
    }

    [Fact]
    public void should_read_parameters_from_a_failure_and_skip_lookup_on_success()
    {
        var descriptor = new ErrorDescriptor("user:duplicate_email", "Already in use.", ("email", "a@example.org"));
        var failure = ApiResult<string>.Conflict(descriptor);
        var success = ApiResult<string>.Ok("created");

        findEmail(failure).Should().Be("a@example.org");
        findEmail(success).Should().BeNull();

        static object? findEmail(ApiResult<string> result) =>
            result.TryGetError(out var error)
                ? error.FindDescriptor("user:duplicate_email")?.Params?.GetValueOrDefault("email")
                : null;
    }

    private sealed record CustomError : ApiResultError
    {
        public override string Code => "app:custom";

        public override string Message => "Custom failure.";

        public override IReadOnlyDictionary<string, object?> Metadata =>
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["count"] = 2 };
    }
}
