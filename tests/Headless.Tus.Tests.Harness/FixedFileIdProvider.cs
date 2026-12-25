// Copyright (c) Mahmoud Shaheen. All rights reserved.

using tusdotnet.Interfaces;

namespace Tests;

/// <summary>An id provider an application wrote that hands out the same id every time.</summary>
public sealed class FixedFileIdProvider(string fileId) : ITusFileIdProvider
{
    public Task<string> CreateId(string metadata)
    {
        return Task.FromResult(fileId);
    }

    public Task<bool> ValidateId(string fileId)
    {
        return Task.FromResult(true);
    }
}
