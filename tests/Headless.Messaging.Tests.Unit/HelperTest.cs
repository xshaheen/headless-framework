using System.Reflection;
using Headless.Messaging;
using Headless.Messaging.Internal;

namespace Tests;

public sealed class HelperTest
{
    [Fact]
    public void is_controller_test()
    {
        // given
        var typeInfo = typeof(HomeController).GetTypeInfo();

        // when
        var result = ControllerTypeDetector.IsController(typeInfo);

        // then
        result.Should().BeTrue();
    }

    [Fact]
    public void is_controller_abstract_test()
    {
        // given
        var typeInfo = typeof(AbstractController).GetTypeInfo();

        // when
        var result = ControllerTypeDetector.IsController(typeInfo);

        // then
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData(typeof(string))]
    [InlineData(typeof(decimal))]
    [InlineData(typeof(DateTime))]
    [InlineData(typeof(DateTimeOffset))]
    [InlineData(typeof(Guid))]
    [InlineData(typeof(TimeSpan))]
    [InlineData(typeof(Uri))]
    public void is_simple_type_test(Type type)
    {
        // when
        var result = RuntimeTypeInspection.IsComplexType(type);

        // then
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData(typeof(HomeController))]
    [InlineData(typeof(Exception))]
    public void is_complex_type_test(Type type)
    {
        // when
        var result = RuntimeTypeInspection.IsComplexType(type);

        // then
        result.Should().BeTrue();
    }

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("10.255.255.255")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("192.168.255.255")]
    public void should_return_true_when_ip_is_private(string ipAddress)
    {
        HostIdentity.IsInnerIp(ipAddress).Should().BeTrue();
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.0")]
    [InlineData("192.167.1.1")]
    [InlineData("11.0.0.0")]
    public void should_return_false_when_ip_is_public(string ipAddress)
    {
        HostIdentity.IsInnerIp(ipAddress).Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("999.999.999.999")]
    [InlineData("10.0.0")]
    [InlineData("10.0.0.0.0")]
    [InlineData("::1")]
    [InlineData("2001:db8::1")]
    public void should_return_false_when_ip_is_invalid(string ipAddress)
    {
        HostIdentity.IsInnerIp(ipAddress).Should().BeFalse();
    }
}

public sealed class HomeController;

public abstract class AbstractController;
