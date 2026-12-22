// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Serializer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Binders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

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

        if ((result.Length == 1 || _flags) && _names.TryBind(enumType, result.Values.ToString(), out var value))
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
}

/// <summary>Puts <see cref="EnumNamingModelBinder"/> in front of MVC's own enum binder when the host has a naming.</summary>
internal sealed class EnumNamingModelBinderProvider(EnumNaming naming) : IModelBinderProvider
{
    public IModelBinder? GetBinder(ModelBinderProviderContext context)
    {
        var source = context.BindingInfo.BindingSource;

        // The input formatter reads a body. HeaderModelBinder supplies the header's value provider and then asks again
        // with the source cleared, so claiming the header here would read an empty one. An explicit [ModelBinder] wins.
        if (
            !context.Metadata.UnderlyingOrModelType.IsEnum
            || source == BindingSource.Body
            || source == BindingSource.Header
            || context.BindingInfo.BinderType is not null
        )
        {
            return null;
        }

        var inner = new SimpleTypeModelBinder(
            context.Metadata.ModelType,
            context.Services.GetRequiredService<ILoggerFactory>()
        );

        return new EnumNamingModelBinder(naming, context.Metadata.UnderlyingOrModelType, inner);
    }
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
