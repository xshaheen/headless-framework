// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Maximum widths of stored session fields across all providers.</summary>
[PublicAPI]
public static class SessionFieldLimits
{
    public const int TenantIdMaxLength = 64;
    public const int RealmMaxLength = 128;
    public const int SubjectIdMaxLength = 128;
    public const int AccountIdMaxLength = 128;
    public const int AccountTypeMaxLength = 64;
    public const int KeyIdMaxLength = 64;
    public const int ImpersonationReasonMaxLength = 512;
    public const int RevocationDetailMaxLength = 256;
    public const int MaxActorChainDepth = 8;
}
