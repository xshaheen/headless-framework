// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Idempotency;

namespace Tests;

public sealed class HttpIdempotencyErrorsTests
{
    [Fact]
    public void error_code_constants_match_descriptor_codes()
    {
        HttpIdempotencyErrors.IdempotencyKeyReused().Code.Should().Be(HttpIdempotencyErrors.Codes.IdempotencyKeyReused);
        HttpIdempotencyErrors.IdempotencyInFlight().Code.Should().Be(HttpIdempotencyErrors.Codes.IdempotencyInFlight);
        HttpIdempotencyErrors
            .IdempotencyInFlightTimeout()
            .Code.Should()
            .Be(HttpIdempotencyErrors.Codes.IdempotencyInFlightTimeout);
        HttpIdempotencyErrors
            .IdempotencyBodyTooLarge()
            .Code.Should()
            .Be(HttpIdempotencyErrors.Codes.IdempotencyBodyTooLarge);
        HttpIdempotencyErrors
            .IdempotencyKeyMalformed()
            .Code.Should()
            .Be(HttpIdempotencyErrors.Codes.IdempotencyKeyMalformed);
        HttpIdempotencyErrors
            .IdempotencyKeyRequired()
            .Code.Should()
            .Be(HttpIdempotencyErrors.Codes.IdempotencyKeyRequired);
    }

    [Fact]
    public void should_return_expected_code_when_key_reused()
    {
        var descriptor = HttpIdempotencyErrors.IdempotencyKeyReused();

        descriptor.Code.Should().Be("g:idempotency_key_reused");
    }

    [Fact]
    public void should_return_non_empty_description_when_key_reused()
    {
        var descriptor = HttpIdempotencyErrors.IdempotencyKeyReused();

        descriptor.Description.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void should_return_expected_code_when_in_flight()
    {
        var descriptor = HttpIdempotencyErrors.IdempotencyInFlight();

        descriptor.Code.Should().Be("g:idempotency_in_flight");
    }

    [Fact]
    public void should_return_non_empty_description_when_in_flight()
    {
        var descriptor = HttpIdempotencyErrors.IdempotencyInFlight();

        descriptor.Description.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void should_return_expected_code_when_in_flight_timeout()
    {
        var descriptor = HttpIdempotencyErrors.IdempotencyInFlightTimeout();

        descriptor.Code.Should().Be("g:idempotency_in_flight_timeout");
    }

    [Fact]
    public void should_return_non_empty_description_when_in_flight_timeout()
    {
        var descriptor = HttpIdempotencyErrors.IdempotencyInFlightTimeout();

        descriptor.Description.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void should_return_expected_code_when_body_too_large()
    {
        var descriptor = HttpIdempotencyErrors.IdempotencyBodyTooLarge();

        descriptor.Code.Should().Be("g:idempotency_body_too_large");
    }

    [Fact]
    public void should_return_non_empty_description_when_body_too_large()
    {
        var descriptor = HttpIdempotencyErrors.IdempotencyBodyTooLarge();

        descriptor.Description.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void should_return_expected_code_when_key_malformed()
    {
        var descriptor = HttpIdempotencyErrors.IdempotencyKeyMalformed();

        descriptor.Code.Should().Be("g:idempotency_key_malformed");
    }

    [Fact]
    public void should_return_expected_code_when_key_required()
    {
        var descriptor = HttpIdempotencyErrors.IdempotencyKeyRequired();

        descriptor.Code.Should().Be("g:idempotency_key_required");
    }

    [Fact]
    public void should_return_non_empty_description_when_key_required()
    {
        var descriptor = HttpIdempotencyErrors.IdempotencyKeyRequired();

        descriptor.Description.Should().NotBeNullOrEmpty();
    }
}
