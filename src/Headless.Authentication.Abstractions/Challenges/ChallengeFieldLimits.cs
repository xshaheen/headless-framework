// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Maximum widths of stored challenge fields across all providers.</summary>
public static class ChallengeFieldLimits
{
    public const int TenantIdMaxLength = 64;
    public const int PurposeMaxLength = 128;
    public const int TargetMaxLength = 320;
    public const int SubjectIdMaxLength = 128;
    public const int SubjectStampMaxLength = 256;
    public const int KeyIdMaxLength = 64;
    public const int SecretMaxLength = 512;

    /// <summary>The most subjects one <see cref="ChallengeListQuery"/> can name.</summary>
    public const int ListSubjectIdsMaxCount = 500;

    /// <summary>The most subjects one <see cref="ChallengeDeleteRequest"/> can name.</summary>
    public const int DeleteSubjectIdsMaxCount = 500;

    /// <summary>The largest page one <see cref="ChallengeListQuery"/> can ask for.</summary>
    public const int ListLimitMax = 500;
}
