// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Headless.DevInbox.Dashboard.Internal;
using Headless.HtmlRendering;
using Microsoft.AspNetCore.Components;

namespace Headless.DevInbox.Dashboard;

/// <summary>
/// Registers developer-defined Razor templates, sample models, and culture presets for previewing in the Dev inbox
/// dashboard. Only templates registered through this builder can be rendered by the preview endpoints.
/// </summary>
[PublicAPI]
public sealed class DevInboxTemplatePreviewBuilder
{
    internal const int MaxKeyLength = 128;

    private readonly List<DevInboxTemplateCultureEntry> _defaultCultures = [];
    private readonly HashSet<string> _defaultCultureKeys = [with(StringComparer.Ordinal)];
    private readonly List<DevInboxTemplateDefinition> _templates = [];
    private readonly HashSet<string> _templateIds = [with(StringComparer.Ordinal)];

    internal DevInboxTemplatePreviewBuilder() { }

    /// <summary>
    /// Adds a default culture preset offered by every registered template that does not declare its own cultures.
    /// Calling this method replaces the built-in <c>en-US</c> / <c>ar-EG</c> defaults with the presets you add.
    /// </summary>
    /// <param name="culture">A valid BCP-47 formatting culture name (for example <c>"en-US"</c> or <c>"ar-EG"</c>).</param>
    /// <param name="uiCulture">Optional distinct BCP-47 UI culture name.</param>
    /// <param name="label">Optional display label shown in the culture switcher.</param>
    /// <returns>This builder for chaining.</returns>
    public DevInboxTemplatePreviewBuilder AddCulture(string culture, string? uiCulture = null, string? label = null)
    {
        return AddCulture(
            new DevInboxTemplateCulture
            {
                Culture = culture,
                UiCulture = uiCulture,
                Label = label,
            }
        );
    }

    /// <summary>
    /// Adds a default culture preset offered by every registered template that does not declare its own cultures.
    /// Calling this method replaces the built-in <c>en-US</c> / <c>ar-EG</c> defaults with the presets you add.
    /// </summary>
    /// <param name="culture">The culture preset to add.</param>
    /// <returns>This builder for chaining.</returns>
    public DevInboxTemplatePreviewBuilder AddCulture(DevInboxTemplateCulture culture)
    {
        Argument.IsNotNull(culture);

        var entry = DevInboxTemplateCultureEntry.Create(culture);

        if (!_defaultCultureKeys.Add(entry.Key))
        {
            throw new ArgumentException($"Culture preset '{entry.Key}' has already been added.", nameof(culture));
        }

        _defaultCultures.Add(entry);

        return this;
    }

    /// <summary>
    /// Registers a strongly-typed <see cref="IHtmlTemplate{TModel}"/> component with a default sample model and
    /// optional additional samples, metadata, subject, plain-text callback, or culture presets.
    /// </summary>
    /// <typeparam name="TTemplate">The Razor template component type.</typeparam>
    /// <typeparam name="TModel">The model type expected by <typeparamref name="TTemplate"/>.</typeparam>
    /// <param name="id">A unique URL-safe identifier for the template (lowercase letters, digits, <c>.</c>, <c>-</c>, <c>_</c>).</param>
    /// <param name="name">The display name shown in the Dev inbox Templates list.</param>
    /// <param name="defaultModel">The default sample model rendered when previewing the template.</param>
    /// <param name="configure">Optional callback to set category, description, subject, plain-text, extra samples, or cultures.</param>
    /// <returns>This builder for chaining.</returns>
    public DevInboxTemplatePreviewBuilder Add<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TTemplate,
        TModel
    >(string id, string name, TModel defaultModel, Action<DevInboxTemplateBuilder<TModel>>? configure = null)
        where TTemplate : IHtmlTemplate<TModel>
    {
        ValidateKey(id, nameof(id));
        Argument.IsNotNullOrWhiteSpace(name);

        var builder = new DevInboxTemplateBuilder<TModel>(id, name.Trim());
        builder.AddSample("default", "Default", defaultModel);
        configure?.Invoke(builder);

        return _AddTemplate(builder.Build<TTemplate>());
    }

    /// <summary>
    /// Registers a strongly-typed <see cref="IHtmlTemplate{TModel}"/> component configured through
    /// <paramref name="configure"/>. At least one sample must be added via
    /// <see cref="DevInboxTemplateBuilder{TModel}.AddSample(string, string, TModel)"/>.
    /// </summary>
    /// <typeparam name="TTemplate">The Razor template component type.</typeparam>
    /// <typeparam name="TModel">The model type expected by <typeparamref name="TTemplate"/>.</typeparam>
    /// <param name="id">A unique URL-safe identifier for the template (lowercase letters, digits, <c>.</c>, <c>-</c>, <c>_</c>).</param>
    /// <param name="name">The display name shown in the Dev inbox Templates list.</param>
    /// <param name="configure">Configures the template's sample models, metadata, subject, plain-text callback, and cultures.</param>
    /// <returns>This builder for chaining.</returns>
    public DevInboxTemplatePreviewBuilder Add<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TTemplate,
        TModel
    >(string id, string name, Action<DevInboxTemplateBuilder<TModel>> configure)
        where TTemplate : IHtmlTemplate<TModel>
    {
        ValidateKey(id, nameof(id));
        Argument.IsNotNullOrWhiteSpace(name);
        Argument.IsNotNull(configure);

        var builder = new DevInboxTemplateBuilder<TModel>(id, name.Trim());
        configure(builder);

        return _AddTemplate(builder.Build<TTemplate>());
    }

    /// <summary>
    /// Registers a parameterless <see cref="IComponent"/> Razor template for previewing in the Dev inbox dashboard.
    /// </summary>
    /// <typeparam name="TTemplate">The Razor component type.</typeparam>
    /// <param name="id">A unique URL-safe identifier for the template (lowercase letters, digits, <c>.</c>, <c>-</c>, <c>_</c>).</param>
    /// <param name="name">The display name shown in the Dev inbox Templates list.</param>
    /// <param name="configure">Optional callback to set category, description, subject, plain-text callback, or cultures.</param>
    /// <returns>This builder for chaining.</returns>
    public DevInboxTemplatePreviewBuilder Add<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TTemplate
    >(string id, string name, Action<DevInboxTemplateBuilder>? configure = null)
        where TTemplate : IComponent
    {
        ValidateKey(id, nameof(id));
        Argument.IsNotNullOrWhiteSpace(name);

        var builder = new DevInboxTemplateBuilder(id, name.Trim());
        configure?.Invoke(builder);

        return _AddTemplate(builder.Build<TTemplate>());
    }

    internal DevInboxTemplateRegistration BuildRegistration() => new([.. _templates], [.. _defaultCultures]);

    internal static void ValidateKey(string value, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(value, paramName);

        if (value.Length > MaxKeyLength || !_IsValidKey(value))
        {
            throw new ArgumentException(
                $"'{value}' must be 1 to {MaxKeyLength} characters of lowercase ASCII letters, digits, '.', '-', or '_', starting and ending with a letter or digit.",
                paramName
            );
        }
    }

    private DevInboxTemplatePreviewBuilder _AddTemplate(DevInboxTemplateDefinition definition)
    {
        if (!_templateIds.Add(definition.Id))
        {
            throw new InvalidOperationException(
                $"Dev inbox template preview '{definition.Id}' has already been registered."
            );
        }

        _templates.Add(definition);

        return this;
    }

    private static bool _IsValidKey(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty || !_IsAlphaNumeric(value[0]) || !_IsAlphaNumeric(value[^1]))
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!_IsAlphaNumeric(ch) && ch is not ('.' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool _IsAlphaNumeric(char ch) => ch is (>= 'a' and <= 'z') or (>= '0' and <= '9');
}

/// <summary>Configures a parameterless Razor template registered for Dev inbox preview.</summary>
[PublicAPI]
public sealed class DevInboxTemplateBuilder
{
    private readonly string _id;
    private readonly string _name;
    private readonly List<DevInboxTemplateCultureEntry> _cultures = [];
    private readonly HashSet<string> _cultureKeys = [with(StringComparer.Ordinal)];
    private string? _category;
    private string? _description;
    private Func<DevInboxTemplateContext, string?>? _subjectFactory;
    private Func<DevInboxTemplateContext, string?>? _plainTextFactory;
    private HtmlPlainTextOptions? _plainTextOptions;

    internal DevInboxTemplateBuilder(string id, string name)
    {
        _id = id;
        _name = name;
    }

    /// <summary>Sets an optional category label (for example <c>"Identity"</c> or <c>"Billing"</c>).</summary>
    public DevInboxTemplateBuilder WithCategory(string category)
    {
        Argument.IsNotNullOrWhiteSpace(category);
        _category = category.Trim();

        return this;
    }

    /// <summary>Sets an optional short description shown in the Templates list and detail panel.</summary>
    public DevInboxTemplateBuilder WithDescription(string description)
    {
        Argument.IsNotNullOrWhiteSpace(description);
        _description = description.Trim();

        return this;
    }

    /// <summary>Sets a static preview subject line.</summary>
    public DevInboxTemplateBuilder WithSubject(string subject)
    {
        Argument.IsNotNullOrWhiteSpace(subject);
        var trimmed = subject.Trim();
        _subjectFactory = _ => trimmed;

        return this;
    }

    /// <summary>Sets a culture-aware subject factory evaluated for each preview.</summary>
    public DevInboxTemplateBuilder WithSubject(Func<DevInboxTemplateContext, string?> subjectFactory)
    {
        Argument.IsNotNull(subjectFactory);
        _subjectFactory = subjectFactory;

        return this;
    }

    /// <summary>Sets a static plain-text body shown on the preview's Text tab.</summary>
    public DevInboxTemplateBuilder WithPlainText(string text)
    {
        Argument.IsNotNull(text);
        _plainTextFactory = _ => text;

        return this;
    }

    /// <summary>
    /// Sets a culture-aware plain-text factory shown on the preview's Text tab, overriding automatic
    /// <see cref="HtmlPlainText.Convert"/> derivation.
    /// </summary>
    public DevInboxTemplateBuilder WithPlainText(Func<DevInboxTemplateContext, string?> textFactory)
    {
        Argument.IsNotNull(textFactory);
        _plainTextFactory = textFactory;

        return this;
    }

    /// <summary>
    /// Configures the <see cref="HtmlPlainTextOptions"/> used when automatically deriving plain text from rendered
    /// HTML via <see cref="HtmlPlainText.Convert"/>. Ignored when <see cref="WithPlainText(string)"/> is set.
    /// </summary>
    public DevInboxTemplateBuilder WithPlainTextOptions(HtmlPlainTextOptions options)
    {
        Argument.IsNotNull(options);
        _plainTextOptions = options;

        return this;
    }

    /// <summary>Adds a template-specific culture preset, overriding the default culture list for this template.</summary>
    public DevInboxTemplateBuilder AddCulture(string culture, string? uiCulture = null, string? label = null)
    {
        return AddCulture(
            new DevInboxTemplateCulture
            {
                Culture = culture,
                UiCulture = uiCulture,
                Label = label,
            }
        );
    }

    /// <summary>Adds a template-specific culture preset, overriding the default culture list for this template.</summary>
    public DevInboxTemplateBuilder AddCulture(DevInboxTemplateCulture culture)
    {
        Argument.IsNotNull(culture);

        var entry = DevInboxTemplateCultureEntry.Create(culture);

        if (!_cultureKeys.Add(entry.Key))
        {
            throw new ArgumentException($"Culture preset '{entry.Key}' has already been added.", nameof(culture));
        }

        _cultures.Add(entry);

        return this;
    }

    internal DevInboxTemplateDefinition Build<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TTemplate
    >()
        where TTemplate : IComponent
    {
        var subjectFactory = _subjectFactory;
        var plainTextFactory = _plainTextFactory;
        var plainTextOptions = _plainTextOptions;
        DevInboxTemplateSampleEntry sample = new("default", "Default", async (renderer, context, cancellationToken) =>
        {
            var html = await renderer
                .RenderAsync<TTemplate>(context.RenderOptions, cancellationToken)
                .ConfigureAwait(false);
            var (textBody, plainTextSource) = DevInboxTemplateRegistry.ResolvePlainText(
                html,
                plainTextFactory is not null,
                plainTextFactory?.Invoke(context),
                plainTextOptions
            );

            return new DevInboxRenderedTemplate(html, subjectFactory?.Invoke(context), textBody, plainTextSource);
        });

        return new DevInboxTemplateDefinition
        {
            Id = _id,
            Name = _name,
            Category = _category,
            Description = _description,
            HasCustomPlainText = plainTextFactory is not null,
            Samples = [sample],
            ExplicitCultures = [.. _cultures],
        };
    }
}

/// <summary>Configures a strongly-typed <see cref="IHtmlTemplate{TModel}"/> registered for Dev inbox preview.</summary>
/// <typeparam name="TModel">The model type rendered by the template.</typeparam>
[PublicAPI]
public sealed class DevInboxTemplateBuilder<TModel>
{
    private readonly string _id;
    private readonly string _name;
    private readonly List<(string Key, string Label, Func<DevInboxTemplateContext, TModel> Factory)> _samples = [];
    private readonly HashSet<string> _sampleKeys = [with(StringComparer.Ordinal)];
    private readonly List<DevInboxTemplateCultureEntry> _cultures = [];
    private readonly HashSet<string> _cultureKeys = [with(StringComparer.Ordinal)];
    private string? _category;
    private string? _description;
    private Func<TModel, DevInboxTemplateContext, string?>? _subjectFactory;
    private Func<TModel, DevInboxTemplateContext, string?>? _plainTextFactory;
    private HtmlPlainTextOptions? _plainTextOptions;

    internal DevInboxTemplateBuilder(string id, string name)
    {
        _id = id;
        _name = name;
    }

    /// <summary>Sets an optional category label (for example <c>"Identity"</c> or <c>"Billing"</c>).</summary>
    public DevInboxTemplateBuilder<TModel> WithCategory(string category)
    {
        Argument.IsNotNullOrWhiteSpace(category);
        _category = category.Trim();

        return this;
    }

    /// <summary>Sets an optional short description shown in the Templates list and detail panel.</summary>
    public DevInboxTemplateBuilder<TModel> WithDescription(string description)
    {
        Argument.IsNotNullOrWhiteSpace(description);
        _description = description.Trim();

        return this;
    }

    /// <summary>Sets a static preview subject line.</summary>
    public DevInboxTemplateBuilder<TModel> WithSubject(string subject)
    {
        Argument.IsNotNullOrWhiteSpace(subject);
        var trimmed = subject.Trim();
        _subjectFactory = (_, _) => trimmed;

        return this;
    }

    /// <summary>Sets a model- and culture-aware subject factory evaluated for each preview.</summary>
    public DevInboxTemplateBuilder<TModel> WithSubject(Func<TModel, DevInboxTemplateContext, string?> subjectFactory)
    {
        Argument.IsNotNull(subjectFactory);
        _subjectFactory = subjectFactory;

        return this;
    }

    /// <summary>Sets a static plain-text body shown on the preview's Text tab.</summary>
    public DevInboxTemplateBuilder<TModel> WithPlainText(string text)
    {
        Argument.IsNotNull(text);
        _plainTextFactory = (_, _) => text;

        return this;
    }

    /// <summary>
    /// Sets a model- and culture-aware plain-text factory shown on the preview's Text tab, overriding automatic
    /// <see cref="HtmlPlainText.Convert"/> derivation.
    /// </summary>
    public DevInboxTemplateBuilder<TModel> WithPlainText(Func<TModel, DevInboxTemplateContext, string?> textFactory)
    {
        Argument.IsNotNull(textFactory);
        _plainTextFactory = textFactory;

        return this;
    }

    /// <summary>
    /// Configures the <see cref="HtmlPlainTextOptions"/> used when automatically deriving plain text from rendered
    /// HTML via <see cref="HtmlPlainText.Convert"/>. Ignored when <see cref="WithPlainText(string)"/> is set.
    /// </summary>
    public DevInboxTemplateBuilder<TModel> WithPlainTextOptions(HtmlPlainTextOptions options)
    {
        Argument.IsNotNull(options);
        _plainTextOptions = options;

        return this;
    }

    /// <summary>Adds a named sample model selectable in the preview panel.</summary>
    /// <param name="key">A unique URL-safe sample key within this template.</param>
    /// <param name="label">The display label shown in the sample selector.</param>
    /// <param name="model">The sample model instance.</param>
    public DevInboxTemplateBuilder<TModel> AddSample(string key, string label, TModel model)
    {
        return AddSample(key, label, _ => model);
    }

    /// <summary>Adds a named sample model factory selectable in the preview panel.</summary>
    /// <param name="key">A unique URL-safe sample key within this template.</param>
    /// <param name="label">The display label shown in the sample selector.</param>
    /// <param name="modelFactory">Builds the sample model for the active preview context.</param>
    public DevInboxTemplateBuilder<TModel> AddSample(
        string key,
        string label,
        Func<DevInboxTemplateContext, TModel> modelFactory
    )
    {
        DevInboxTemplatePreviewBuilder.ValidateKey(key, nameof(key));
        Argument.IsNotNullOrWhiteSpace(label);
        Argument.IsNotNull(modelFactory);

        if (!_sampleKeys.Add(key))
        {
            throw new ArgumentException($"Sample '{key}' has already been added to template '{_id}'.", nameof(key));
        }

        _samples.Add((key, label.Trim(), modelFactory));

        return this;
    }

    /// <summary>Adds a template-specific culture preset, overriding the default culture list for this template.</summary>
    public DevInboxTemplateBuilder<TModel> AddCulture(string culture, string? uiCulture = null, string? label = null)
    {
        return AddCulture(
            new DevInboxTemplateCulture
            {
                Culture = culture,
                UiCulture = uiCulture,
                Label = label,
            }
        );
    }

    /// <summary>Adds a template-specific culture preset, overriding the default culture list for this template.</summary>
    public DevInboxTemplateBuilder<TModel> AddCulture(DevInboxTemplateCulture culture)
    {
        Argument.IsNotNull(culture);

        var entry = DevInboxTemplateCultureEntry.Create(culture);

        if (!_cultureKeys.Add(entry.Key))
        {
            throw new ArgumentException($"Culture preset '{entry.Key}' has already been added.", nameof(culture));
        }

        _cultures.Add(entry);

        return this;
    }

    internal DevInboxTemplateDefinition Build<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TTemplate
    >()
        where TTemplate : IHtmlTemplate<TModel>
    {
        if (_samples.Count == 0)
        {
            throw new InvalidOperationException(
                $"Dev inbox template preview '{_id}' must register at least one sample via AddSample(...)."
            );
        }

        var subjectFactory = _subjectFactory;
        var plainTextFactory = _plainTextFactory;
        var plainTextOptions = _plainTextOptions;
        var samples = _samples
            .Select(sample => new DevInboxTemplateSampleEntry(
                sample.Key,
                sample.Label,
                async (renderer, context, cancellationToken) =>
                {
                    var model = sample.Factory(context);
                    var html = await renderer
                        .RenderAsync<TTemplate, TModel>(model, context.RenderOptions, cancellationToken)
                        .ConfigureAwait(false);
                    var (textBody, plainTextSource) = DevInboxTemplateRegistry.ResolvePlainText(
                        html,
                        plainTextFactory is not null,
                        plainTextFactory?.Invoke(model, context),
                        plainTextOptions
                    );

                    return new DevInboxRenderedTemplate(
                        html,
                        subjectFactory?.Invoke(model, context),
                        textBody,
                        plainTextSource
                    );
                }
            ))
            .ToArray();

        return new DevInboxTemplateDefinition
        {
            Id = _id,
            Name = _name,
            Category = _category,
            Description = _description,
            HasCustomPlainText = plainTextFactory is not null,
            Samples = samples,
            ExplicitCultures = [.. _cultures],
        };
    }
}
