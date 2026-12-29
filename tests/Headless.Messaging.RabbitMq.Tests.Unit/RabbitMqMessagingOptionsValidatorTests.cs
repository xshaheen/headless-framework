// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.RabbitMq;
using Headless.Testing.Tests;

namespace Tests;

public sealed class RabbitMqMessagingOptionsValidatorTests : TestBase
{
    private readonly RabbitMqMessagingOptionsValidator _validator = new();

    [Fact]
    public void should_pass_validation_with_valid_options()
    {
        // given
        var options = new RabbitMqMessagingOptions
        {
            HostName = "localhost",
            Port = 5672,
            UserName = "myapp_user",
            Password = "secure_password",
            VirtualHost = "/",
            ExchangeName = "test-exchange",
        };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void should_pass_validation_with_default_port()
    {
        // given
        var options = new RabbitMqMessagingOptions
        {
            HostName = "localhost",
            Port = -1,
            UserName = "myapp_user",
            Password = "secure_password",
            VirtualHost = "/",
            ExchangeName = "test-exchange",
        };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_fail_validation_when_channel_pool_size_is_not_positive(int size)
    {
        // given
        var options = new RabbitMqMessagingOptions
        {
            HostName = "localhost",
            UserName = "myapp_user",
            Password = "secure_password",
            ChannelPoolSize = size,
        };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.PropertyName == nameof(RabbitMqMessagingOptions.ChannelPoolSize));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void should_fail_validation_when_hostname_is_null_or_whitespace(string? hostName)
    {
        // given
        var options = new RabbitMqMessagingOptions
        {
            HostName = hostName!,
            Port = 5672,
            UserName = "myapp_user",
            Password = "secure_password",
            VirtualHost = "/",
            ExchangeName = "test-exchange",
        };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("HostName is required"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    [InlineData(65536)]
    [InlineData(100000)]
    public void should_fail_validation_when_port_is_out_of_range(int port)
    {
        // given
        var options = new RabbitMqMessagingOptions
        {
            HostName = "localhost",
            Port = port,
            UserName = "myapp_user",
            Password = "secure_password",
            VirtualHost = "/",
            ExchangeName = "test-exchange",
        };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("Port must be -1"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5672)]
    [InlineData(65535)]
    public void should_pass_validation_when_port_is_in_valid_range(int port)
    {
        // given
        var options = new RabbitMqMessagingOptions
        {
            HostName = "localhost",
            Port = port,
            UserName = "myapp_user",
            Password = "secure_password",
            VirtualHost = "/",
            ExchangeName = "test-exchange",
        };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void should_fail_validation_when_virtualhost_is_null_or_whitespace(string? virtualHost)
    {
        // given
        var options = new RabbitMqMessagingOptions
        {
            HostName = "localhost",
            Port = 5672,
            UserName = "myapp_user",
            Password = "secure_password",
            VirtualHost = virtualHost!,
            ExchangeName = "test-exchange",
        };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("VirtualHost is required"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void should_fail_validation_when_exchangename_is_null_or_whitespace(string? exchangeName)
    {
        // given
        var options = new RabbitMqMessagingOptions
        {
            HostName = "localhost",
            Port = 5672,
            UserName = "myapp_user",
            Password = "secure_password",
            VirtualHost = "/",
            ExchangeName = exchangeName!,
        };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("ExchangeName is required"));
    }

    [Fact]
    public void should_fail_validation_when_exchangename_has_invalid_format()
    {
        // given
        var options = new RabbitMqMessagingOptions
        {
            HostName = "localhost",
            Port = 5672,
            UserName = "myapp_user",
            Password = "secure_password",
            VirtualHost = "/",
            ExchangeName = "invalid exchange name",
        };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("Invalid ExchangeName"));
    }

    [Fact]
    public void should_fail_validation_when_exchangename_exceeds_max_length()
    {
        // given
        var options = new RabbitMqMessagingOptions
        {
            HostName = "localhost",
            Port = 5672,
            UserName = "myapp_user",
            Password = "secure_password",
            VirtualHost = "/",
            ExchangeName = new string('a', 256),
        };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("Invalid ExchangeName"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void should_fail_validation_when_username_is_null_or_whitespace(string? userName)
    {
        // given
        var options = new RabbitMqMessagingOptions
        {
            HostName = "localhost",
            Port = 5672,
            UserName = userName!,
            Password = "secure_password",
            VirtualHost = "/",
            ExchangeName = "test-exchange",
        };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("UserName is required"));
    }

    [Theory]
    [InlineData("guest")]
    [InlineData("GUEST")]
    [InlineData("Guest")]
    public void should_fail_validation_when_username_is_guest(string userName)
    {
        // given
        var options = new RabbitMqMessagingOptions
        {
            HostName = "localhost",
            Port = 5672,
            UserName = userName,
            Password = "secure_password",
            VirtualHost = "/",
            ExchangeName = "test-exchange",
        };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("UserName cannot be 'guest'"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void should_fail_validation_when_password_is_null_or_whitespace(string? password)
    {
        // given
        var options = new RabbitMqMessagingOptions
        {
            HostName = "localhost",
            Port = 5672,
            UserName = "myapp_user",
            Password = password!,
            VirtualHost = "/",
            ExchangeName = "test-exchange",
        };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("Password is required"));
    }

    [Theory]
    [InlineData("guest")]
    [InlineData("GUEST")]
    [InlineData("Guest")]
    public void should_fail_validation_when_password_is_guest(string password)
    {
        // given
        var options = new RabbitMqMessagingOptions
        {
            HostName = "localhost",
            Port = 5672,
            UserName = "myapp_user",
            Password = password,
            VirtualHost = "/",
            ExchangeName = "test-exchange",
        };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("Password cannot be 'guest'"));
    }

    [Fact]
    public void should_confirm_publishes_and_provision_topology_by_default()
    {
        var options = _CreateValidOptions();

        options.PublishConfirms.Should().BeTrue();
        options.QueueArguments.EnableDeadLettering.Should().BeFalse();
        options.QueueArguments.DeliveryLimit.Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_fail_validation_when_delivery_limit_is_not_positive(int deliveryLimit)
    {
        var options = _CreateValidOptions();
        options.QueueArguments.QueueType = "quorum";
        options.QueueArguments.DeliveryLimit = deliveryLimit;

        var result = _validator.Validate(options);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("greater than 0", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("classic")]
    public void should_fail_validation_when_delivery_limit_is_set_on_a_non_quorum_queue(string? queueType)
    {
        var options = _CreateValidOptions();
        options.QueueArguments.QueueType = queueType;
        options.QueueArguments.DeliveryLimit = 5;

        var result = _validator.Validate(options);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("quorum", StringComparison.Ordinal));
    }

    [Fact]
    public void should_pass_validation_with_delivery_limit_on_a_quorum_queue()
    {
        var options = _CreateValidOptions();
        options.QueueArguments.QueueType = "quorum";
        options.QueueArguments.DeliveryLimit = 5;
        options.QueueArguments.EnableDeadLettering = true;

        _validator.Validate(options).IsValid.Should().BeTrue();
    }

    public static readonly TheoryData<TimeSpan, bool> MessageLifetimes = new()
    {
        { TimeSpan.FromTicks(-1), false },
        { TimeSpan.Zero, true },
        { TimeSpan.FromDays(3650), true },
        { TimeSpan.FromDays(3650) + TimeSpan.FromMilliseconds(1), false },
    };

    [Theory]
    [MemberData(nameof(MessageLifetimes))]
    public void should_accept_message_lifetime_only_when_the_broker_accepts_it(TimeSpan lifetime, bool valid)
    {
        var options = _CreateValidOptions();
        options.QueueArguments.MessageLifetime = lifetime;

        var result = _validator.Validate(options);

        result.IsValid.Should().Be(valid);
    }

    [Fact]
    public void should_fail_validation_when_queue_arguments_is_null()
    {
        var options = _CreateValidOptions();
        options.QueueArguments = null!;

        var result = _validator.Validate(options);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName == nameof(RabbitMqMessagingOptions.QueueArguments));
    }

    [Theory]
    [InlineData(245, true)]
    [InlineData(246, false)]
    public void should_validate_exchange_name_leaves_room_for_derived_suffixes(int length, bool valid)
    {
        var options = _CreateValidOptions();
        options.ExchangeName = new string('a', length);

        var result = _validator.Validate(options);

        result.IsValid.Should().Be(valid);
    }

    private static RabbitMqMessagingOptions _CreateValidOptions()
    {
        return new RabbitMqMessagingOptions
        {
            HostName = "localhost",
            UserName = "myapp_user",
            Password = "secure_password",
        };
    }
}
