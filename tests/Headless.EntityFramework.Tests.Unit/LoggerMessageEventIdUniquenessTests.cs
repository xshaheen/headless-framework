// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.EntityFramework;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// Every <see cref="LoggerMessageAttribute"/> declared in the <c>Headless.EntityFramework</c> assembly must carry a
/// unique <see cref="LoggerMessageAttribute.EventId"/> and a unique event name so structured log queries and alerts
/// never collide.
/// </summary>
public sealed class LoggerMessageEventIdUniquenessTests : TestBase
{
    [Fact]
    public void should_assign_unique_event_ids_and_names_across_headless_entity_framework_assembly()
    {
        // given
        var assembly = typeof(HeadlessDbContext).Assembly;
        var entries = assembly
            .GetTypes()
            .SelectMany(type =>
                type.GetMethods(
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly
                    )
                    .Select(method =>
                        (Type: type, Method: method, Attribute: method.GetCustomAttribute<LoggerMessageAttribute>())
                    )
                    .Where(item => item.Attribute is not null)
            )
            .Select(item =>
                (
                    Owner: $"{item.Type.Name}.{item.Method.Name}",
                    item.Attribute!.EventId,
                    EventName: string.IsNullOrEmpty(item.Attribute.EventName)
                        ? item.Method.Name
                        : item.Attribute.EventName
                )
            )
            .ToList();

        // then
        entries.Should().HaveCountGreaterThanOrEqualTo(10);

        var duplicateIds = entries
            .GroupBy(e => e.EventId)
            .Where(g => g.Skip(1).Any())
            .Select(g => $"EventId {g.Key}: {string.Join(", ", g.Select(x => x.Owner))}")
            .ToList();
        duplicateIds.Should().BeEmpty();

        var duplicateNames = entries
            .GroupBy(e => e.EventName, StringComparer.Ordinal)
            .Where(g => g.Skip(1).Any())
            .Select(g => $"EventName '{g.Key}': {string.Join(", ", g.Select(x => x.Owner))}")
            .ToList();
        duplicateNames.Should().BeEmpty();
    }
}
