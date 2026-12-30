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

    [Fact]
    public void should_merge_descriptions_for_error_and_message_codes_and_clear_on_disagreement()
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
                [],
                "Order was already cancelled."
            ),
            new(
                "order:agreed",
                ResourceCatalogKind.Error,
                "PkgB",
                "PkgB.OrderErrors.Codes",
                "Agreed",
                "OrderErrors",
                [],
                "Order was already cancelled."
            ),
            new(
                "order:disagreed",
                ResourceCatalogKind.Error,
                "PkgA",
                "PkgA.OrderErrors.Codes",
                "Disagreed",
                "OrderErrors",
                [],
                "Description A."
            ),
            new(
                "order:disagreed",
                ResourceCatalogKind.Error,
                "PkgB",
                "PkgB.OrderErrors.Codes",
                "Disagreed",
                "OrderErrors",
                [],
                "Description B."
            ),
            new(
                "order:disagreed",
                ResourceCatalogKind.Error,
                "PkgC",
                "PkgC.OrderErrors.Codes",
                "Disagreed",
                "OrderErrors",
                [],
                "Description A."
            ),
            new(
                "order:partial_desc",
                ResourceCatalogKind.Error,
                "PkgA",
                "PkgA.OrderErrors.Codes",
                "PartialDesc",
                "OrderErrors",
                [],
                "Only PkgA describes this."
            ),
            new(
                "order:partial_desc",
                ResourceCatalogKind.Error,
                "PkgB",
                "PkgB.OrderErrors.Codes",
                "PartialDesc",
                "OrderErrors",
                [],
                Description: null
            ),
            new(
                "order:created",
                ResourceCatalogKind.Message,
                "PkgA",
                "PkgA.OrderMessages.Codes",
                "Created",
                "OrderMessages",
                Params: null,
                Description: "Emitted when an order is created."
            ),
            new(
                "order:msg_conflict",
                ResourceCatalogKind.Message,
                "PkgA",
                "PkgA.OrderMessages.Codes",
                "MsgConflict",
                "OrderMessages",
                Params: null,
                Description: "Message A."
            ),
            new(
                "order:msg_conflict",
                ResourceCatalogKind.Message,
                "PkgB",
                "PkgB.OrderMessages.Codes",
                "MsgConflict",
                "OrderMessages",
                Params: null,
                Description: "Message B."
            ),
        ];

        var errors = HeadlessWireContract.ReadErrorCodes(entries, []).ToDictionary(c => c.Code, StringComparer.Ordinal);
        errors["order:agreed"].Description.Should().Be("Order was already cancelled.");
        errors["order:disagreed"].Description.Should().BeNull();
        errors["order:partial_desc"].Description.Should().Be("Only PkgA describes this.");

        var messages = HeadlessWireContract.ReadMessageCodes(entries).ToDictionary(c => c.Code, StringComparer.Ordinal);
        messages["order:created"].Description.Should().Be("Emitted when an order is created.");
        messages["order:msg_conflict"].Description.Should().BeNull();
    }

    private static class LegacySharedErrorCodes
    {
        public const string Shared = "order:shared";
    }
}
