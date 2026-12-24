using Headless.Api.Identity;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Identity.TokenProviders;

public sealed class TotpRfc6238GeneratorTests
{
    [Fact]
    public void should_succeed_when_generate_and_validate_code()
    {
        //given
        var fixedTime = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(fixedTime);
        var generator = new TotpRfc6238Generator(timeProvider);
        var secret = "supersecretkey"u8.ToArray();
        var timestep = TimeSpan.FromMinutes(3);
        const int variance = 2;
        const string modifier = "user@example.com";

        //when
        var code = generator.GenerateCode(secret, timestep, modifier);

        //then
        generator.ValidateCode(secret, code, timestep, variance, modifier).Should().BeTrue();
    }

    [Fact]
    public void should_fail_when_validate_code_with_wrong_code()
    {
        //given
        var fixedTime = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(fixedTime);
        var generator = new TotpRfc6238Generator(timeProvider);
        var secret = "supersecretkey"u8.ToArray();
        var timestep = TimeSpan.FromMinutes(3);

        //when
        var result = generator.ValidateCode(secret, 123456, timestep, 2, null);

        //then
        result.Should().BeFalse();
    }

    [Fact]
    public void should_throw_when_generate_code_with_null_secret()
    {
        //given
        var fixedTime = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(fixedTime);
        var generator = new TotpRfc6238Generator(timeProvider);

        //when
        Action action = () => generator.GenerateCode(null!, TimeSpan.FromMinutes(3));

        //then
        action.Should().ThrowExactly<ArgumentNullException>();
    }

    [Fact]
    public void should_throw_when_validate_code_with_null_secret()
    {
        //given
        var fixedTime = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(fixedTime);
        var generator = new TotpRfc6238Generator(timeProvider);

        //when
        Action action = () => generator.ValidateCode(null!, 123456, TimeSpan.FromMinutes(3));

        //then
        action.Should().ThrowExactly<ArgumentNullException>();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(10)]
    public void should_succeed_when_generate_and_validate_code_with_different_timestep(int minutes)
    {
        //given
        var fixedTime = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(fixedTime);
        var generator = new TotpRfc6238Generator(timeProvider);
        var secret = "secret"u8.ToArray();
        var timestep = TimeSpan.FromMinutes(minutes);

        //when
        var code = generator.GenerateCode(secret, timestep);

        //then
        generator.ValidateCode(secret, code, timestep, 2).Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void should_behave_correctly_when_validate_code_with_different_variance(int variance)
    {
        //given
        var fixedTime = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(fixedTime);
        var generator = new TotpRfc6238Generator(timeProvider);
        var secret = "secret"u8.ToArray();
        var timestep = TimeSpan.FromMinutes(3);
        var code = generator.GenerateCode(secret, timestep);

        //when
        var result = generator.ValidateCode(secret, code, timestep, variance);

        //then
        result.Should().BeTrue();
    }

    [Fact]
    public void should_succeed_when_generate_and_validate_code_with_null_modifier()
    {
        //given
        var fixedTime = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(fixedTime);
        var generator = new TotpRfc6238Generator(timeProvider);
        var secret = "secret"u8.ToArray();
        var timestep = TimeSpan.FromMinutes(3);

        //when
        var code = generator.GenerateCode(secret, timestep, null);

        //then
        generator.ValidateCode(secret, code, timestep, 2, null).Should().BeTrue();
    }

    [Fact]
    public void should_succeed_when_generate_and_validate_code_with_empty_modifier()
    {
        //given
        var fixedTime = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(fixedTime);
        var generator = new TotpRfc6238Generator(timeProvider);
        var secret = "secret"u8.ToArray();
        var timestep = TimeSpan.FromMinutes(3);

        //when
        var code = generator.GenerateCode(secret, timestep, "");

        //then
        generator.ValidateCode(secret, code, timestep, 2, "").Should().BeTrue();
    }

    [Fact]
    public void should_fail_when_generate_and_validate_code_with_different_modifiers()
    {
        //given
        var fixedTime = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(fixedTime);
        var generator = new TotpRfc6238Generator(timeProvider);
        var secret = "secret"u8.ToArray();
        var timestep = TimeSpan.FromMinutes(3);
        var code = generator.GenerateCode(secret, timestep, "modifier1");

        //when
        var result = generator.ValidateCode(secret, code, timestep, 2, "modifier2");

        //then
        result.Should().BeFalse();
    }

    [Fact]
    public void should_succeed_within_variance_when_validate_code_at_timestep_boundary()
    {
        //given
        var baseTime = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var timestep = TimeSpan.FromMinutes(3);
        var secret = "secret"u8.ToArray();
        var timeProvider1 = new FakeTimeProvider(baseTime.Add(timestep).AddSeconds(-1));
        var generator = new TotpRfc6238Generator(timeProvider1);
        var code = generator.GenerateCode(secret, timestep);

        //when
        timeProvider1.Advance(timestep);

        //then
        generator.ValidateCode(secret, code, timestep, 1).Should().BeTrue();
    }

    [Fact]
    public void should_generate_and_validate_with_sha256()
    {
        //given
        var fixedTime = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(fixedTime);
        var generator = new TotpRfc6238Generator(timeProvider);
        var secret = "supersecretkey"u8.ToArray();
        var timestep = TimeSpan.FromMinutes(3);

        //when
        var code = generator.GenerateCode(secret, timestep, "user@example.com", TotpHashMode.Sha256);

        //then
        generator.ValidateCode(secret, code, timestep, 2, "user@example.com", TotpHashMode.Sha256).Should().BeTrue();
    }

    [Fact]
    public void should_generate_and_validate_with_sha512()
    {
        //given
        var fixedTime = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(fixedTime);
        var generator = new TotpRfc6238Generator(timeProvider);
        var secret = "supersecretkey"u8.ToArray();
        var timestep = TimeSpan.FromMinutes(3);

        //when
        var code = generator.GenerateCode(secret, timestep, "user@example.com", TotpHashMode.Sha512);

        //then
        generator.ValidateCode(secret, code, timestep, 2, "user@example.com", TotpHashMode.Sha512).Should().BeTrue();
    }

    [Fact]
    public void should_fail_validation_across_different_hash_modes()
    {
        //given
        var fixedTime = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(fixedTime);
        var generator = new TotpRfc6238Generator(timeProvider);
        var secret = "supersecretkey"u8.ToArray();
        var timestep = TimeSpan.FromMinutes(3);
        var code = generator.GenerateCode(secret, timestep, "user@example.com", TotpHashMode.Sha1);

        //when
        var resultSha256 = generator.ValidateCode(secret, code, timestep, 2, "user@example.com", TotpHashMode.Sha256);
        var resultSha512 = generator.ValidateCode(secret, code, timestep, 2, "user@example.com", TotpHashMode.Sha512);

        //then
        resultSha256.Should().BeFalse();
        resultSha512.Should().BeFalse();
    }
}
