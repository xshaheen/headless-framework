// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Reflection.Emit;
using Headless;
using Headless.Api.ServiceDefaults;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Validation;
using Tests.Helpers;
using ValidationResult = System.ComponentModel.DataAnnotations.ValidationResult;

namespace Tests
{
    /// <summary>Validation messages of an <c>AddHeadless</c> host, per request language.</summary>
    public sealed class DataAnnotationsLocalizationTests : TestBase
    {
        private static readonly object _InvalidBasic = new
        {
            name = "",
            code = "123456",
            quantity = 1,
            title = "123456",
            nickname = "1",
            email = "nope",
        };

        [Theory]
        [InlineData(
            "ar",
            "الحقل Name مطلوب.",
            "يجب ألا يزيد طول الحقل Code على 5.",
            "يجب أن تقع قيمة الحقل Quantity ضمن النطاق من 1 إلى 10.",
            "يجب أن يتراوح عدد أحرف الحقل Title بين 0 و5.",
            "يجب أن يتراوح عدد أحرف الحقل Nickname بين 2 و5.",
            "عنوان البريد الإلكتروني في الحقل Email غير صالح."
        )]
        [InlineData(
            "ar-EG",
            "لازم تملا الحقل Name.",
            "لازم طول الحقل Code ميزيدش عن 5.",
            "لازم قيمة الحقل Quantity تكون في النطاق من 1 لحد 10.",
            "لازم عدد حروف الحقل Title يكون من 0 لحد 5.",
            "لازم عدد حروف الحقل Nickname يكون من 2 لحد 5.",
            "البريد الإلكتروني في الحقل Email مش صحيح."
        )]
        [InlineData(
            "en",
            "The Name field is required.",
            "The field Code must be a string or array type with a maximum length of '5'.",
            "The field Quantity must be between 1 exclusive and 10.",
            "The field Title must be a string with a maximum length of 5.",
            "The field Nickname must be a string with a minimum length of 2 and a maximum length of 5.",
            "The Email field is not a valid e-mail address."
        )]
        [InlineData(
            null,
            "The Name field is required.",
            "The field Code must be a string or array type with a maximum length of '5'.",
            "The field Quantity must be between 1 exclusive and 10.",
            "The field Title must be a string with a maximum length of 5.",
            "The field Nickname must be a string with a minimum length of 2 and a maximum length of 5.",
            "The Email field is not a valid e-mail address."
        )]
        public async Task should_word_member_messages_in_the_request_language(
            string? language,
            string name,
            string code,
            string quantity,
            string title,
            string nickname,
            string email
        )
        {
            // given
            await using var app = await _StartAsync();
            using var client = _CreateClient(app, language);

            // when
            using var response = await client.PostAsJsonAsync("/basic", _InvalidBasic, AbortToken);
            var (errors, body) = await _ReadProblemAsync(response);

            // then
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            errors["name"].Should().Equal(name);
            errors["code"].Should().Equal(code);
            errors["quantity"].Should().Equal(quantity);
            errors["title"].Should().Equal(title);
            errors["nickname"].Should().Equal(nickname);
            errors["email"].Should().Equal(email);
            body.TryGetProperty("error", out _).Should().BeFalse("native validation problems carry no error code");
        }

        [Theory]
        [InlineData("ar", "يجب أن تقع قيمة الحقل size ضمن النطاق من 1 إلى 10.")]
        [InlineData("en", "The field size must be between 1 and 10.")]
        public async Task should_word_a_nullable_parameter_message(string language, string expected)
        {
            await using var app = await _StartAsync();
            using var client = _CreateClient(app, language);

            using var response = await client.GetAsync("/size?size=11", AbortToken);
            var (errors, _) = await _ReadProblemAsync(response);

            errors["size"].Should().Equal(expected);
        }

        [Theory]
        [InlineData("ar", "الحقل Cursor مطلوب.")]
        [InlineData("en", "The Cursor field is required.")]
        public async Task should_word_a_generic_type_member_message(string language, string expected)
        {
            await using var app = await _StartAsync();
            using var client = _CreateClient(app, language);

            using var response = await client.PostAsJsonAsync("/page", new { cursor = "" }, AbortToken);
            var (errors, _) = await _ReadProblemAsync(response);

            errors["cursor"].Should().Equal(expected);
        }

        [Theory]
        [InlineData("ar")]
        [InlineData("en")]
        public async Task should_keep_explicit_custom_and_shadowing_attribute_messages(string language)
        {
            // given
            await using var app = await _StartAsync();
            using var client = _CreateClient(app, language);

            // when
            using var response = await client.PostAsJsonAsync(
                "/custom",
                new
                {
                    literal = "",
                    checkedValue = "x",
                    sized = "x",
                },
                AbortToken
            );
            var (errors, _) = await _ReadProblemAsync(response);
            using var parameter = await client.GetAsync("/shadowed?value=x", AbortToken);
            var (parameterErrors, _) = await _ReadProblemAsync(parameter);

            // then
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            errors["literal"].Should().Equal("Custom literal message");
            errors["checkedValue"].Should().Equal("Rejected by the custom method");
            errors["sized"].Should().Equal("The Sized value has the wrong size.");
            parameter.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            parameterErrors["value"].Should().Equal("The value value has the wrong size.");
        }

        [Fact]
        public async Task should_prefer_the_application_localizer()
        {
            // given
            await using var app = await _StartAsync(services =>
                services.AddSingleton<IStringLocalizerFactory>(
                    new SingleEntryLocalizerFactory("RequiredAttribute_Error", "رسالة التطبيق للحقل {0}")
                )
            );
            using var client = _CreateClient(app, "ar");

            // when
            using var response = await client.PostAsJsonAsync("/page", new { cursor = "" }, AbortToken);
            var (errors, _) = await _ReadProblemAsync(response);

            // then
            errors["cursor"].Should().Equal("رسالة التطبيق للحقل Cursor");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task should_read_the_application_localizer_provider(bool beforeHeadless)
        {
            // given
            var factory = new SingleEntryLocalizerFactory("RequiredAttribute_Error", "رسالة من المورد المشترك {0}");
            Action<IServiceCollection> configure = services =>
                services.Configure<ValidationOptions>(options => options.LocalizerProvider = (_, _) => factory);
            await using var app = await _StartAsync(
                beforeHeadless ? configure : null,
                beforeHeadless ? null : configure
            );
            using var client = _CreateClient(app, "ar");

            // when
            using var response = await client.PostAsJsonAsync("/page", new { cursor = "" }, AbortToken);
            var (errors, _) = await _ReadProblemAsync(response);

            // then
            errors["cursor"].Should().Equal("رسالة من المورد المشترك Cursor");
        }

        [Theory]
        [InlineData("ar")]
        [InlineData("en")]
        public async Task should_not_give_a_shadowing_constructor_parameter_attribute_the_built_in_message(
            string language
        )
        {
            // given - the generated resolver reads a member's attributes from its constructor parameter too
            await using var app = await _StartAsync();
            using var client = _CreateClient(app, language);

            // when
            using var response = await client.PostAsJsonAsync("/mixed", new { tag = "1" }, AbortToken);

            // then
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var (errors, _) = await _ReadProblemAsync(response);
            errors["tag"]
                .Should()
                .BeEquivalentTo(
                    "The Tag value has the wrong size.",
                    "The field Tag must be a string or collection type with a minimum length of '2' and maximum length of '5'."
                );
        }

        [Theory]
        [InlineData(
            "ar",
            "/wrapped",
            "The value value has the wrong size.",
            "The field Value must be a string or collection type with a minimum length of '2' and maximum length of '5'."
        )]
        [InlineData(
            "en",
            "/wrapped",
            "The value value has the wrong size.",
            "The field Value must be a string or collection type with a minimum length of '2' and maximum length of '5'."
        )]
        [InlineData(
            "ar",
            "/address",
            "The value value is not an address of this application.",
            "The Value field is not a valid fully-qualified http, https, or ftp URL."
        )]
        [InlineData(
            "en",
            "/address",
            "The value value is not an address of this application.",
            "The Value field is not a valid fully-qualified http, https, or ftp URL."
        )]
        public async Task should_keep_a_shadowing_message_on_a_parameter_named_like_a_member(
            string language,
            string path,
            string expected,
            string builtInExpected
        )
        {
            // given - the parameter is "value" and its type has a member of that name with the built-in attribute
            await using var app = await _StartAsync();
            using var client = _CreateClient(app, language);

            // when
            using var response = await client.PostAsJsonAsync(path, new { value = "1" }, AbortToken);

            // then
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var (errors, _) = await _ReadProblemAsync(response);
            errors["value"].Should().BeEquivalentTo(expected, builtInExpected);
        }

        [Theory]
        [InlineData("ar")]
        [InlineData("ar-EG")]
        public async Task should_keep_the_message_of_a_shadowing_attribute_from_a_microsoft_named_assembly(
            string language
        )
        {
            // given - a library may name its assembly as though it were part of .NET
            await using var app = await _StartAsync();
            using var client = _CreateClient(app, language);

            // when
            using var response = await client.GetAsync("/emitted?value=x", AbortToken);

            // then
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var (errors, _) = await _ReadProblemAsync(response);
            errors["value"].Should().Equal("The value value is below the application's minimum.");
        }

        [Theory]
        [InlineData("ar")]
        [InlineData("ar-EG")]
        public async Task should_keep_the_message_of_an_unsigned_attribute_in_a_dotnet_namespace(string language)
        {
            // given - an application can copy .NET's shared source, so the namespace alone says nothing
            await using var app = await _StartAsync();
            using var client = _CreateClient(app, language);

            // when
            using var response = await client.GetAsync("/copied?value=x", AbortToken);

            // then
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var (errors, _) = await _ReadProblemAsync(response);
            errors["value"].Should().Equal("The value value is below the application's minimum.");
        }

        [Theory]
        [InlineData("ar")]
        [InlineData("en")]
        public async Task should_leave_mvc_model_validation_in_english(string language)
        {
            // MVC validates with its own pipeline, which does not read ValidationOptions.
            await using var app = await _StartAsync();
            using var client = _CreateClient(app, language);

            using var response = await client.PostAsJsonAsync("/mvc-localized", new { name = "" }, AbortToken);
            var (errors, _) = await _ReadProblemAsync(response);

            response.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.UnprocessableEntity);
            errors["name"].Should().Equal("The Name field is required.");
        }

        private async Task<WebApplication> _StartAsync(
            Action<IServiceCollection>? configureServices = null,
            Action<IServiceCollection>? configureAfterHeadless = null
        )
        {
            var builder = WebApplication.CreateBuilder(
                new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
            );
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            configureServices?.Invoke(builder.Services);
            builder.AddHeadless(options => options.OpenTelemetry.Enabled = false);
            builder.Services.AddTestValidation();
            configureAfterHeadless?.Invoke(builder.Services);
            builder.Services.AddControllers().AddApplicationPart(typeof(LocalizedMvcController).Assembly);

            var app = builder.Build();
            app.UseHeadless();
            app.UseRequestLocalization(options =>
                options
                    .SetDefaultCulture("en")
                    .AddSupportedCultures("en", "ar", "ar-EG")
                    .AddSupportedUICultures("en", "ar", "ar-EG")
            );
            app.MapHeadlessEndpoints();
            app.MapControllers();
            app.MapPost("/basic", (LocalizedBasicRequest request) => TypedResults.Ok(request.Name));
            app.MapGet("/size", ([Range(1, 10)] int? size) => TypedResults.Ok(size));
            app.MapPost("/page", (LocalizedPage<string> page) => TypedResults.Ok(page.Cursor));
            app.MapPost("/custom", (LocalizedCustomRequest request) => TypedResults.Ok(request.Literal));
            app.MapGet("/shadowed", ([ShadowedAttributes.Length] string value) => TypedResults.Ok(value));
            app.MapPost("/mixed", (LocalizedMixedRequest request) => TypedResults.Ok(request.Tag));
            app.MapPost("/wrapped", ([ShadowedAttributes.Length] LocalizedWrapper value) =>
                TypedResults.Ok(value.Value)
            );
            app.MapPost("/address", ([ShadowedAttributes.Url] LocalizedAddress value) => TypedResults.Ok(value.Value));
            app.MapGet("/emitted", ShadowedAttributes.EmittedShadows.MicrosoftNamed);
            app.MapGet("/copied", ShadowedAttributes.EmittedShadows.CopiedSharedSource);
            await app.StartAsync(AbortToken);

            return app;
        }

        private static HttpClient _CreateClient(WebApplication app, string? language)
        {
            var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            if (language is not null)
            {
                client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);
            }

            return client;
        }

        private async Task<(Dictionary<string, string[]> Errors, JsonElement Body)> _ReadProblemAsync(
            HttpResponseMessage response
        )
        {
            var content = await response.Content.ReadAsStringAsync(AbortToken);
            using var document = JsonDocument.Parse(content);
            var body = document.RootElement.Clone();
            var errors = body.GetProperty("errors")
                .EnumerateObject()
                // A handler parameter and a member of its type can differ only in case, so their messages are merged.
                .GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group =>
                        group.SelectMany(property => property.Value.EnumerateArray().Select(_ReadMessage)).ToArray(),
                    StringComparer.OrdinalIgnoreCase
                );

            return (errors, body);
        }

        // MVC answers carry Headless's error objects and native Minimal API answers carry plain strings.
        private static string _ReadMessage(JsonElement error)
        {
            return error.ValueKind is JsonValueKind.String
                ? error.GetString()!
                : error.GetProperty("message").GetString()!;
        }

        private sealed class SingleEntryLocalizerFactory(string key, string value)
            : IStringLocalizerFactory,
                IStringLocalizer
        {
            public IStringLocalizer Create(Type resourceSource) => this;

            public IStringLocalizer Create(string baseName, string location) => this;

            public LocalizedString this[string name] =>
                string.Equals(name, key, StringComparison.Ordinal)
                    ? new LocalizedString(name, value)
                    : new LocalizedString(name, name, resourceNotFound: true);

            public LocalizedString this[string name, params object[] arguments] => this[name];

            public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
        }
    }

    public sealed record LocalizedBasicRequest
    {
        [Required]
        public string? Name { get; init; }

        [MaxLength(5)]
        public string? Code { get; init; }

        [Range(1, 10, MinimumIsExclusive = true)]
        public int Quantity { get; init; }

        [StringLength(5)]
        public string? Title { get; init; }

        [StringLength(5, MinimumLength = 2)]
        public string? Nickname { get; init; }

        [EmailAddress]
        public string? Email { get; init; }
    }

    public sealed class LocalizedPage<T>
    {
        [Required]
        public T? Cursor { get; init; }
    }

    public sealed record LocalizedCustomRequest
    {
        [Required(ErrorMessage = "Custom literal message")]
        public string? Literal { get; init; }

        [CustomValidation(typeof(LocalizedCustomRequest), nameof(Reject))]
        public string? CheckedValue { get; init; }

        [ShadowedAttributes.Length]
        public string? Sized { get; init; }

#pragma warning disable IDE0060 // CustomValidationAttribute requires the value parameter in the method's signature
        public static ValidationResult? Reject(string? value) => new("Rejected by the custom method");
#pragma warning restore IDE0060
    }

    public sealed record LocalizedMixedRequest(
        [ShadowedAttributes.Length] [property: System.ComponentModel.DataAnnotations.Length(2, 5)] string? Tag
    );

    public sealed record LocalizedWrapper([System.ComponentModel.DataAnnotations.Length(2, 5)] string? Value);

    public sealed record LocalizedAddress([System.ComponentModel.DataAnnotations.Url] string? Value);

    public sealed record LocalizedMvcRequest
    {
        [Required]
        public string? Name { get; init; }
    }

    [ApiController]
    public sealed class LocalizedMvcController : ControllerBase
    {
        [HttpPost("/mvc-localized")]
        public IActionResult Post(LocalizedMvcRequest request) => Ok(request.Name);
    }
}

namespace Tests.ShadowedAttributes
{
    /// <summary>
    /// Attributes that share a built-in name without deriving from the built-in one, each emitted into an unsigned
    /// assembly of its own. The guard covers the whole process, so no other test here may expect Arabic
    /// <c>[MinLength]</c> or <c>[RegularExpression]</c> text.
    /// </summary>
    internal static class EmittedShadows
    {
        /// <summary>A public attribute in an assembly named like a .NET one.</summary>
        public static Delegate MicrosoftNamed { get; } =
            _Emit("Microsoft.Headless.Tests.Shadowing", "Shadowing.MinLengthAttribute", TypeAttributes.Public);

        /// <summary>An internal attribute in the namespace of a helper that .NET compiles into its packages.</summary>
        public static Delegate CopiedSharedSource { get; } =
            _Emit(
                "Headless.Tests.CopiedSharedSource",
                "Microsoft.Shared.Data.Validation.RegularExpressionAttribute",
                TypeAttributes.NotPublic
            );

        private static Func<string, string> _Emit(string assembly, string attributeType, TypeAttributes visibility)
        {
            var module = AssemblyBuilder
                .DefineDynamicAssembly(new AssemblyName(assembly), AssemblyBuilderAccess.Run)
                .DefineDynamicModule(assembly);
            var attribute = _EmitAttribute(module, attributeType, visibility);

            // public static string Get([attribute] string value) => value;
            var handlers = module.DefineType("Shadowing.Handlers", TypeAttributes.Public);
            var get = handlers.DefineMethod(
                "Get",
                MethodAttributes.Public | MethodAttributes.Static,
                typeof(string),
                [typeof(string)]
            );
            get.DefineParameter(1, ParameterAttributes.None, "value")
                .SetCustomAttribute(new CustomAttributeBuilder(attribute.GetConstructor(Type.EmptyTypes)!, []));
            var body = get.GetILGenerator();
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ret);

            return handlers.CreateType().GetMethod("Get")!.CreateDelegate<Func<string, string>>();
        }

        private static Type _EmitAttribute(ModuleBuilder module, string name, TypeAttributes visibility)
        {
            const BindingFlags protectedInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = module.DefineType(name, visibility | TypeAttributes.Sealed, typeof(ValidationAttribute));

            var constructor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, []);
            var body = constructor.GetILGenerator();
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldstr, "The {0} value is below the application's minimum.");
            body.Emit(OpCodes.Call, typeof(ValidationAttribute).GetConstructor(protectedInstance, [typeof(string)])!);
            body.Emit(OpCodes.Ret);

            var isValid = type.DefineMethod(
                nameof(ValidationAttribute.IsValid),
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
                typeof(bool),
                [typeof(object)]
            );
            var rejected = isValid.GetILGenerator();
            rejected.Emit(OpCodes.Ldc_I4_0);
            rejected.Emit(OpCodes.Ret);

            return type.CreateType();
        }
    }

    /// <summary>An application attribute that shares a built-in attribute's name without deriving from it.</summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
    internal sealed class LengthAttribute() : ValidationAttribute("The {0} value has the wrong size.")
    {
        public override bool IsValid(object? value) => false;
    }

    /// <summary>An application attribute that shares a built-in attribute's name and takes no format arguments.</summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
    public sealed class UrlAttribute() : ValidationAttribute("The {0} value is not an address of this application.")
    {
        public override bool IsValid(object? value) => false;
    }
}
