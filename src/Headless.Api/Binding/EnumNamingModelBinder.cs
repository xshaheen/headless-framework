// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Serializer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Binders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>
/// Binds an MVC action's enum from the route, query, headers, or form by the host's <see cref="EnumNaming"/>; a number
/// or an unknown name is a binding failure, which <c>[ApiController]</c> answers with 400.
/// </summary>
internal sealed class EnumNamingModelBinder(EnumNaming naming, Type enumType, IModelBinder inner) : IModelBinder
{
    private readonly EnumNames _names = naming.For(enumType);
    private readonly bool _flags = enumType.IsDefined(typeof(FlagsAttribute), inherit: false);

    public Task BindModelAsync(ModelBindingContext bindingContext)
    {
        var result = bindingContext.ValueProvider.GetValue(bindingContext.ModelName);

        // MVC's own binder knows what an absent or empty value means for a required, optional, or nullable one.
        if (result == ValueProviderResult.None || (result.Length == 1 && string.IsNullOrWhiteSpace(result.FirstValue)))
        {
            return inner.BindModelAsync(bindingContext);
        }

        bindingContext.ModelState.SetModelValue(bindingContext.ModelName, result);

        if ((result.Length == 1 || _flags) && _TryBind(result.Values, out var value))
        {
            bindingContext.Result = ModelBindingResult.Success(value);
        }
        else
        {
            bindingContext.ModelState.TryAddModelError(
                bindingContext.ModelName,
                $"The value of '{bindingContext.ModelName}' is not a name of {enumType.Name}."
            );
        }

        return Task.CompletedTask;
    }

    // Each repeated value has to be a name, or a list of names, by itself, as a Minimal API parameter requires.
    private bool _TryBind(StringValues texts, out object? value)
    {
        if (texts.Count == 1)
        {
            return _names.TryBind(enumType, texts[0], out value);
        }

        var memberNames = new string[texts.Count];
        value = null;

        for (var i = 0; i < texts.Count; i++)
        {
            if (!_names.TryGetMemberNames(texts[i], out var names))
            {
                return false;
            }

            memberNames[i] = names;
        }

        return Enum.TryParse(enumType, string.Join(',', memberNames), ignoreCase: false, out value);
    }
}

/// <summary>
/// Reads the enum keys of a dictionary, <c>map[in_progress]=1</c>, by the host's <see cref="EnumNaming"/>. MVC converts
/// such a key itself instead of asking for a binder, so the keys are renamed before it sees them.
/// </summary>
internal sealed class EnumNamingKeyModelBinder(EnumNames names, Type enumType, IModelBinder inner) : IModelBinder
{
    public async Task BindModelAsync(ModelBindingContext bindingContext)
    {
        if (bindingContext.ValueProvider is not IEnumerableValueProvider provider)
        {
            await inner.BindModelAsync(bindingContext).ConfigureAwait(false);

            return;
        }

        bindingContext.ValueProvider = new KeyValueProvider(provider, names, enumType, bindingContext);

        try
        {
            await inner.BindModelAsync(bindingContext).ConfigureAwait(false);
        }
        finally
        {
            bindingContext.ValueProvider = provider;
        }
    }

    private sealed class KeyValueProvider(
        IEnumerableValueProvider inner,
        EnumNames names,
        Type enumType,
        ModelBindingContext context
    ) : IEnumerableValueProvider
    {
        private readonly string _dictionary = context.ModelName;

        public bool ContainsPrefix(string prefix) => inner.ContainsPrefix(prefix);

        public ValueProviderResult GetValue(string key) => inner.GetValue(key);

        public IDictionary<string, string> GetKeysFromPrefix(string prefix)
        {
            var keys = inner.GetKeysFromPrefix(prefix);

            // The values may be dictionaries of their own.
            if (!string.Equals(prefix, _dictionary, StringComparison.Ordinal))
            {
                return keys;
            }

            var named = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var (key, fullName) in keys)
            {
                if (names.TryGetMemberNames(key, out var memberNames))
                {
                    named.TryAdd(memberNames, fullName);
                }
                else
                {
                    context.ModelState.TryAddModelError(fullName, $"The key '{key}' is not a name of {enumType.Name}.");
                }
            }

            return named;
        }
    }
}

/// <summary>Puts <see cref="EnumNamingModelBinder"/> in front of MVC's own enum binder when the host has a naming.</summary>
internal sealed class EnumNamingModelBinderProvider(EnumNaming naming) : IModelBinderProvider
{
    private readonly DictionaryModelBinderProvider _dictionaries = new();

    public IModelBinder? GetBinder(ModelBinderProviderContext context)
    {
        // A greedy source has its own binder: the input formatter reads a body, and the container supplies a service.
        // HeaderModelBinder supplies the header's value provider and then asks again with the source cleared, so claiming
        // the header here would read an empty one. An explicit [ModelBinder] wins.
        if (context.BindingInfo.BindingSource is { IsGreedy: true } || context.BindingInfo.BinderType is not null)
        {
            return null;
        }

        if (!context.Metadata.UnderlyingOrModelType.IsEnum)
        {
            return
                _KeyType(context.Metadata.ModelType) is { IsEnum: true } keyType
                && _dictionaries.GetBinder(context) is { } dictionary
                ? new EnumNamingKeyModelBinder(naming.For(keyType), keyType, dictionary)
                : null;
        }

        var inner = new SimpleTypeModelBinder(
            context.Metadata.ModelType,
            context.Services.GetRequiredService<ILoggerFactory>()
        );

        return new EnumNamingModelBinder(naming, context.Metadata.UnderlyingOrModelType, inner);
    }

    private static Type? _KeyType(Type type) =>
        type.GetInterfaces()
            .Prepend(type)
            .FirstOrDefault(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IDictionary<,>))
            ?.GetGenericArguments()[0];
}

/// <summary>Adds <see cref="EnumNamingModelBinderProvider"/> to MVC when the host has a naming.</summary>
internal sealed class ConfigureMvcEnumNaming(EnumNaming? naming = null) : IConfigureOptions<MvcOptions>
{
    public void Configure(MvcOptions options)
    {
        if (naming is not null)
        {
            options.ModelBinderProviders.Insert(0, new EnumNamingModelBinderProvider(naming));
        }
    }
}
