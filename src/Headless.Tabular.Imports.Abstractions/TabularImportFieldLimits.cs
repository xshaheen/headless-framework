// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular;

/// <summary>Portable length limits enforced across every tabular import ledger provider (InMemory, PostgreSQL, SQL Server).</summary>
public static class TabularImportFieldLimits
{
    public const int TenantIdMaxLength = 128;
    public const int ImportIdMaxLength = 128;
    public const int ImportTypeMaxLength = 128;
    public const int BlobContainerMaxLength = 128;
    public const int BlobPathMaxLength = 512;
    public const int FileNameMaxLength = 256;
    public const int ContentSha256Length = 64;
    public const int OwnerIdMaxLength = 128;
    public const int ConfirmedByMaxLength = 128;
    public const int CultureNameMaxLength = 64;
    public const int FailureCodeMaxLength = 128;
    public const int FailureMessageMaxLength = 1024;
    public const int RowResultColumnMaxLength = 128;
    public const int RowResultCodeMaxLength = 128;
    public const int MetadataMaxEntries = 32;
    public const int MetadataKeyMaxLength = 128;
    public const int MetadataValueMaxLength = 1024;
}
