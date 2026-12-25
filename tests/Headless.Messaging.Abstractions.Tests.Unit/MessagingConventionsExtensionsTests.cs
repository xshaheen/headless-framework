// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Tests;

public sealed class MessagingConventionsExtensionsTests
{
    [Fact]
    public void should_mutate_conventions_and_return_same_instance_when_use_kebab_case_topics()
    {
        // given
        var conventions = new MessagingConventions();

        // when
        var result = conventions.UseKebabCaseMessageNames();

        // then
        result.Should().BeSameAs(conventions);
        conventions.MessageNaming.Should().Be(MessageNamingConvention.KebabCase);
    }

    [Fact]
    public void should_mutate_conventions_and_return_same_instance_when_use_type_name_topics()
    {
        // given
        var conventions = new MessagingConventions { MessageNaming = MessageNamingConvention.KebabCase };

        // when
        var result = conventions.UseTypeNameMessageNames();

        // then
        result.Should().BeSameAs(conventions);
        conventions.MessageNaming.Should().Be(MessageNamingConvention.TypeName);
    }

    [Fact]
    public void should_mutate_only_the_suffix_when_with_message_name_suffix()
    {
        // given
        var conventions = new MessagingConventions
        {
            MessageNaming = MessageNamingConvention.TypeName,
            MessageNameSuffix = ".old",
        };

        // when
        conventions.WithMessageNameSuffix(".new");

        // then
        conventions.MessageNaming.Should().Be(MessageNamingConvention.TypeName);
        conventions.MessageNameSuffix.Should().Be(".new");
    }

    [Fact]
    public void should_support_chaining_without_resetting_prior_values_when_extension_helpers()
    {
        // given
        var conventions = new MessagingConventions();

        // when
        var result = conventions.UseKebabCaseMessageNames().WithMessageNameSuffix(".v1");

        // then
        result.Should().BeSameAs(conventions);
        conventions.MessageNaming.Should().Be(MessageNamingConvention.KebabCase);
        conventions.MessageNameSuffix.Should().Be(".v1");
    }
}
