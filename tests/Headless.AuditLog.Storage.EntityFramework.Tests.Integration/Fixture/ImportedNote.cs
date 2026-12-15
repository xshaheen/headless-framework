// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Headless.Primitives;

namespace Tests.Fixture;

public sealed class ImportedNote : ICreateAudit<UserId>
{
    public Guid Id { get; set; }

    public string Name { get; set; } = "";

    public DateTimeOffset CreatedAt { get; private init; }

    public UserId? CreatedById { get; private init; }
}
