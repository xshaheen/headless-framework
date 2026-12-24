// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Idempotency;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class AsyncLocalIdempotencyAdmissionAccessorTests : TestBase
{
    [Fact]
    public void should_scope_and_restore_nested_admissions_with_idempotent_dispose()
    {
        var accessor = AsyncLocalIdempotencyAdmissionAccessor.Instance;
        var outerAdmission = IdempotentAdmission.Admitted(
            new IdempotencyKey("t1", "outer"),
            IdempotencyFingerprint.Compute("outer"),
            generation: 1,
            leaseExpiresAt: new DateTimeOffset(2026, 10, 8, 12, 5, 0, TimeSpan.Zero),
            isTakeover: false,
            retention: TimeSpan.FromHours(1)
        );
        var innerAdmission = IdempotentAdmission.Admitted(
            new IdempotencyKey("t1", "inner"),
            IdempotencyFingerprint.Compute("inner"),
            generation: 2,
            leaseExpiresAt: new DateTimeOffset(2026, 10, 8, 12, 10, 0, TimeSpan.Zero),
            isTakeover: false,
            retention: TimeSpan.FromHours(1)
        );

        accessor.Admission.Should().BeNull();

        using (var outer = accessor.Change(outerAdmission))
        {
            accessor.Admission.Should().BeSameAs(outerAdmission);

            var inner = accessor.Change(innerAdmission);
            accessor.Admission.Should().BeSameAs(innerAdmission);

            inner.Dispose();
            accessor.Admission.Should().BeSameAs(outerAdmission);

            // Second dispose is a no-op and does not clobber outer scope.
            using (accessor.Change(null))
            {
                accessor.Admission.Should().BeNull();
                inner.Dispose();
                accessor.Admission.Should().BeNull();
            }

            accessor.Admission.Should().BeSameAs(outerAdmission);
            outer.Dispose();
            accessor.Admission.Should().BeNull();
        }

        accessor.Admission.Should().BeNull();
    }

    [Fact]
    public void should_register_async_local_admission_accessor_from_add_headless_idempotency()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessIdempotency(setup => setup.RegisterExtension(new FakeProvider()));

        using var provider = services.BuildServiceProvider();
        provider
            .GetRequiredService<IIdempotencyAdmissionAccessor>()
            .Should()
            .BeSameAs(AsyncLocalIdempotencyAdmissionAccessor.Instance);
    }

    private sealed class FakeProvider : IIdempotencyProviderOptionsExtension
    {
        public void AddServices(IServiceCollection services) { }
    }
}
