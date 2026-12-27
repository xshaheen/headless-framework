// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;

namespace Tests.Runtime;

public sealed class RuntimeTypeInspectionTests : TestBase
{
    [Fact]
    public void should_detect_field_declared_on_base_type_and_direct_type()
    {
        RuntimeTypeInspection.DeclaresFieldOfType<IBus>(typeof(DirectBusContext)).Should().BeTrue();
        RuntimeTypeInspection.DeclaresFieldOfType<IBus>(typeof(DerivedFromPrivateBaseBusContext)).Should().BeTrue();
        RuntimeTypeInspection.DeclaresFieldOfType<IQueue>(typeof(DerivedFromPrimaryCtorQueueContext)).Should().BeTrue();
        RuntimeTypeInspection.DeclaresFieldOfType<IBus>(typeof(DerivedFromPrimaryCtorQueueContext)).Should().BeFalse();
        RuntimeTypeInspection.DeclaresFieldOfType<IBus>(typeof(PlainContext)).Should().BeFalse();
    }

    private sealed class DirectBusContext(IBus bus)
    {
        public IBus Bus { get; } = bus;
    }

    private abstract class PrivateBaseBusContext(IBus? bus = null)
    {
        private readonly IBus? _bus = bus;

        protected IBus? GetBus() => _bus;
    }

    private sealed class DerivedFromPrivateBaseBusContext : PrivateBaseBusContext;

    private abstract class PrimaryCtorQueueContext(IQueue queue)
    {
        public IQueue Queue => queue;
    }

    private sealed class DerivedFromPrimaryCtorQueueContext(IQueue queue) : PrimaryCtorQueueContext(queue);

    private sealed class PlainContext;
}
