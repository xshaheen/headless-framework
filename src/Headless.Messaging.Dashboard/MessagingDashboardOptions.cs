// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.Dashboard;
using Headless.Messaging.Persistence;

namespace Headless.Messaging.Dashboard;

/// <summary>
/// Settings of the Messaging module of the unified dashboard: the view and operate policies every dashboard module
/// carries, the payload policy that guards stored message headers and bodies, the name this node writes into object
/// ids, and how the module reads its stores.
/// </summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class MessagingDashboardOptions : DashboardModuleOptions, IDashboardPayloadPolicyOptions
{
    /// <summary>
    /// The canonical configuration section path for Messaging dashboard options (<c>Headless:Messaging:Dashboard</c>).
    /// </summary>
    public const string SectionPath = "Headless:Messaging:Dashboard";

    /// <summary>The id the Messaging module serves under: its URL segment, API group, and stream topic prefix.</summary>
    public const string ModuleId = "messaging";

    /// <summary>
    /// Gets or sets the host authorization policy a user must pass, beside the view policy, to read stored message
    /// headers and bodies and to search message content. When <see langword="null"/> or empty, the module's view
    /// policy applies, so every viewer reads payloads. A viewer who does not pass it still sees every message, its
    /// metadata, its correlation id, and its failure text; the message detail withholds the headers and body, and a
    /// content search is refused. Basic and API-key authentication share one credential and ignore it.
    /// </summary>
    public string? PayloadPolicy { get; set; }

    /// <summary>
    /// Gets or sets the name of this node in the ids of the objects it serves, <c>{node}~{store}~{storage id}</c>.
    /// When <see langword="null"/>, defaults to the machine name at runtime. Give every node of a deployment its own
    /// stable name, without <c>~</c> or white space, so an id copied from one node still names the node that served it.
    /// </summary>
    public string? NodeName { get; set; }

    internal string EffectiveNodeName => NodeName ?? Environment.MachineName;

    /// <summary>
    /// Gets or sets how far back each change read of a store reads again, so a row whose transaction committed after
    /// a later one is still seen. Defaults to 5 seconds. It must exceed the longest transaction that enlists an outbox
    /// write: a row committed later than this after its write is not streamed, and shows on the next read of its list.
    /// </summary>
    public TimeSpan ChangeOverlapWindow { get; set; } = MessageChangeCursor.DefaultOverlapWindow;

    /// <summary>
    /// Gets or sets the most changed rows one change read returns from one store. Defaults to 200; a larger burst is
    /// read over several polls.
    /// </summary>
    public int ChangePageSize { get; set; } = 200;

    /// <summary>
    /// Gets or sets how long the module waits for one store in a read that covers several, such as the sidebar
    /// counts. A store that has not answered by then is reported unavailable by name while the others' answers are
    /// shown. Defaults to 1.5 seconds, and must be shorter than the shell's <c>AggregationTimeout</c> (2 seconds by
    /// default): the host fails to start otherwise, because one slow store would mark the whole module stale.
    /// </summary>
    public TimeSpan StoreTimeout { get; set; } = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Gets or sets how long a content or correlation id search waits for one store. No index serves a search, so it
    /// reads every row its other filters leave; a store that has not answered by then is cancelled, and the search
    /// answers with what the other stores found and <c>incomplete</c> set. Defaults to 10 seconds, and must be under
    /// 30 seconds, the time a node waits for a search it relays to another node.
    /// </summary>
    public TimeSpan SearchTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets or sets the most messages the trace page lists for one correlation id: published messages, received
    /// generations, and scheduled deliveries together, over every store and node, oldest first. Defaults to 500; past it,
    /// the page shows the count as <c>N+</c> and links the published list searched by the id. Each store read is bounded
    /// by <see cref="StoreTimeout"/>, and each node's answer by the time halfway from <see cref="StoreTimeout"/> to the
    /// shell's <c>AggregationTimeout</c> (1.75 seconds with the defaults). Between 1 and 10,000.
    /// </summary>
    public int TraceLimit { get; set; } = 500;
}

internal sealed class MessagingDashboardOptionsValidator : AbstractValidator<MessagingDashboardOptions>
{
    /// <summary>The highest <see cref="MessagingDashboardOptions.TraceLimit"/>, which a forwarded trace read also keeps to.</summary>
    internal const int MaxTraceLimit = 10_000;

    public MessagingDashboardOptionsValidator()
    {
        // A white-space policy name passes the shell's "empty means inherit" check but names no host policy, so
        // authorization would fail on every request instead of at startup.
        RuleFor(x => x.ViewPolicy)
            .Must(static policy => string.IsNullOrEmpty(policy) || !string.IsNullOrWhiteSpace(policy))
            .WithMessage("ViewPolicy must name a host authorization policy, or be empty to use the shell's.");

        RuleFor(x => x.OperatePolicy)
            .Must(static policy => string.IsNullOrEmpty(policy) || !string.IsNullOrWhiteSpace(policy))
            .WithMessage("OperatePolicy must name a host authorization policy, or be empty to use the view policy.");

        RuleFor(x => x.PayloadPolicy)
            .Must(static policy => string.IsNullOrEmpty(policy) || !string.IsNullOrWhiteSpace(policy))
            .WithMessage("PayloadPolicy must name a host authorization policy, or be empty to use the view policy.");

        // The node name is the first part of every object id, and '~' separates the parts.
        // Null defaults to Environment.MachineName in PostConfigure; validate the effective value even on direct validation.
        RuleFor(x => x.NodeName)
            .Must(static name =>
            {
                var effective = name ?? Environment.MachineName;

                return !string.IsNullOrEmpty(effective)
                    && !effective.Any(static c => c == '~' || char.IsWhiteSpace(c) || char.IsControl(c));
            })
            .WithMessage("NodeName must be a non-empty name without '~', white space, or control characters.");

        RuleFor(x => x.ChangeOverlapWindow)
            .GreaterThanOrEqualTo(TimeSpan.Zero)
            .WithMessage("ChangeOverlapWindow must not be negative.");

        RuleFor(x => x.ChangePageSize)
            .InclusiveBetween(1, 1000)
            .WithMessage("ChangePageSize must be between 1 and 1000.");

        RuleFor(x => x.StoreTimeout).GreaterThan(TimeSpan.Zero).WithMessage("StoreTimeout must be positive.");

        RuleFor(x => x.SearchTimeout)
            .GreaterThan(TimeSpan.Zero)
            .LessThan(ForwardingClient.WriteTimeout)
            .WithMessage("SearchTimeout must be positive and under 30 seconds.");

        RuleFor(x => x.TraceLimit)
            .InclusiveBetween(1, MaxTraceLimit)
            .WithMessage("TraceLimit must be between 1 and 10000.");
    }
}
