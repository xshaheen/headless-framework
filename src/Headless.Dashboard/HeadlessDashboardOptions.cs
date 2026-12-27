// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Dashboard;

/// <summary>
/// The dashboard shell's settings: where it is served, how it links to the host's tracing, which sources its Content
/// Security Policy adds, the host's contribution overrides, how long it waits for each module, and how often its live
/// stream reads changes and sends heartbeats.
/// </summary>
/// <remarks>
/// Set them through <see cref="HeadlessDashboardSetupBuilder"/> inside <c>AddHeadlessDashboard</c>. They are validated
/// when the host starts.
/// </remarks>
[PublicAPI]
public sealed class HeadlessDashboardOptions
{
    /// <summary>The default <see cref="BasePath"/>: <c>/headless</c>.</summary>
    public const string DefaultBasePath = "/headless";

    /// <summary>
    /// Gets or sets the path under the host's <c>PathBase</c> at which the dashboard is served, normalized to start
    /// with <c>/</c> and drop one trailing <c>/</c>. Defaults to <see cref="DefaultBasePath"/>. The root is refused,
    /// because the dashboard's client route would answer every unmatched GET in the host. Empty segments (<c>//</c>),
    /// dot segments (<c>.</c> or <c>..</c>), white space, control characters, and <c>{</c>, <c>}</c>, <c>?</c>,
    /// <c>#</c>, <c>%</c>, or <c>\</c> are also refused.
    /// </summary>
    public string BasePath { get; set; } = DefaultBasePath;

    /// <summary>
    /// Gets or sets the link to the host's tracing tool, an absolute <c>http</c> or <c>https</c> URL with
    /// <c>{traceId}</c> where the W3C trace id goes, such as <c>https://apm.example/trace/{traceId}</c>. When
    /// <see langword="null"/> or empty, the dashboard offers no <c>Open in tracing tool</c> link.
    /// </summary>
    public string? TraceLinkTemplate { get; set; }

    /// <summary>Gets or sets the sources the host adds to the dashboard's Content Security Policy.</summary>
    public DashboardContentSecurityPolicy ContentSecurityPolicy { get; set; } = new();

    /// <summary>Gets or sets the host's overrides of module contributions by id.</summary>
    public ContributionOverrides Contributions { get; set; } = new();

    /// <summary>
    /// Gets or sets how long Needs you, Overview, id lookup, and related objects wait for each module. A module that
    /// has not answered by then, or that fails, shows as <c>Stale</c> while the other modules' answers are still
    /// served. Defaults to 2 seconds; must be positive and at most 49.71 days (the .NET timer limit).
    /// </summary>
    public TimeSpan AggregationTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Gets or sets how often each node reads every module's changes from the module's store while the node has a
    /// live stream open, so a change made through another node reaches this node's streams within this interval plus
    /// one second. Each read is one query per module per node, and none runs while no stream is open. Defaults to
    /// 2 seconds; must be positive and at most 49.71 days (the .NET timer limit).
    /// </summary>
    public TimeSpan ChangePollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Gets or sets how often an open live stream sends a <c>heartbeat</c> event. The page marks the stream
    /// <c>Stale</c> after 5 seconds without an event, so the interval must be shorter than that. Defaults to 2 seconds.
    /// </summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Gets or sets how this node calls the other nodes service discovery lists, and how it admits their calls.
    /// Forwarding is off until a key or a policy is set.
    /// </summary>
    public DashboardForwardingOptions Forwarding { get; set; } = new();

    /// <summary>The authentication mode the builder chose, so validation can refuse settings that mode cannot honor.</summary>
    internal DashboardAuthenticationMode? AuthMode { get; set; }
}

/// <summary>Validates <see cref="HeadlessDashboardOptions"/> when the host starts.</summary>
internal sealed class HeadlessDashboardOptionsValidator : AbstractValidator<HeadlessDashboardOptions>
{
    private const string _SampleTraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    // The longest delay a .NET timer accepts (uint.MaxValue - 1 ms, ~49.71 days).
    private static readonly TimeSpan _MaxTimerInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    public HeadlessDashboardOptionsValidator()
    {
        RuleFor(x => x.BasePath)
            .Cascade(CascadeMode.Stop)
            .Must(static path => path is not (null or "" or "/"))
            .WithMessage(
                "BasePath cannot be the root path, because the dashboard's client route would answer every unmatched "
                    + "GET in the host. Use a path such as \"/headless\"."
            )
            .Must(static path => IsValidBasePath(path!))
            .WithMessage(static options =>
                $"BasePath '{options.BasePath}' is not a valid URL base path. It must start with '/', and empty "
                + "segments ('//' or a trailing '/'), dot segments ('.' or '..'), white space, control characters, "
                + "and '{', '}', '?', '#', '%', or '\\' are not allowed."
            );

        RuleFor(x => x.TraceLinkTemplate)
            .Cascade(CascadeMode.Stop)
            .Must(static template => template!.Contains("{traceId}", StringComparison.Ordinal))
            .WithMessage("TraceLinkTemplate must contain {traceId} where the trace id goes.")
            .Must(static template => _IsValidTraceLinkTemplate(template!))
            .WithMessage(static options =>
                $"TraceLinkTemplate '{options.TraceLinkTemplate}' must be an absolute http or https URL with "
                + "{traceId} where the trace id goes, such as \"https://apm.example/trace/{traceId}\"."
            )
            .When(static x => !string.IsNullOrEmpty(x.TraceLinkTemplate));

        RuleFor(x => x.AggregationTimeout)
            .GreaterThan(TimeSpan.Zero)
            .WithMessage("AggregationTimeout must be positive, such as 2 seconds.")
            .LessThanOrEqualTo(_MaxTimerInterval)
            .WithMessage("AggregationTimeout must be at most 49.71 days (the maximum duration a .NET timer accepts).");

        RuleFor(x => x.ChangePollInterval)
            .GreaterThan(TimeSpan.Zero)
            .WithMessage("ChangePollInterval must be positive, such as 2 seconds.")
            .LessThanOrEqualTo(_MaxTimerInterval)
            .WithMessage("ChangePollInterval must be at most 49.71 days (the maximum duration a .NET timer accepts).");

        const string heartbeatMessage =
            "HeartbeatInterval must be positive and shorter than 5 seconds, because the page marks a stream that "
            + "sends nothing for 5 seconds as Stale. Use 2 seconds.";

        RuleFor(x => x.HeartbeatInterval)
            .GreaterThan(TimeSpan.Zero)
            .WithMessage(heartbeatMessage)
            .LessThan(TimeSpan.FromSeconds(5))
            .WithMessage(heartbeatMessage);

        RuleFor(x => x.ContentSecurityPolicy).NotNull();
        RuleFor(x => x.Contributions).NotNull();
        RuleFor(x => x.Forwarding).NotNull().SetValidator(new DashboardForwardingOptionsValidator());
    }

    internal static bool IsValidBasePath(string path)
    {
        if (path.Length < 2 || path[0] != '/')
        {
            return false;
        }

        foreach (var ch in path)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch) || ch is '{' or '}' or '?' or '#' or '%' or '\\')
            {
                return false;
            }
        }

        foreach (var segment in path[1..].Split('/'))
        {
            if (segment is "" or "." or "..")
            {
                return false;
            }
        }

        return true;
    }

    private static bool _IsValidTraceLinkTemplate(string template)
    {
        foreach (var ch in template)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                return false;
            }
        }

        var substituted = template.Replace("{traceId}", _SampleTraceId, StringComparison.Ordinal);

        return Uri.TryCreate(substituted, UriKind.Absolute, out var uri)
            && (
                string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            );
    }
}
