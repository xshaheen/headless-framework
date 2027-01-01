// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Authentication;
using Headless.Payments.Paymob;
using Headless.Primitives;
using Headless.Tabular;
using Headless.Testing.Tests;
using File = System.IO.File;

namespace Tests;

/// <summary>
/// The kind of every entry of the framework's error catalogs. The kind decides the HTTP status, so an entry filed under
/// another kind changes the answer a client gets; the table makes that a visible edit.
/// </summary>
public sealed class CatalogErrorKindTests : TestBase
{
    // The packages whose codes are not on the g:, auth:, or user: wire contract, or that no HTTP package references, are
    // not among the shared anchors, but their errors decide a status all the same.
    private static readonly IReadOnlyList<Type> _Anchors =
    [
        .. FrameworkErrorCodes.AssemblyAnchors,
        typeof(AuthenticationErrors),
        typeof(PaymobErrors),
        typeof(TabularErrors),
        typeof(TabularImportsErrors),
    ];

    private static readonly IReadOnlyDictionary<Type, string[]> _CodesByKind = new Dictionary<Type, string[]>
    {
        [typeof(InvalidRequestError)] =
        [
            "cash_out:invalid_request",
            "g:captcha_required",
            "g:idempotency_body_too_large",
            "g:idempotency_key_malformed",
            "g:idempotency_key_required",
            "g:if_match_invalid",
            "g:if_match_required",
            "g:if_none_match_invalid",
            "g:invalid_captcha",
            "g:invalid_parameter_value",
            "g:tabular_byte_limit_exceeded",
            "g:tabular_column_limit_exceeded",
            "g:tabular_formula_error",
            "g:tabular_import_handler_not_found",
            "g:tabular_import_invalid_headers",
            "g:tabular_field_length_exceeded",
            "g:tabular_invalid_archive",
            "g:tabular_invalid_encoding",
            "g:tabular_malformed_record",
            "g:tabular_record_length_exceeded",
            "g:tabular_retained_memory_limit_exceeded",
            "g:tabular_row_limit_exceeded",
            "g:tabular_sheet_not_found",
            "g:tabular_unsupported_encoding",
            "g:tabular_unsupported_format",
            "g:tabular_zip_central_directory_limit_exceeded",
            "g:tabular_zip_entry_limit_exceeded",
            "g:tabular_zip_ratio_exceeded",
            "g:tabular_zip_uncompressed_limit_exceeded",
            "g:tenant_identifier_invalid",
        ],
        [typeof(ValidationError)] =
        [
            "auth:invalid_email",
            "auth:invalid_login_identifier",
            "auth:invalid_role",
            "auth:invalid_username",
            "auth:password_mismatch",
            "auth:password_requires_digit",
            "auth:password_requires_lower",
            "auth:password_requires_non_alphanumeric",
            "auth:password_requires_unique_chars",
            "auth:password_requires_upper",
            "auth:password_too_short",
            "auth:used_before_password",
            "cash:invalid_etisalat_number",
            "cash:invalid_orange_number",
            "cash:invalid_vodafone_number",
            "cash:invalid_wallet_phone_number",
            "g:contains_scripts",
            "g:disallowed_culture",
            "g:file_greater_than_or_equal_to",
            "g:file_less_than_or_equal_to",
            "g:file_not_empty",
            "g:file_unexpected_content_type",
            "g:file_unexpected_signature",
            "g:invalid_base64",
            "g:invalid_country_code",
            "g:invalid_culture",
            "g:invalid_egyptian_national_id",
            "g:invalid_enum_name",
            "g:invalid_hex_color",
            "g:invalid_ip",
            "g:invalid_ipv4",
            "g:invalid_ipv6",
            "g:invalid_latitude",
            "g:invalid_localized_culture",
            "g:invalid_longitude",
            "g:invalid_mobile_number",
            "g:invalid_origin_format",
            "g:invalid_origin_path",
            "g:invalid_origin_scheme",
            "g:invalid_origin_trailing_slash",
            "g:invalid_phone_number",
            "g:invalid_slug",
            "g:invalid_url",
            "g:invalid_username",
            "g:invalid_zip_code",
            "g:local_phone_number",
            "g:maximum_elements",
            "g:minimum_age",
            "g:minimum_elements",
            "g:missing_required_culture",
            "g:missing_required_cultures",
            "g:missing_translation",
            "g:must_be_in_future",
            "g:must_be_in_past",
            "g:must_not_be_in_future",
            "g:must_not_be_in_past",
            "g:not_trimmed",
            "g:only_decimals",
            "g:only_numbers",
            "g:schedule_policy_rejected",
            "g:translation_max_length",
            "g:translation_min_length",
            "g:unique_elements",
        ],
        [typeof(UnauthenticatedError)] =
        [
            "auth:impersonation_inactive",
            "auth:invalid_login_token",
            "auth:login_failed",
            "auth:login_requires_confirmation",
            "auth:login_requires_two_factor",
            "auth:refresh_token_reused",
            "auth:session_inactive",
            "auth:user_locked_out",
        ],
        [typeof(ForbiddenError)] =
        [
            "auth:cross_site_request",
            "auth:impersonation_not_allowed",
            "auth:step_up_required",
            "g:tenant_disabled",
            "g:tenant_identifier_mismatch",
            "g:tenant_mismatch",
            "g:tenant_required",
        ],
        [typeof(NotFoundError)] =
        [
            "auth:login_not_found",
            "g:schedule_policy_not_found",
            "g:tabular_import_not_found",
            "g:tenant_resolution_failed",
            "g:tenant_unknown",
        ],
        [typeof(ConflictError)] =
        [
            "auth:already_in_role",
            "auth:already_unlocked",
            "auth:challenge_attempts_exceeded",
            "auth:challenge_invalid",
            "auth:duplicate_role_name",
            "auth:email_already_confirmed",
            "auth:email_already_linked",
            "auth:email_already_linked_to_other_user",
            "auth:expired_token",
            "auth:invalid_token",
            "auth:lockout_not_enabled",
            "auth:login_already_linked",
            "auth:not_in_role",
            "auth:recovery_code_redemption_failed",
            "auth:refresh_conflict",
            "auth:remove_password_requires_alternate_login",
            "auth:user_already_has_password",
            "auth:user_requires_alternate_login_or_password",
            "cash:no_etisalat_cash",
            "cash:no_vodafone_cash",
            "cash_in:declined",
            "cash_in:outcome_unknown",
            "cash_out:insufficient_funds",
            "cash_out:outcome_unknown",
            "g:concurrency_failure",
            "g:cross_tenant_write",
            "g:feature_currently_not_available",
            "g:feature_not_defined",
            "g:feature_provider_not_allowed",
            "g:feature_provider_not_found",
            "g:feature_provider_readonly",
            "g:feature_version_mismatch",
            "g:idempotency_in_flight",
            "g:idempotency_in_flight_timeout",
            "g:idempotency_key_reused",
            "g:idempotency_response_too_large",
            "g:permission_disabled",
            "g:permission_not_defined",
            "g:permission_provider_not_allowed",
            "g:permission_provider_not_allowed_for_some",
            "g:permission_provider_not_found",
            "g:permission_some_disabled",
            "g:permission_some_not_defined",
            "g:permission_version_mismatch",
            "g:schedule_policy_in_use",
            "g:setting_decryption_failed",
            "g:setting_not_defined",
            "g:setting_provider_not_allowed",
            "g:setting_provider_not_found",
            "g:setting_provider_readonly",
            "g:setting_scope_not_allowed",
            "g:setting_tenant_not_available",
            "g:setting_user_not_available",
            "g:setting_version_mismatch",
            "g:tabular_import_blob_missing",
            "g:tabular_import_expired",
            "g:tabular_import_has_invalid_rows",
            "g:tabular_import_hash_mismatch",
            "g:tabular_import_invalid_state",
            "g:tabular_import_lease_conflict",
            "g:unique_violation",
            "g:unknown_error",
            "user:already_blocked",
            "user:already_unblocked",
            "user:duplicate_email",
            "user:duplicate_username",
            "user:duplicated_national_id",
            "user:duplicated_phone_number",
            "user:phone_number_already_linked",
            "user:phone_number_already_linked_to_other_user",
        ],
        [typeof(RateLimitedError)] =
        [
            "auth:request_forget_password_attempts_exceeded",
            "auth:request_forget_password_cooldown",
            "auth:request_verify_email_attempts_exceeded",
            "auth:request_verify_email_cooldown",
        ],
        [typeof(UnavailableError)] =
        [
            "auth:login_token_validation_failed",
            "cash_in:provider_connection_failed",
            "cash_out:provider_connection_failed",
            "cash_out:provider_down",
            "g:captcha_unavailable",
            "g:resource_busy",
        ],
    };

    [Fact]
    public void should_return_the_pinned_kind_when_a_catalog_method_is_called()
    {
        var expected = _CodesByKind.SelectMany(kind => kind.Value.Select(code => $"{code} -> {kind.Key.Name}"));

        var actual = _Catalogs()
            .SelectMany(_ReadEntries)
            .SelectMany(entry => entry.Kinds.Select(kind => $"{entry.Code} -> {kind.Name}"));

        actual.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public void should_cover_every_error_catalog_in_src()
    {
        var covered = _Catalogs().Select(type => type.FullName!).ToHashSet(StringComparer.Ordinal);
        var declared = RepositoryFiles
            .Scan("src/**/*.en.res.json")
            .Select(_ReadErrorCatalogName)
            .OfType<string>()
            .ToList();

        declared.Should().NotBeEmpty();
        declared
            .Should()
            .BeEquivalentTo(
                covered,
                "a catalog this project does not reference has no pinned kinds: reference its package and add an anchor"
            );
    }

    private static string? _ReadErrorCatalogName(string file)
    {
        using var catalog = JsonDocument.Parse(File.ReadAllText(RepositoryFiles.FullPath(file)));
        var root = catalog.RootElement;

        return root.TryGetProperty("errors", out _)
            ? $"{root.GetProperty("namespace").GetString()}.{root.GetProperty("name").GetString()}Errors"
            : null;
    }

    private static List<Type> _Catalogs()
    {
        return
        [
            .. _Anchors
                .Select(anchor => anchor.Assembly)
                .Distinct()
                .SelectMany(assembly => assembly.GetExportedTypes())
                .Where(type =>
                    !type.IsNested
                    && type.GetNestedType("Codes") is not null
                    && type.Name.EndsWith("Errors", StringComparison.Ordinal)
                ),
        ];
    }

    // The member of a group is declared twice: Catalog.Group.Member() and Catalog.Codes.Group.Member.
    private static IEnumerable<(string Code, IReadOnlyList<Type> Kinds)> _ReadEntries(Type catalog)
    {
        return read(catalog, catalog.GetNestedType("Codes")!);

        static IEnumerable<(string Code, IReadOnlyList<Type> Kinds)> read(Type methods, Type codes)
        {
            foreach (var constant in codes.GetFields().Where(field => field.IsLiteral))
            {
                var kinds = methods
                    .GetMethods()
                    .Where(method =>
                        method.IsStatic && string.Equals(method.Name, constant.Name, StringComparison.Ordinal)
                    )
                    .Select(method => method.ReturnType)
                    .Distinct()
                    .ToList();

                // An entry without a method would drop out of the comparison, so it stands as its own mismatch.
                yield return ((string)constant.GetRawConstantValue()!, kinds.Count > 0 ? kinds : [typeof(void)]);
            }

            foreach (var group in codes.GetNestedTypes())
            {
                foreach (var entry in read(methods.GetNestedType(group.Name)!, group))
                {
                    yield return entry;
                }
            }
        }
    }
}
