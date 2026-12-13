// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests.Primitives;

public sealed class BidiTextTests : TestBase
{
    [Fact]
    public void should_wrap_non_empty_strings_with_unicode_isolate_marks()
    {
        BidiText.IsolateLtr("ORD-123").Should().Be("\u2066ORD-123\u2069");
        BidiText.IsolateRtl("مرحبا").Should().Be("\u2067مرحبا\u2069");
        BidiText.IsolateAuto("2026-01-01").Should().Be("\u20682026-01-01\u2069");

        BidiText.IsolateLtr("").Should().BeEmpty();
        BidiText.IsolateRtl("").Should().BeEmpty();
        BidiText.IsolateAuto("").Should().BeEmpty();
    }

    [Fact]
    public void should_isolate_ltr_only_for_rtl_cultures()
    {
        var ar = CultureInfo.GetCultureInfo("ar");
        var en = CultureInfo.GetCultureInfo("en");

        BidiText.IsRightToLeft(ar).Should().BeTrue();
        BidiText.IsRightToLeft(en).Should().BeFalse();

        BidiText.IsolateLtrIfRtl("-150.00", ar).Should().Be("\u2066-150.00\u2069");
        BidiText.IsolateLtrIfRtl("-150.00", en).Should().Be("-150.00");
        BidiText.IsolateLtrIfRtl(-150.5m, ar, CultureInfo.InvariantCulture).Should().Be("\u2066-150.5\u2069");
        BidiText.IsolateLtrIfRtl(-150.5m, en, CultureInfo.InvariantCulture).Should().Be("-150.5");
    }

    [Fact]
    public void should_validate_resource_catalog_attribute_type()
    {
        var valid = new ResourceCatalogAttribute(typeof(TestCatalog));
        valid.CatalogType.Should().Be<TestCatalog>();
        valid.CreateCatalog().Entries.Should().ContainSingle().Which.QualifiedName.Should().Be("Tests.Catalog.Codes.A");

        var invalid = () => new ResourceCatalogAttribute(typeof(string));
        invalid.Should().Throw<ArgumentException>();

        var localizerAttr = new GenerateErrorLocalizerAttribute(typeof(TestCatalog));
        localizerAttr.CatalogTypes.Should().ContainSingle().Which.Should().Be<TestCatalog>();
    }

    private sealed class TestCatalog : IResourceCatalog
    {
        public IReadOnlyList<ResourceCatalogEntry> Entries { get; } =
        [new("test:a", ResourceCatalogKind.Error, "Tests", "Tests.Catalog.Codes", "A", "Catalog")];
    }
}
