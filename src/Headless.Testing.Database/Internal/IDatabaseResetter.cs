// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;

namespace Headless.Testing.Database.Internal;

internal interface IDatabaseResetter
{
    Task ResetAsync(DbConnection connection, CancellationToken cancellationToken);
}
