// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Mvc;

namespace Tests;

public sealed class RequestEnumValueTests : TestBase
{
    [Fact]
    public void should_descend_into_form_type_whose_static_try_parse_does_not_match_asp_net_core_signature()
    {
        var method = typeof(RequestEnumValueTests).GetMethod(
            nameof(_WrongTryParseHandler),
            BindingFlags.NonPublic | BindingFlags.Static
        )!;

        var values = RequestEnumValue.Collect(method, pattern: null, httpMethods: ["POST"]);

        values
            .Should()
            .ContainSingle(v =>
                v.Source == RequestEnumSource.Form && v.Name == "Status" && v.EnumType == typeof(SampleEnum)
            );
    }

    [Fact]
    public void should_descend_into_form_type_implementing_iparsable_of_a_different_type()
    {
        var method = typeof(RequestEnumValueTests).GetMethod(
            nameof(_WrongIParsableHandler),
            BindingFlags.NonPublic | BindingFlags.Static
        )!;

        var values = RequestEnumValue.Collect(method, pattern: null, httpMethods: ["POST"]);

        values
            .Should()
            .ContainSingle(v =>
                v.Source == RequestEnumSource.Form && v.Name == "Status" && v.EnumType == typeof(SampleEnum)
            );
    }

    [Fact]
    public void should_treat_type_implementing_iparsable_of_self_explicitly_as_simple()
    {
        var method = typeof(RequestEnumValueTests).GetMethod(
            nameof(_ExplicitIParsableHandler),
            BindingFlags.NonPublic | BindingFlags.Static
        )!;

        var values = RequestEnumValue.Collect(method, pattern: null, httpMethods: ["POST"]);

        values.Should().BeEmpty();
    }

    [Fact]
    public void should_treat_type_with_valid_public_static_try_parse_as_simple()
    {
        var method = typeof(RequestEnumValueTests).GetMethod(
            nameof(_ValidTryParseHandler),
            BindingFlags.NonPublic | BindingFlags.Static
        )!;

        var values = RequestEnumValue.Collect(method, pattern: null, httpMethods: ["POST"]);

        values.Should().BeEmpty();
    }

    [Fact]
    public void should_not_treat_interface_with_abstract_static_try_parse_as_simple()
    {
        var method = typeof(RequestEnumValueTests).GetMethod(
            nameof(_AbstractInterfaceTryParseHandler),
            BindingFlags.NonPublic | BindingFlags.Static
        )!;

        var values = RequestEnumValue.Collect(method, pattern: null, httpMethods: ["POST"]);

        values
            .Should()
            .ContainSingle(v =>
                v.Source == RequestEnumSource.Form && v.Name == "Status" && v.EnumType == typeof(SampleEnum)
            );
    }

    private static void _WrongTryParseHandler([FromForm] FormWithWrongTryParse form) => _ = form;

    private static void _WrongIParsableHandler([FromForm] FormImplementingOtherIParsable form) => _ = form;

    private static void _ExplicitIParsableHandler([FromForm] ExplicitSelfParsable form) => _ = form;

    private static void _ValidTryParseHandler([FromForm] ValidTryParseForm form) => _ = form;

    private static void _AbstractInterfaceTryParseHandler([FromForm] IFormWithAbstractTryParse form) => _ = form;

    private enum SampleEnum
    {
        None = 0,
        Active = 1,
    }

    private sealed class FormWithWrongTryParse
    {
        public SampleEnum Status { get; set; }

        public static bool TryParse(int value) => value > 0;
    }

    private sealed class OtherParsable : IParsable<OtherParsable>
    {
        public static OtherParsable Parse(string s, IFormatProvider? provider) => new();

        public static bool TryParse(
            [NotNullWhen(true)] string? s,
            IFormatProvider? provider,
            [MaybeNullWhen(false)] out OtherParsable result
        )
        {
            result = new();
            return true;
        }
    }

#pragma warning disable CA2260 // Deliberate: verifies RequestEnumValue ignores IParsable<TOther> where TOther != self.
    private sealed class FormImplementingOtherIParsable : IParsable<OtherParsable>
#pragma warning restore CA2260
    {
        public SampleEnum Status { get; set; }

        public static OtherParsable Parse(string s, IFormatProvider? provider) => new();

        public static bool TryParse(
            [NotNullWhen(true)] string? s,
            IFormatProvider? provider,
            [MaybeNullWhen(false)] out OtherParsable result
        )
        {
            result = new();
            return true;
        }
    }

    private sealed class ExplicitSelfParsable : IParsable<ExplicitSelfParsable>
    {
        public SampleEnum Status { get; set; }

        static ExplicitSelfParsable IParsable<ExplicitSelfParsable>.Parse(string s, IFormatProvider? provider) => new();

        static bool IParsable<ExplicitSelfParsable>.TryParse(
            [NotNullWhen(true)] string? s,
            IFormatProvider? provider,
            [MaybeNullWhen(false)] out ExplicitSelfParsable result
        )
        {
            result = new();
            return true;
        }
    }

    private sealed class ValidTryParseForm
    {
        public SampleEnum Status { get; set; }

        public static bool TryParse(string? s, out ValidTryParseForm result)
        {
            result = new();
            return s is not null;
        }
    }

    private interface IFormWithAbstractTryParse
    {
        SampleEnum Status { get; set; }

        static abstract bool TryParse(string? s, out IFormWithAbstractTryParse result);
    }
}
