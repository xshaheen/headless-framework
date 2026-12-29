// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.ConfigurationSchema.Generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NJsonSchema;

namespace Tests;

public sealed class ConfigurationSchemaGeneratorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        $"headless-config-schema-tests-{Guid.NewGuid():N}"
    );

    public ConfigurationSchemaGeneratorTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task should_emit_types_defaults_enums_descriptions_and_omit_readonly_and_excluded_properties()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.ComponentModel;
            using Headless.ConfigurationSchema;

            [assembly: ConfigurationSchema(
                "Headless:Sample:Provider",
                typeof(Sample.SampleOptions),
                ExclusionPaths = new[] { "ExcludedSecret", "Nested:HiddenKey" },
                AllowNamedSections = true
            )]

            namespace Sample;

            public enum DeliveryMode
            {
                Fast,
                Reliable,
            }

            [Flags]
            public enum FeatureFlags
            {
                None = 0,
                Trace = 1,
                Compress = 2,
            }

            /// <summary>Base options shared across providers.</summary>
            public abstract class BaseOptions
            {
                /// <summary>Gets or sets the base <c>KeyPrefix</c>.</summary>
                public string KeyPrefix { get; set; } = "default:";

                /// <summary>Inherited timeout description.</summary>
                public virtual TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);
            }

            /// <summary>Nested settings object.</summary>
            public sealed class NestedSettings
            {
                /// <summary>Max retries for nested calls.</summary>
                public int Retries { get; set; } = 3;

                public string? HiddenKey { get; set; }
            }

            /// <summary>Options for the sample provider.</summary>
            public sealed class SampleOptions : BaseOptions
            {
                /// <summary>Gets or sets the server host. Leave <see langword="null"/> to disable.</summary>
                public required string Host { get; set; }

                /// <summary>Gets or sets the port. Default is 8443.</summary>
                public int Port { get; set; } = 8443;

                /// <summary>Gets or sets optional user name.</summary>
                public string? User { get; set; }

                /// <summary>Gets or sets the mode. Default is <see cref="DeliveryMode.Reliable"/>.</summary>
                public DeliveryMode Mode { get; set; } = DeliveryMode.Reliable;

                /// <summary>Gets or sets optional flags.</summary>
                public FeatureFlags Flags { get; set; } = FeatureFlags.Trace;

                /// <inheritdoc />
                public override TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

                /// <summary>Gets or sets optional endpoint tags.</summary>
                public List<string> Tags { get; } = [];

                /// <summary>Gets or sets custom headers.</summary>
                public Dictionary<string, string> Headers { get; } = new(StringComparer.Ordinal);

                /// <summary>Nested settings.</summary>
                public NestedSettings Nested { get; set; } = new();

                /// <summary>Computed property that must be omitted.</summary>
                public bool HasUser => !string.IsNullOrEmpty(User);

                public string? ExcludedSecret { get; set; }

                [Obsolete("Old")]
                public string? Legacy { get; set; }

                [EditorBrowsable(EditorBrowsableState.Never)]
                public string? InternalPlumbing { get; set; }

                public Func<string, bool>? RuntimeDelegate { get; set; }

                public IDisposable? RuntimeService { get; set; }
            }
            """;

        var (dllPath, refs) = _CompileAssembly("SampleProvider", source);

        var schemaJson = ConfigurationSchemaGenerator.Generate(dllPath, refs, refs);
        schemaJson.Should().NotBeNullOrWhiteSpace();

        // Determinism check: identical output across repeated invocations.
        var secondRun = ConfigurationSchemaGenerator.Generate(dllPath, refs, refs);
        secondRun.Should().Be(schemaJson);

        using var doc = JsonDocument.Parse(schemaJson!);
        var section = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Sample")
            .GetProperty("properties")
            .GetProperty("Provider");

        section.GetProperty("description").GetString().Should().Be("Options for the sample provider.");

        var props = section.GetProperty("properties");
        props.TryGetProperty("HasUser", out _).Should().BeFalse();
        props.TryGetProperty("ExcludedSecret", out _).Should().BeFalse();
        props.TryGetProperty("Legacy", out _).Should().BeFalse();
        props.TryGetProperty("InternalPlumbing", out _).Should().BeFalse();
        props.TryGetProperty("RuntimeDelegate", out _).Should().BeFalse();
        props.TryGetProperty("RuntimeService", out _).Should().BeFalse();

        props
            .GetProperty("Host")
            .GetProperty("description")
            .GetString()
            .Should()
            .Be("Gets or sets the server host. Leave null to disable.");
        props.GetProperty("Host").TryGetProperty("default", out _).Should().BeFalse();
        props.GetProperty("Port").GetProperty("default").GetInt32().Should().Be(8443);
        props.GetProperty("KeyPrefix").GetProperty("default").GetString().Should().Be("default:");
        props
            .GetProperty("KeyPrefix")
            .GetProperty("description")
            .GetString()
            .Should()
            .Be("Gets or sets the base KeyPrefix.");
        props.GetProperty("Mode").GetProperty("default").GetString().Should().Be("Reliable");
        props.GetProperty("Mode").GetProperty("description").GetString().Should().Contain("DeliveryMode.Reliable");
        props.GetProperty("Timeout").GetProperty("default").GetString().Should().Be("00:00:30");
        props
            .GetProperty("Timeout")
            .GetProperty("description")
            .GetString()
            .Should()
            .Be("Inherited timeout description.");

        var nestedProps = props.GetProperty("Nested").GetProperty("properties");
        nestedProps.TryGetProperty("Retries", out _).Should().BeTrue();
        nestedProps.TryGetProperty("HiddenKey", out _).Should().BeFalse();

        // Validate real payloads with NJsonSchema.
        var schema = await JsonSchema.FromJsonAsync(schemaJson!, TestContext.Current.CancellationToken);

        // (a) Valid default section including Flags combination and TimeSpan
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Sample": {
                      "Provider": {
                        "Host": "smtp.example.com",
                        "Port": 587,
                        "User": null,
                        "Mode": "Fast",
                        "Flags": "Trace, Compress",
                        "Timeout": "00:01:00",
                        "Tags": ["primary"],
                        "Headers": { "X-Env": "prod" },
                        "Nested": { "Retries": 5 }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        // (b) Valid named sub-section
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Sample": {
                      "Provider": {
                        "marketing": {
                          "Host": "smtp.marketing.local",
                          "Port": 2525,
                          "Mode": "Reliable"
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        // (c) Unknown scalar key directly under default section must fail
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Sample": {
                      "Provider": {
                        "Portt": 587
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .NotBeEmpty();

        // (d) Unknown key inside named sub-section must fail
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Sample": {
                      "Provider": {
                        "marketing": {
                          "Portt": 587
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .NotBeEmpty();

        // (e) Invalid enum value must fail
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Sample": {
                      "Provider": {
                        "Mode": "InvalidMode"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public async Task should_emit_strict_flat_section_when_named_sections_are_disabled()
    {
        const string source = """
            using Headless.ConfigurationSchema;

            [assembly: ConfigurationSchema("Headless:Flat", typeof(Flat.FlatOptions))]

            namespace Flat;

            public sealed class FlatOptions
            {
                public string ApiKey { get; set; } = "";
                public bool Enabled { get; set; } = true;
            }
            """;

        var (dllPath, refs) = _CompileAssembly("FlatProvider", source);
        var schemaJson = ConfigurationSchemaGenerator.Generate(dllPath, refs, refs);
        schemaJson.Should().NotBeNullOrWhiteSpace();

        var schema = await JsonSchema.FromJsonAsync(schemaJson!, TestContext.Current.CancellationToken);

        schema.Validate("""{ "Headless": { "Flat": { "ApiKey": "abc", "Enabled": false } } }""").Should().BeEmpty();
        schema.Validate("""{ "Headless": { "Flat": { "named": { "ApiKey": "abc" } } } }""").Should().NotBeEmpty();
    }

    [Fact]
    public void should_handle_cycles_and_throwing_constructors_gracefully()
    {
        const string source = """
            using System;
            using Headless.ConfigurationSchema;

            [assembly: ConfigurationSchema("Headless:Edge", typeof(Edge.EdgeOptions))]

            namespace Edge;

            public sealed class EdgeOptions
            {
                public EdgeOptions()
                {
                    throw new InvalidOperationException("Cannot instantiate without runtime context.");
                }

                public string Name { get; set; } = "ignored-due-to-ctor";
                public EdgeOptions? Child { get; set; }
            }
            """;

        var (dllPath, refs) = _CompileAssembly("EdgeProvider", source);
        var schemaJson = ConfigurationSchemaGenerator.Generate(dllPath, refs, refs);
        schemaJson.Should().NotBeNullOrWhiteSpace();

        using var doc = JsonDocument.Parse(schemaJson!);
        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Edge")
            .GetProperty("properties");

        props.GetProperty("Name").GetProperty("type").GetString().Should().Be("string");
        props.GetProperty("Name").TryGetProperty("default", out _).Should().BeFalse();
        props
            .GetProperty("Child")
            .GetProperty("type")
            .EnumerateArray()
            .Select(static x => x.GetString())
            .Should()
            .Contain("object");
    }

    [Fact]
    public void should_omit_the_default_when_the_property_is_required()
    {
        const string source = """
            using System;
            using Headless.ConfigurationSchema;

            [assembly: ConfigurationSchema("Headless:Entries", typeof(Entries.EntriesOptions))]

            namespace Entries;

            public sealed record EntryOptions
            {
                public required TimeSpan Duration { get; init; }
                public TimeSpan Jitter { get; init; }
            }

            public sealed class EntriesOptions
            {
                public required int Size { get; set; }
                public int Shards { get; set; } = 4;
                public EntryOptions? EntryDefaults { get; set; }
            }
            """;

        var (dllPath, refs) = _CompileAssembly("EntriesProvider", source);
        var schemaJson = ConfigurationSchemaGenerator.Generate(dllPath, refs, refs);
        schemaJson.Should().NotBeNullOrWhiteSpace();

        using var doc = JsonDocument.Parse(schemaJson!);
        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Entries")
            .GetProperty("properties");

        props.GetProperty("Size").GetProperty("type").GetString().Should().Be("integer");
        props.GetProperty("Size").TryGetProperty("default", out _).Should().BeFalse();
        props.GetProperty("Shards").GetProperty("default").GetInt32().Should().Be(4);

        var entryProps = props.GetProperty("EntryDefaults").GetProperty("properties");
        entryProps.GetProperty("Duration").GetProperty("type").GetString().Should().Be("string");
        entryProps.GetProperty("Duration").TryGetProperty("default", out _).Should().BeFalse();
        entryProps.GetProperty("Jitter").GetProperty("default").GetString().Should().Be("00:00:00");
    }

    [Fact]
    public void should_return_null_when_assembly_has_no_configuration_schema_attribute()
    {
        const string source = """
            namespace Empty;
            public sealed class PlainClass { public int Value { get; set; } }
            """;

        var (dllPath, refs) = _CompileAssembly("NoAttrProvider", source);
        ConfigurationSchemaGenerator.Generate(dllPath, refs, refs).Should().BeNull();
    }

    [Fact]
    public void should_parse_response_files_and_report_invalid_cli_arguments()
    {
        const string source = """
            using Headless.ConfigurationSchema;
            [assembly: ConfigurationSchema("Headless:Cli", typeof(Cli.CliOptions))]
            namespace Cli;
            public sealed class CliOptions { public int Count { get; set; } = 5; }
            """;

        var (dllPath, refs) = _CompileAssembly("CliProvider", source);
        var outputPath = Path.Combine(_tempDir, "out", "ConfigurationSchema.json");
        var rspPath = Path.Combine(_tempDir, "args.rsp");

        var lines = new List<string> { $"--input \"{dllPath}\"", $"--output \"{outputPath}\"" };
        lines.AddRange(refs.Select(r => $"--reference \"{r}\""));
        lines.AddRange(refs.Select(r => $"--runtime-reference \"{r}\""));
        File.WriteAllLines(rspPath, lines);

        using var errorWriter = new StringWriter();
        var exitCode = ProgramRunner.Run([$"@{rspPath}"], errorWriter);
        exitCode.Should().Be(0);
        errorWriter.ToString().Should().BeEmpty();
        File.Exists(outputPath).Should().BeTrue();
        File.ReadAllText(outputPath).Should().Contain("\"default\": 5");

        using var badWriter = new StringWriter();
        ProgramRunner.Run(["--unknown"], badWriter).Should().Be(2);
        badWriter.ToString().Should().Contain("Unknown argument");

        using var missingInputWriter = new StringWriter();
        ProgramRunner.Run(["--output", outputPath], missingInputWriter).Should().Be(2);
        missingInputWriter.ToString().Should().Contain("--input");

        using var missingOutputWriter = new StringWriter();
        ProgramRunner.Run(["--input", dllPath], missingOutputWriter).Should().Be(2);
        missingOutputWriter.ToString().Should().Contain("--output");

        using var missingValWriter = new StringWriter();
        ProgramRunner.Run(["--input", dllPath, "--output", outputPath, "--reference"], missingValWriter).Should().Be(2);
        missingValWriter.ToString().Should().Contain("Missing value");

        using var missingRspWriter = new StringWriter();
        ProgramRunner.Run(["@" + Path.Combine(_tempDir, "does-not-exist.rsp")], missingRspWriter).Should().Be(2);
        missingRspWriter.ToString().Should().Contain("Response file not found");

        using var missingDllWriter = new StringWriter();
        ProgramRunner
            .Run(["--input", Path.Combine(_tempDir, "missing.dll"), "--output", outputPath], missingDllWriter)
            .Should()
            .Be(1);
        missingDllWriter.ToString().Should().Contain("Failed to generate");
    }

    [Fact]
    public void should_discover_class_level_and_assembly_level_configuration_schema_attributes()
    {
        const string source = """
            using Headless.ConfigurationSchema;

            [assembly: ConfigurationSchema("Headless:Mixed:External", typeof(Mixed.ExternalOptions))]

            namespace Mixed;

            /// <summary>Class-level schema options.</summary>
            [ConfigurationSchema("Headless:Mixed:Direct", AllowNamedSections = true, ExclusionPaths = ["Secret"])]
            public sealed class DirectOptions
            {
                /// <summary>Gets or sets the endpoint.</summary>
                public string Endpoint { get; set; } = "https://direct.test";

                /// <summary>Excluded runtime property.</summary>
                public string? Secret { get; set; }
            }

            /// <summary>Assembly-level schema options.</summary>
            public sealed class ExternalOptions
            {
                /// <summary>Gets or sets the timeout seconds.</summary>
                public int TimeoutSeconds { get; set; } = 30;
            }
            """;

        var (dllPath, refs) = _CompileAssembly("MixedAttrProvider", source);
        var json = ConfigurationSchemaGenerator.Generate(dllPath, refs, refs);
        json.Should().NotBeNull();

        using var doc = JsonDocument.Parse(json!);
        var mixed = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Mixed")
            .GetProperty("properties");

        var direct = mixed.GetProperty("Direct");
        direct
            .GetProperty("properties")
            .GetProperty("Endpoint")
            .GetProperty("default")
            .GetString()
            .Should()
            .Be("https://direct.test");
        direct.GetProperty("properties").TryGetProperty("Secret", out _).Should().BeFalse();
        direct
            .GetProperty("additionalProperties")
            .GetProperty("$ref")
            .GetString()
            .Should()
            .Be("#/definitions/Mixed.DirectOptions");

        var external = mixed.GetProperty("External");
        external
            .GetProperty("properties")
            .GetProperty("TimeoutSeconds")
            .GetProperty("default")
            .GetInt32()
            .Should()
            .Be(30);
    }

    [Fact]
    public void should_emit_scalar_date_uri_guid_version_binary_and_xml_doc_elements()
    {
        const string source = """
            using System;
            using System.Globalization;
            using Headless.ConfigurationSchema;

            [assembly: ConfigurationSchema("Headless:Scalars", typeof(Scalars.ScalarOptions))]

            namespace Scalars;

            /// <summary>
            /// <para>Options covering primitive and BCL scalar types.</para>
            /// <para>See <see href="https://example.test/docs"/> for details.</para>
            /// </summary>
            public sealed class ScalarOptions
            {
                /// <summary>Byte value.</summary>
                public byte ByteVal { get; set; } = 1;

                /// <summary>Signed byte value.</summary>
                public sbyte SByteVal { get; set; } = -1;

                /// <summary>Short value.</summary>
                public short ShortVal { get; set; } = 2;

                /// <summary>Unsigned short value.</summary>
                public ushort UShortVal { get; set; } = 3;

                /// <summary>Unsigned int value.</summary>
                public uint UIntVal { get; set; } = 4;

                /// <summary>Long value.</summary>
                public long LongVal { get; set; } = 5L;

                /// <summary>Unsigned long value.</summary>
                public ulong ULongVal { get; set; } = 6UL;

                /// <summary>Float value.</summary>
                public float FloatVal { get; set; } = 1.5f;

                /// <summary>Double value.</summary>
                public double DoubleVal { get; set; } = 2.5d;

                /// <summary>Decimal value.</summary>
                public decimal DecimalVal { get; set; } = 3.5m;

                /// <summary>Char value.</summary>
                public char Separator { get; set; } = ':';

                /// <summary>Guid value.</summary>
                public Guid CorrelationId { get; set; } = Guid.Empty;

                /// <summary>Uri value.</summary>
                public Uri Endpoint { get; set; } = new Uri("https://example.test/");

                /// <summary>Version value.</summary>
                public Version ApiVersion { get; set; } = new Version(1, 2);

                /// <summary>DateOnly value.</summary>
                public DateOnly EffectiveOn { get; set; } = new DateOnly(2026, 1, 2);

                /// <summary>TimeOnly value.</summary>
                public TimeOnly CutOff { get; set; } = new TimeOnly(8, 30, 0);

                /// <summary>DateTime value.</summary>
                public DateTime Created { get; set; } = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

                /// <summary>DateTimeOffset value.</summary>
                public DateTimeOffset UpdatedAt { get; set; } = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

                /// <summary>Culture value.</summary>
                public CultureInfo Culture { get; set; } = CultureInfo.InvariantCulture;

                /// <summary>Binary payload encoded as base64.</summary>
                public byte[]? RawKey { get; set; }

                /// <summary>Array of strings.</summary>
                public string[]? Aliases { get; set; }
            }
            """;

        var (dllPath, refs) = _CompileAssembly("ScalarProvider", source);
        var schemaJson = ConfigurationSchemaGenerator.Generate(dllPath, refs, refs);
        schemaJson.Should().NotBeNullOrWhiteSpace();

        using var doc = JsonDocument.Parse(schemaJson!);
        var section = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Scalars");

        section.GetProperty("description").GetString().Should().Contain("https://example.test/docs");

        var props = section.GetProperty("properties");
        props.GetProperty("ByteVal").GetProperty("default").GetInt32().Should().Be(1);
        props.GetProperty("DoubleVal").GetProperty("default").GetDouble().Should().Be(2.5);
        props.GetProperty("DecimalVal").GetProperty("default").GetDecimal().Should().Be(3.5m);
        props.GetProperty("Separator").GetProperty("default").GetString().Should().Be(":");
        props.GetProperty("Endpoint").GetProperty("default").GetString().Should().Be("https://example.test/");
        props.GetProperty("ApiVersion").GetProperty("default").GetString().Should().Be("1.2");
        props.GetProperty("EffectiveOn").GetProperty("default").GetString().Should().Be("2026-01-02");
        props.GetProperty("CutOff").GetProperty("default").GetString().Should().Be("08:30:00.0000000");
        props
            .GetProperty("RawKey")
            .GetProperty("type")
            .EnumerateArray()
            .Select(static x => x.GetString())
            .Should()
            .Contain("string");
        props
            .GetProperty("Aliases")
            .GetProperty("type")
            .EnumerateArray()
            .Select(static x => x.GetString())
            .Should()
            .Contain("array");
    }

    [Fact]
    public void should_omit_descriptions_when_the_xml_documentation_file_is_malformed()
    {
        const string source = """
            using Headless.ConfigurationSchema;

            [assembly: ConfigurationSchema("Headless:Broken", typeof(BrokenDocs.BrokenDocsOptions))]

            namespace BrokenDocs;

            /// <summary>Options whose documentation file is truncated.</summary>
            public sealed class BrokenDocsOptions
            {
                /// <summary>How many times to retry.</summary>
                public int Retries { get; set; } = 3;
            }
            """;

        var (dllPath, refs) = _CompileAssembly("BrokenDocsProvider", source);
        var xmlPath = Path.ChangeExtension(dllPath, ".xml");
        var documentation = File.ReadAllText(xmlPath);
        File.WriteAllText(xmlPath, documentation[..documentation.IndexOf("</members>", StringComparison.Ordinal)]);

        var schemaJson = ConfigurationSchemaGenerator.Generate(dllPath, refs, refs);

        using var doc = JsonDocument.Parse(schemaJson!);
        var section = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Broken");
        var retries = section.GetProperty("properties").GetProperty("Retries");

        section.TryGetProperty("description", out _).Should().BeFalse();
        retries.TryGetProperty("description", out _).Should().BeFalse();
        retries.GetProperty("default").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task should_emit_constructor_bound_properties_and_forbid_additional_properties_on_nested_objects()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using Headless.ConfigurationSchema;

            [assembly: ConfigurationSchema("Headless:CtorBound", typeof(CtorBound.CtorBoundOptions))]

            namespace CtorBound;

            /// <summary>A budget bound via its parameterized constructor.</summary>
            public sealed record QuotaBudget
            {
                public QuotaBudget(int limit, TimeSpan window)
                {
                    Limit = limit;
                    Window = window;
                }

                /// <summary>Maximum allowed attempts.</summary>
                public int Limit { get; }

                /// <summary>Window duration.</summary>
                public TimeSpan Window { get; }

                /// <summary>Optional lockout duration.</summary>
                public TimeSpan? Lockout { get; init; }

                /// <summary>Computed property not in constructor parameters; must stay omitted.</summary>
                public bool HasLockout => Lockout.HasValue;
            }

            public sealed class CtorBoundOptions
            {
                /// <summary>Named budgets.</summary>
                public IDictionary<string, QuotaBudget> Budgets { get; } =
                    new Dictionary<string, QuotaBudget>(StringComparer.Ordinal);
            }
            """;

        var (dllPath, refs) = _CompileAssembly("CtorBoundProvider", source);
        var schemaJson = ConfigurationSchemaGenerator.Generate(dllPath, refs, refs);
        schemaJson.Should().NotBeNullOrWhiteSpace();

        using var doc = JsonDocument.Parse(schemaJson!);
        var budgetSchema = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("CtorBound")
            .GetProperty("properties")
            .GetProperty("Budgets")
            .GetProperty("additionalProperties");

        budgetSchema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();

        var budgetProps = budgetSchema.GetProperty("properties");
        budgetProps.GetProperty("Limit").GetProperty("type").GetString().Should().Be("integer");
        budgetProps
            .GetProperty("Limit")
            .GetProperty("description")
            .GetString()
            .Should()
            .Be("Maximum allowed attempts.");
        budgetProps.GetProperty("Window").GetProperty("type").GetString().Should().Be("string");
        budgetProps.GetProperty("Window").GetProperty("description").GetString().Should().Be("Window duration.");
        budgetProps.TryGetProperty("Lockout", out _).Should().BeTrue();
        budgetProps.TryGetProperty("HasLockout", out _).Should().BeFalse();

        var schema = await JsonSchema.FromJsonAsync(schemaJson!, TestContext.Current.CancellationToken);
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "CtorBound": {
                      "Budgets": {
                        "login": { "Limit": 5, "Window": "00:05:00", "Lockout": "00:15:00" }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "CtorBound": {
                      "Budgets": {
                        "login": { "LimitTypo": 5 }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .NotBeEmpty();
    }

    [Theory]
    [InlineData("10675199.02:48:05.4775807", true)] // TimeSpan.MaxValue
    [InlineData("-10675199.02:48:05.4775808", true)] // TimeSpan.MinValue
    [InlineData("10675199", true)]
    [InlineData("00:00:30", true)]
    [InlineData("106751990.02:48:05", false)]
    [InlineData("106751990", false)]
    [InlineData("1.24:00:00", false)]
    [InlineData("00:00:05.47758070", false)]
    [InlineData("not-a-timespan", false)]
    public async Task should_accept_the_full_time_span_range_and_reject_malformed_values(string value, bool isValid)
    {
        const string source = """
            using System;
            using Headless.ConfigurationSchema;

            [assembly: ConfigurationSchema("Sample", typeof(Sample.SampleOptions))]

            namespace Sample;

            public sealed class SampleOptions
            {
                public TimeSpan Timeout { get; set; } = TimeSpan.MaxValue;
            }
            """;

        var (dllPath, refs) = _CompileAssembly("TimeSpanRangeProvider", source);
        var schemaJson = ConfigurationSchemaGenerator.Generate(dllPath, refs, refs);
        var schema = await JsonSchema.FromJsonAsync(schemaJson!, TestContext.Current.CancellationToken);

        var errors = schema.Validate($$"""{ "Sample": { "Timeout": "{{value}}" } }""");

        (errors.Count == 0).Should().Be(isValid);
    }

    [Fact]
    public void should_use_derived_property_default_when_hiding_base_property_with_new()
    {
        const string source = """
            using Headless.ConfigurationSchema;

            [assembly: ConfigurationSchema("Headless:Derived", typeof(Derived.DerivedOptions))]

            namespace Derived;

            public enum RunMode
            {
                Fast = 1,
                Reliable = 2,
            }

            public class BaseOptions
            {
                public int Timeout { get; set; } = 15;
                public int Mode { get; set; } = 1;
                public int WriteOnlyShadowed { get; set; } = 7;
            }

            public sealed class DerivedOptions : BaseOptions
            {
                public new int Timeout { get; set; } = 30;
                public new RunMode Mode { get; set; } = RunMode.Reliable;
                public new int WriteOnlyShadowed { set { _ = value; } }
            }
            """;

        var (dllPath, refs) = _CompileAssembly("DerivedShadowProvider", source);
        var schemaJson = ConfigurationSchemaGenerator.Generate(dllPath, refs, refs);
        schemaJson.Should().NotBeNullOrWhiteSpace();

        using var doc = JsonDocument.Parse(schemaJson!);
        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Derived")
            .GetProperty("properties");

        props.GetProperty("Timeout").GetProperty("default").GetInt32().Should().Be(30);
        props.GetProperty("Mode").GetProperty("default").GetString().Should().Be("Reliable");
        props.TryGetProperty("WriteOnlyShadowed", out _).Should().BeFalse();
    }

    [Fact]
    public async Task should_emit_non_string_keyed_dictionaries_as_objects_and_omit_unbindable_key_dictionaries()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using Headless.ConfigurationSchema;

            [assembly: ConfigurationSchema("Headless:Dicts", typeof(Dicts.DictOptions))]

            namespace Dicts;

            public enum TargetKind
            {
                Primary,
                Secondary,
            }

            public sealed class EndpointSettings
            {
                public int Retries { get; set; } = 3;
            }

            public sealed class ComplexKey
            {
                public string Name { get; set; } = "";
            }

            public sealed class DictOptions
            {
                public Dictionary<int, string> ById { get; } = [];
                public IDictionary<TargetKind, EndpointSettings> ByKind { get; } = new Dictionary<TargetKind, EndpointSettings>();
                public IReadOnlyDictionary<Guid, int> ByGuid { get; set; } = new Dictionary<Guid, int>();
                public Dictionary<ComplexKey, string> Unbindable { get; } = [];
            }
            """;

        var (dllPath, refs) = _CompileAssembly("NonStringDictProvider", source);
        var schemaJson = ConfigurationSchemaGenerator.Generate(dllPath, refs, refs);
        schemaJson.Should().NotBeNullOrWhiteSpace();

        using var doc = JsonDocument.Parse(schemaJson!);
        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Dicts")
            .GetProperty("properties");

        props.GetProperty("ById").GetProperty("type").GetString().Should().Be("object");
        props
            .GetProperty("ById")
            .GetProperty("additionalProperties")
            .GetProperty("type")
            .GetString()
            .Should()
            .Be("string");
        props.GetProperty("ByKind").GetProperty("type").GetString().Should().Be("object");
        props
            .GetProperty("ByKind")
            .GetProperty("additionalProperties")
            .GetProperty("type")
            .GetString()
            .Should()
            .Be("object");
        props.GetProperty("ByGuid").GetProperty("type").GetString().Should().Be("object");
        props
            .GetProperty("ByGuid")
            .GetProperty("additionalProperties")
            .GetProperty("type")
            .GetString()
            .Should()
            .Be("integer");
        props.TryGetProperty("Unbindable", out _).Should().BeFalse();

        var schema = await JsonSchema.FromJsonAsync(schemaJson!, TestContext.Current.CancellationToken);
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Dicts": {
                      "ById": { "1": "alpha" },
                      "ByKind": { "Primary": { "Retries": 5 } },
                      "ByGuid": { "00000000-0000-0000-0000-000000000000": 42 }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Dicts": {
                      "ById": [{ "Key": 1, "Value": "alpha" }]
                    }
                  }
                }
                """
            )
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_omit_enum_defaults_that_do_not_match_visible_schema_members()
    {
        const string source = """
            using System;
            using System.ComponentModel;
            using Headless.ConfigurationSchema;

            [assembly: ConfigurationSchema("Headless:Enums", typeof(Enums.EnumOptions))]

            namespace Enums;

            public enum NonZeroMode
            {
                Fast = 1,
                Reliable = 2,
            }

            [Flags]
            public enum NonZeroFlags
            {
                Trace = 1,
                Compress = 2,
            }

            public enum HiddenDefaultMode
            {
                [Obsolete("Legacy")]
                Legacy = 0,
                Active = 1,
                [EditorBrowsable(EditorBrowsableState.Never)]
                Secret = 2,
            }

            [Flags]
            public enum HiddenFlagMode
            {
                Active = 1,
                [Obsolete("Legacy")]
                Legacy = 2,
            }

            public sealed class EnumOptions
            {
                public NonZeroMode UninitializedMode { get; set; }
                public NonZeroMode ValidMode { get; set; } = NonZeroMode.Fast;
                public NonZeroFlags UninitializedFlags { get; set; }
                public NonZeroFlags ValidFlags { get; set; } = NonZeroFlags.Trace | NonZeroFlags.Compress;
                public HiddenDefaultMode ObsoleteDefault { get; set; } = HiddenDefaultMode.Legacy;
                public HiddenDefaultMode NonBrowsableDefault { get; set; } = HiddenDefaultMode.Secret;
                public HiddenFlagMode MixedHiddenFlags { get; set; } = HiddenFlagMode.Active | HiddenFlagMode.Legacy;
                public HiddenFlagMode VisibleFlags { get; set; } = HiddenFlagMode.Active;
            }
            """;

        var (dllPath, refs) = _CompileAssembly("EnumDefaultProvider", source);
        var schemaJson = ConfigurationSchemaGenerator.Generate(dllPath, refs, refs);
        schemaJson.Should().NotBeNullOrWhiteSpace();

        using var doc = JsonDocument.Parse(schemaJson!);
        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Enums")
            .GetProperty("properties");

        props.GetProperty("UninitializedMode").TryGetProperty("default", out _).Should().BeFalse();
        props.GetProperty("ValidMode").GetProperty("default").GetString().Should().Be("Fast");
        props.GetProperty("UninitializedFlags").TryGetProperty("default", out _).Should().BeFalse();
        props.GetProperty("ValidFlags").GetProperty("default").GetString().Should().Be("Trace, Compress");
        props.GetProperty("ObsoleteDefault").TryGetProperty("default", out _).Should().BeFalse();
        props.GetProperty("NonBrowsableDefault").TryGetProperty("default", out _).Should().BeFalse();
        props.GetProperty("MixedHiddenFlags").TryGetProperty("default", out _).Should().BeFalse();
        props.GetProperty("VisibleFlags").GetProperty("default").GetString().Should().Be("Active");
    }

    [Fact]
    public void should_omit_non_finite_floating_point_defaults_without_failing_generation()
    {
        const string source = """
            using Headless.ConfigurationSchema;

            [assembly: ConfigurationSchema("Headless:Floats", typeof(Floats.FloatOptions))]

            namespace Floats;

            public sealed class FloatOptions
            {
                public double PosInfDouble { get; set; } = double.PositiveInfinity;
                public double NegInfDouble { get; set; } = double.NegativeInfinity;
                public double NanDouble { get; set; } = double.NaN;
                public double FiniteDouble { get; set; } = 2.5;
                public float PosInfFloat { get; set; } = float.PositiveInfinity;
                public float NegInfFloat { get; set; } = float.NegativeInfinity;
                public float NanFloat { get; set; } = float.NaN;
                public float FiniteFloat { get; set; } = 1.5f;
            }
            """;

        var (dllPath, refs) = _CompileAssembly("NonFiniteFloatProvider", source);
        var schemaJson = ConfigurationSchemaGenerator.Generate(dllPath, refs, refs);
        schemaJson.Should().NotBeNullOrWhiteSpace();

        using var doc = JsonDocument.Parse(schemaJson!);
        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Floats")
            .GetProperty("properties");

        props.GetProperty("PosInfDouble").TryGetProperty("default", out _).Should().BeFalse();
        props.GetProperty("NegInfDouble").TryGetProperty("default", out _).Should().BeFalse();
        props.GetProperty("NanDouble").TryGetProperty("default", out _).Should().BeFalse();
        props.GetProperty("FiniteDouble").GetProperty("default").GetDouble().Should().Be(2.5);
        props.GetProperty("PosInfFloat").TryGetProperty("default", out _).Should().BeFalse();
        props.GetProperty("NegInfFloat").TryGetProperty("default", out _).Should().BeFalse();
        props.GetProperty("NanFloat").TryGetProperty("default", out _).Should().BeFalse();
        props.GetProperty("FiniteFloat").GetProperty("default").GetSingle().Should().Be(1.5f);
    }

    [Fact]
    public async Task should_not_overwrite_definitions_for_duplicate_named_sections_or_closed_generics()
    {
        const string source = """
            using Headless.ConfigurationSchema;

            [assembly: ConfigurationSchema("Headless:First", typeof(Defs.SharedOptions), AllowNamedSections = true, ExclusionPaths = ["SecretA"])]
            [assembly: ConfigurationSchema("Headless:Second Section", typeof(Defs.SharedOptions), AllowNamedSections = true, ExclusionPaths = ["SecretB"])]
            [assembly: ConfigurationSchema("Headless:GenAlpha", typeof(Defs.GenericOptions<Defs.AlphaPayload>), AllowNamedSections = true)]
            [assembly: ConfigurationSchema("Headless:GenBeta", typeof(Defs.GenericOptions<Defs.BetaPayload>), AllowNamedSections = true)]

            namespace Defs;

            public sealed class SharedOptions
            {
                public string? SecretA { get; set; }
                public string? SecretB { get; set; }
            }

            public sealed class AlphaPayload
            {
                public string AlphaKey { get; set; } = "";
            }

            public sealed class BetaPayload
            {
                public int BetaCount { get; set; } = 1;
            }

            public sealed class GenericOptions<TPayload>
            {
                public TPayload? Payload { get; set; }
            }
            """;

        var (dllPath, refs) = _CompileAssembly("DefinitionsCollisionProvider", source);
        var schemaJson = ConfigurationSchemaGenerator.Generate(dllPath, refs, refs);
        schemaJson.Should().NotBeNullOrWhiteSpace();

        using var doc = JsonDocument.Parse(schemaJson!);
        var headless = doc.RootElement.GetProperty("properties").GetProperty("Headless").GetProperty("properties");
        var firstRef = headless
            .GetProperty("First")
            .GetProperty("additionalProperties")
            .GetProperty("$ref")
            .GetString();
        var secondRef = headless
            .GetProperty("Second Section")
            .GetProperty("additionalProperties")
            .GetProperty("$ref")
            .GetString();
        var alphaRef = headless
            .GetProperty("GenAlpha")
            .GetProperty("additionalProperties")
            .GetProperty("$ref")
            .GetString();
        var betaRef = headless
            .GetProperty("GenBeta")
            .GetProperty("additionalProperties")
            .GetProperty("$ref")
            .GetString();

        firstRef.Should().NotBe(secondRef);
        alphaRef.Should().NotBe(betaRef);

        var schema = await JsonSchema.FromJsonAsync(schemaJson!, TestContext.Current.CancellationToken);

        schema.Validate("""{ "Headless": { "First": { "named": { "SecretB": "ok" } } } }""").Should().BeEmpty();
        schema.Validate("""{ "Headless": { "First": { "named": { "SecretA": "bad" } } } }""").Should().NotBeEmpty();
        schema
            .Validate("""{ "Headless": { "Second Section": { "named": { "SecretA": "ok" } } } }""")
            .Should()
            .BeEmpty();
        schema
            .Validate("""{ "Headless": { "Second Section": { "named": { "SecretB": "bad" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "GenAlpha": { "named": { "Payload": { "AlphaKey": "x" } } } } }""")
            .Should()
            .BeEmpty();
        schema
            .Validate("""{ "Headless": { "GenAlpha": { "named": { "Payload": { "BetaCount": 2 } } } } }""")
            .Should()
            .NotBeEmpty();
        schema
            .Validate("""{ "Headless": { "GenBeta": { "named": { "Payload": { "BetaCount": 2 } } } } }""")
            .Should()
            .BeEmpty();
        schema
            .Validate("""{ "Headless": { "GenBeta": { "named": { "Payload": { "AlphaKey": "x" } } } } }""")
            .Should()
            .NotBeEmpty();
    }

    private (string DllPath, string[] ReferencePaths) _CompileAssembly(string assemblyName, string source)
    {
        var attributeSource = File.ReadAllText(RepositoryFiles.FullPath("eng/ConfigurationSchemaAttribute.cs"));
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var syntaxTrees = new[]
        {
            CSharpSyntaxTree.ParseText(attributeSource, parseOptions),
            CSharpSyntaxTree.ParseText(source, parseOptions),
        };

        var trustedAssemblies = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!.Split(
            Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries
        );

        var references = trustedAssemblies.Select(static path => MetadataReference.CreateFromFile(path)).ToArray();

        var compilation = CSharpCompilation.Create(
            assemblyName,
            syntaxTrees,
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );

        var dllPath = Path.Combine(_tempDir, $"{assemblyName}.dll");
        var xmlPath = Path.Combine(_tempDir, $"{assemblyName}.xml");

        using var dllStream = File.Create(dllPath);
        using var xmlStream = File.Create(xmlPath);
        var emitResult = compilation.Emit(dllStream, xmlDocumentationStream: xmlStream);

        emitResult
            .Success.Should()
            .BeTrue(string.Join(Environment.NewLine, emitResult.Diagnostics.Select(static d => d.ToString())));

        return (dllPath, trustedAssemblies);
    }
}
