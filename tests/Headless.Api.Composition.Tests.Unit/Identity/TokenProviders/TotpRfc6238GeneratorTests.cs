using System.ComponentModel;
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

    [Theory]
    [InlineData(-2, false)]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void should_return_step_that_generated_code_when_it_is_inside_variance(int stepOffset, bool isAccepted)
    {
        //given
        const long currentStep = 9_540_240; // 2024-06-01T12:00:00Z in 3-minute steps
        var timestep = TimeSpan.FromMinutes(3);
        var secret = "secret"u8.ToArray();
        var code = _CreateGeneratorAt(currentStep + stepOffset, timestep).GenerateCode(secret, timestep, "modifier");
        var generator = _CreateGeneratorAt(currentStep, timestep);

        //when
        var matchedStep = generator.FindMatchingTimeStep(secret, code, timestep, variance: 1, "modifier");
        var isValid = generator.ValidateCode(secret, code, timestep, variance: 1, "modifier");

        //then
        matchedStep.Should().Be(isAccepted ? currentStep + stepOffset : null);
        isValid.Should().Be(isAccepted);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void should_return_newest_step_when_code_matches_two_steps(int stepOffset)
    {
        //given - the RFC 6238 test key produces the same code for these two consecutive steps
        const long olderStep = 10_664_063;
        const long newerStep = olderStep + 1;
        const int code = 220_181;
        var timestep = TimeSpan.FromMinutes(3);
        var secret = "12345678901234567890"u8.ToArray();
        _CreateGeneratorAt(olderStep, timestep).GenerateCode(secret, timestep).Should().Be(code);
        _CreateGeneratorAt(newerStep, timestep).GenerateCode(secret, timestep).Should().Be(code);

        //when
        var matchedStep = _CreateGeneratorAt(olderStep + stepOffset, timestep)
            .FindMatchingTimeStep(secret, code, timestep, variance: 2);

        //then
        matchedStep.Should().Be(newerStep);
    }

    [Theory]
    [InlineData("other", TotpHashMode.Sha256, 0)]
    [InlineData("modifier", TotpHashMode.Sha1, 0)]
    [InlineData("modifier", TotpHashMode.Sha256, 1)]
    public void should_return_null_when_modifier_hash_mode_or_code_differs(
        string modifier,
        TotpHashMode hashMode,
        int codeDelta
    )
    {
        //given
        var timestep = TimeSpan.FromMinutes(3);
        var secret = "secret"u8.ToArray();
        var generator = _CreateGeneratorAt(9_540_240, timestep);
        var code = generator.GenerateCode(secret, timestep, "modifier", TotpHashMode.Sha256);

        //when
        var matchedStep = generator.FindMatchingTimeStep(
            secret,
            code + codeDelta,
            timestep,
            variance: 2,
            modifier,
            hashMode
        );

        //then
        matchedStep.Should().BeNull();
    }

    [Fact]
    public void should_skip_negative_steps_when_window_starts_before_unix_epoch()
    {
        //given
        var timestep = TimeSpan.FromMinutes(3);
        var secret = "secret"u8.ToArray();
        var generator = _CreateGeneratorAt(0, timestep);
        var code = generator.GenerateCode(secret, timestep);

        //when
        var matchedStep = generator.FindMatchingTimeStep(secret, code, timestep, variance: 2);

        //then
        matchedStep.Should().Be(0);
    }

    [Fact]
    public void should_throw_when_find_matching_time_step_with_invalid_arguments()
    {
        //given
        var timestep = TimeSpan.FromMinutes(3);
        var secret = "secret"u8.ToArray();
        var generator = _CreateGeneratorAt(0, timestep);

        //when
        Action nullSecret = () => generator.FindMatchingTimeStep(null!, 123456, timestep);
        Action zeroTimestep = () => generator.FindMatchingTimeStep(secret, 123456, TimeSpan.Zero);
        Action negativeVariance = () => generator.FindMatchingTimeStep(secret, 123456, timestep, variance: -1);

        //then
        nullSecret.Should().ThrowExactly<ArgumentNullException>();
        zeroTimestep.Should().ThrowExactly<ArgumentOutOfRangeException>();
        negativeVariance.Should().ThrowExactly<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_generate_and_validate_code_with_large_modifier_without_stack_overflow()
    {
        //given
        var generator = _CreateGeneratorAt(9_540_240, TimeSpan.FromMinutes(3));
        var secret = "supersecretkey"u8.ToArray();
        var timestep = TimeSpan.FromMinutes(3);
        var largeModifier = new string('a', 2 * 1024 * 1024);

        //when
        var code = generator.GenerateCode(secret, timestep, largeModifier);
        var isValid = generator.ValidateCode(secret, code, timestep, variance: 1, largeModifier);

        //then
        isValid.Should().BeTrue();
    }

    [Fact]
    public void should_throw_when_hash_mode_is_undefined()
    {
        //given
        var generator = _CreateGeneratorAt(9_540_240, TimeSpan.FromMinutes(3));
        var secret = "supersecretkey"u8.ToArray();
        var timestep = TimeSpan.FromMinutes(3);
        const TotpHashMode invalidMode = (TotpHashMode)99;

        //when
        Action generate = () => generator.GenerateCode(secret, timestep, "modifier", invalidMode);
        Action validate = () => generator.ValidateCode(secret, 123456, timestep, variance: 1, "modifier", invalidMode);
        Action find = () =>
            generator.FindMatchingTimeStep(secret, 123456, timestep, variance: 1, "modifier", invalidMode);

        //then
        generate.Should().ThrowExactly<InvalidEnumArgumentException>();
        validate.Should().ThrowExactly<InvalidEnumArgumentException>();
        find.Should().ThrowExactly<InvalidEnumArgumentException>();
    }

    [Theory]
    [InlineData(4)]
    [InlineData(1_000)]
    public void should_throw_when_variance_exceeds_maximum(int variance)
    {
        //given
        var generator = _CreateGeneratorAt(9_540_240, TimeSpan.FromMinutes(3));
        var secret = "supersecretkey"u8.ToArray();
        var timestep = TimeSpan.FromMinutes(3);

        //when
        Action validate = () => generator.ValidateCode(secret, 123456, timestep, variance);
        Action find = () => generator.FindMatchingTimeStep(secret, 123456, timestep, variance);

        //then
        validate.Should().ThrowExactly<ArgumentOutOfRangeException>();
        find.Should().ThrowExactly<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_throw_when_clock_is_before_unix_epoch()
    {
        //given
        var preEpoch = new FakeTimeProvider(new DateTimeOffset(1969, 12, 31, 23, 59, 59, TimeSpan.Zero));
        var generator = new TotpRfc6238Generator(preEpoch);
        var secret = "supersecretkey"u8.ToArray();
        var timestep = TimeSpan.FromMinutes(3);

        //when
        Action generate = () => generator.GenerateCode(secret, timestep);
        Action validate = () => generator.ValidateCode(secret, 123456, timestep);
        Action find = () => generator.FindMatchingTimeStep(secret, 123456, timestep);

        //then
        generate.Should().ThrowExactly<InvalidOperationException>();
        validate.Should().ThrowExactly<InvalidOperationException>();
        find.Should().ThrowExactly<InvalidOperationException>();
    }

    private static TotpRfc6238Generator _CreateGeneratorAt(long step, TimeSpan timestep) =>
        new(new FakeTimeProvider(DateTimeOffset.UnixEpoch + (timestep * step)));
}
