// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Dashboard;
using Headless.HtmlRendering;

namespace Headless.DevInbox.Dashboard.Internal;

/// <summary>
/// Immutable per-host catalog of developer-registered Razor template previews and the <see cref="IHtmlRenderer"/>
/// that renders them.
/// </summary>
internal sealed class DevInboxTemplateRegistry
{
    internal const string MissingRendererMessage =
        "Dev inbox template previews (AddDevInboxTemplates) require IHtmlRenderer. Call AddHeadlessHtmlRendering() "
        + "from Headless.HtmlRendering to register the Razor HTML renderer.";

    private static readonly IReadOnlyList<DevInboxTemplateCultureEntry> _BuiltInCultures =
    [
        DevInboxTemplateCultureEntry.Create(
            new DevInboxTemplateCulture { Culture = "en-US", Label = "English (en-US)" }
        ),
        DevInboxTemplateCultureEntry.Create(
            new DevInboxTemplateCulture { Culture = "ar-EG", Label = "Arabic (ar-EG)" }
        ),
    ];

    private readonly IHtmlRenderer? _renderer;
    private readonly Dictionary<string, DevInboxTemplateDefinition> _byId;

    public DevInboxTemplateRegistry(IEnumerable<DevInboxTemplateRegistration> registrations, IHtmlRenderer? renderer)
    {
        Argument.IsNotNull(registrations);

        var defaultCultures = new List<DevInboxTemplateCultureEntry>();
        var defaultCultureKeys = new HashSet<string>(StringComparer.Ordinal);
        var rawTemplates = new List<DevInboxTemplateDefinition>();

        foreach (var registration in registrations)
        {
            foreach (var culture in registration.DefaultCultures)
            {
                if (defaultCultureKeys.Add(culture.Key))
                {
                    defaultCultures.Add(culture);
                }
            }

            rawTemplates.AddRange(registration.Templates);
        }

        var effectiveDefaults = defaultCultures.Count > 0 ? defaultCultures : _BuiltInCultures;
        var resolved = new List<DevInboxTemplateDefinition>(rawTemplates.Count);
        var byId = new Dictionary<string, DevInboxTemplateDefinition>(rawTemplates.Count, StringComparer.Ordinal);

        foreach (var template in rawTemplates)
        {
            var effective = template.WithEffectiveCultures(effectiveDefaults);

            if (!byId.TryAdd(effective.Id, effective))
            {
                throw new InvalidOperationException(
                    $"Duplicate Dev inbox template preview id '{effective.Id}'. Each registered template must have a unique id."
                );
            }

            resolved.Add(effective);
        }

        if (resolved.Count > 0 && renderer is null)
        {
            throw new InvalidOperationException(MissingRendererMessage);
        }

        _renderer = renderer;
        _byId = byId;
        All = resolved;
    }

    public IReadOnlyList<DevInboxTemplateDefinition> All { get; }

    public bool IsConfigured => All.Count > 0;

    public int Count => All.Count;

    public DevInboxTemplateDefinition? Find(string id) => _byId.GetValueOrDefault(id);

    public IReadOnlyList<DevInboxTemplateDefinition> Search(string? search)
    {
        if (string.IsNullOrWhiteSpace(search))
        {
            return All;
        }

        var trimmed = search.Trim();

        return [.. All.Where(template => template.MatchesSearch(trimmed))];
    }

    public ValueTask<DevInboxRenderedTemplate> RenderAsync(
        DevInboxTemplateDefinition template,
        DevInboxTemplateSampleEntry sample,
        DevInboxTemplateCultureEntry culture,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(template);
        Argument.IsNotNull(sample);
        Argument.IsNotNull(culture);
        Argument.IsNotNull(services);

        var renderer = _renderer ?? throw new InvalidOperationException(MissingRendererMessage);
        var context = new DevInboxTemplateContext
        {
            Services = services,
            Culture = culture.Culture,
            UiCulture = culture.UiCulture,
            RenderOptions = culture.RenderOptions,
        };

        return sample.RenderAsync(renderer, context, cancellationToken);
    }

    internal static (string? TextBody, string? PlainTextSource) ResolvePlainText(
        string html,
        bool hasCustomPlainText,
        string? customPlainText,
        HtmlPlainTextOptions? plainTextOptions
    )
    {
        if (hasCustomPlainText)
        {
            return (customPlainText, customPlainText is null ? null : DevInboxPlainTextSources.Custom);
        }

        if (string.IsNullOrEmpty(html))
        {
            return (null, null);
        }

        var derived = HtmlPlainText.Convert(html, plainTextOptions);

        return derived.Length > 0 ? (derived, DevInboxPlainTextSources.Derived) : (null, null);
    }
}

internal static class DevInboxPlainTextSources
{
    public const string Custom = "custom";
    public const string Derived = "derived";
}

/// <summary>One <c>AddDevInboxTemplates</c> contribution collected from DI.</summary>
internal sealed record DevInboxTemplateRegistration(
    IReadOnlyList<DevInboxTemplateDefinition> Templates,
    IReadOnlyList<DevInboxTemplateCultureEntry> DefaultCultures
);

/// <summary>The rendered output of a single template sample in one culture.</summary>
internal sealed record DevInboxRenderedTemplate(
    string Html,
    string? Subject,
    string? TextBody,
    string? PlainTextSource
);

/// <summary>A validated, normalized culture preset offered in the Templates preview switcher.</summary>
internal sealed class DevInboxTemplateCultureEntry
{
    public required string Key { get; init; }

    public required string Label { get; init; }

    public required CultureInfo Culture { get; init; }

    public required CultureInfo UiCulture { get; init; }

    public required string Direction { get; init; }

    public required HtmlRenderOptions RenderOptions { get; init; }

    public static DevInboxTemplateCultureEntry Create(DevInboxTemplateCulture preset)
    {
        Argument.IsNotNull(preset);
        Argument.IsNotNullOrWhiteSpace(preset.Culture, nameof(preset));

        var cultureName = preset.Culture.Trim();

        if (!CultureHelper.IsValidCultureCode(cultureName))
        {
            throw new ArgumentException($"'{preset.Culture}' is not a valid culture code.", nameof(preset));
        }

        string? uiCultureName = null;

        if (preset.UiCulture is not null)
        {
            Argument.IsNotNullOrWhiteSpace(preset.UiCulture, nameof(preset));
            uiCultureName = preset.UiCulture.Trim();

            if (!CultureHelper.IsValidCultureCode(uiCultureName))
            {
                throw new ArgumentException($"'{preset.UiCulture}' is not a valid culture code.", nameof(preset));
            }
        }

        var cultureInfo = CultureInfo.GetCultureInfo(cultureName);
        var uiCultureInfo = uiCultureName is null ? cultureInfo : CultureInfo.GetCultureInfo(uiCultureName);
        var isDistinctUi = !string.Equals(cultureInfo.Name, uiCultureInfo.Name, StringComparison.OrdinalIgnoreCase);
        var key = isDistinctUi ? $"{cultureInfo.Name}|{uiCultureInfo.Name}" : cultureInfo.Name;
        var direction = uiCultureInfo.TextInfo.IsRightToLeft ? "rtl" : "ltr";

        var label =
            !string.IsNullOrWhiteSpace(preset.Label) ? preset.Label.Trim()
            : isDistinctUi ? $"{uiCultureInfo.EnglishName} ({cultureInfo.Name})"
            : $"{uiCultureInfo.EnglishName} ({uiCultureInfo.Name})";

        return new DevInboxTemplateCultureEntry
        {
            Key = key,
            Label = label,
            Culture = cultureInfo,
            UiCulture = uiCultureInfo,
            Direction = direction,
            RenderOptions = HtmlRenderOptions.ForCulture(cultureInfo, isDistinctUi ? uiCultureInfo : null),
        };
    }
}

/// <summary>One named sample model registered on a template.</summary>
internal sealed record DevInboxTemplateSampleEntry(
    string Key,
    string Label,
    Func<IHtmlRenderer, DevInboxTemplateContext, CancellationToken, ValueTask<DevInboxRenderedTemplate>> RenderAsync
);

/// <summary>One developer-registered Razor template and its samples and cultures.</summary>
internal sealed class DevInboxTemplateDefinition
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public string? Category { get; init; }

    public string? Description { get; init; }

    public required bool HasCustomPlainText { get; init; }

    public required IReadOnlyList<DevInboxTemplateSampleEntry> Samples { get; init; }

    public required IReadOnlyList<DevInboxTemplateCultureEntry> ExplicitCultures { get; init; }

    public IReadOnlyList<DevInboxTemplateCultureEntry> EffectiveCultures { get; private set; } = [];

    internal DevInboxTemplateDefinition WithEffectiveCultures(IReadOnlyList<DevInboxTemplateCultureEntry> defaults)
    {
        return new DevInboxTemplateDefinition
        {
            Id = Id,
            Name = Name,
            Category = Category,
            Description = Description,
            HasCustomPlainText = HasCustomPlainText,
            Samples = Samples,
            ExplicitCultures = ExplicitCultures,
            EffectiveCultures = ExplicitCultures.Count > 0 ? ExplicitCultures : defaults,
        };
    }

    public DevInboxTemplateSampleEntry? FindSample(string? key) =>
        string.IsNullOrEmpty(key)
            ? Samples[0]
            : Samples.FirstOrDefault(sample => string.Equals(sample.Key, key, StringComparison.Ordinal));

    public DevInboxTemplateCultureEntry? FindCulture(string? key) =>
        string.IsNullOrEmpty(key)
            ? EffectiveCultures[0]
            : EffectiveCultures.FirstOrDefault(culture => string.Equals(culture.Key, key, StringComparison.Ordinal));

    public bool MatchesSearch(string search)
    {
        return Id.Contains(search, StringComparison.OrdinalIgnoreCase)
            || Name.Contains(search, StringComparison.OrdinalIgnoreCase)
            || (Category?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
            || (Description?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    public DevInboxTemplateRow ToRow() =>
        new()
        {
            Id = Id,
            Name = Name,
            Category = Category,
            Description = Description,
            SampleCount = Samples.Count,
            CultureCount = EffectiveCultures.Count,
            PlainTextSource = HasCustomPlainText ? DevInboxPlainTextSources.Custom : DevInboxPlainTextSources.Derived,
        };

    public DevInboxTemplateDetail ToDetail() =>
        new()
        {
            Id = Id,
            Name = Name,
            Category = Category,
            Description = Description,
            PlainTextSource = HasCustomPlainText ? DevInboxPlainTextSources.Custom : DevInboxPlainTextSources.Derived,
            Samples = [.. Samples.Select(static s => new DevInboxTemplateSampleView(s.Key, s.Label))],
            Cultures =
            [
                .. EffectiveCultures.Select(static c => new DevInboxTemplateCultureView(
                    c.Key,
                    c.Label,
                    c.Culture.Name,
                    c.UiCulture.Name,
                    c.Direction
                )),
            ],
        };

    public DashboardObject Describe(string moduleId) =>
        new()
        {
            Target = new ObjectRef
            {
                Module = moduleId,
                Kind = TemplatePreviewEndpoints.ObjectKind,
                Id = Id,
            },
            Title = Name,
        };
}
