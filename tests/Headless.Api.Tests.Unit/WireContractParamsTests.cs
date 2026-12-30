// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests;

public sealed class WireContractParamsTests : TestBase
{
    [Fact]
    public void should_preserve_params_when_duplicate_catalog_entries_agree_and_clear_when_they_disagree()
    {
        ResourceCatalogEntry[] entries =
        [
            new(
                "order:agreed",
                ResourceCatalogKind.Error,
                "PkgA",
                "PkgA.OrderErrors.Codes",
                "Agreed",
                "OrderErrors",
                [new("limit", ResourceCatalogParamType.Int)]
            ),
            new(
                "order:agreed",
                ResourceCatalogKind.Error,
                "PkgB",
                "PkgB.OrderErrors.Codes",
                "Agreed",
                "OrderErrors",
                [new("limit", ResourceCatalogParamType.Int)]
            ),
            new(
                "order:conflict",
                ResourceCatalogKind.Error,
                "PkgA",
                "PkgA.OrderErrors.Codes",
                "Conflict",
                "OrderErrors",
                [new("limit", ResourceCatalogParamType.Int)]
            ),
            new(
                "order:conflict",
                ResourceCatalogKind.Error,
                "PkgB",
                "PkgB.OrderErrors.Codes",
                "Conflict",
                "OrderErrors",
                [new("count", ResourceCatalogParamType.Long)]
            ),
            new(
                "order:conflict",
                ResourceCatalogKind.Error,
                "PkgC",
                "PkgC.OrderErrors.Codes",
                "Conflict",
                "OrderErrors",
                [new("limit", ResourceCatalogParamType.Int)]
            ),
        ];

        var codes = HeadlessWireContract.ReadErrorCodes(entries, []).ToDictionary(c => c.Code, StringComparer.Ordinal);

        codes["order:agreed"].Params.Should().Equal(new ResourceCatalogParam("limit", ResourceCatalogParamType.Int));
        codes["order:conflict"].Params.Should().BeNull();
    }

    [Fact]
    public void should_keep_generated_catalog_params_when_merged_with_handwritten_catalog_or_error_codes_class()
    {
        ResourceCatalogEntry[] entries =
        [
            new(
                "order:shared",
                ResourceCatalogKind.Error,
                "PkgA",
                "PkgA.OrderErrors.Codes",
                "Shared",
                "OrderErrors",
                [new("orderId", ResourceCatalogParamType.Guid)]
            ),
            new(
                "order:shared",
                ResourceCatalogKind.Error,
                "PkgB",
                "PkgB.LegacyErrorCodes",
                "Shared",
                "LegacyErrorCodes",
                Params: null
            ),
            new(
                "order:handwritten_only",
                ResourceCatalogKind.Error,
                "PkgB",
                "PkgB.LegacyErrorCodes",
                "HandwrittenOnly",
                "LegacyErrorCodes",
                Params: null
            ),
        ];

        var codes = HeadlessWireContract
            .ReadErrorCodes(entries, [typeof(LegacySharedErrorCodes)])
            .ToDictionary(c => c.Code, StringComparer.Ordinal);

        codes["order:shared"].Params.Should().Equal(new ResourceCatalogParam("orderId", ResourceCatalogParamType.Guid));
        codes["order:shared"].Constants.Should().HaveCount(3);
        codes["order:handwritten_only"].Params.Should().BeNull();
    }

    private static class LegacySharedErrorCodes
    {
        public const string Shared = "order:shared";
    }
}
