// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Headless.Jobs;

/// <summary>
/// The SQLite form of <see cref="JobsInstantConverter"/>. EF Core cannot compare or sort a <see cref="DateTimeOffset"/>
/// on SQLite, so the column holds the UTC date and time without an offset, in the text SQLite's own clock functions
/// produce.
/// </summary>
internal sealed class JobsSqliteInstantConverter()
    : ValueConverter<DateTimeOffset, DateTime>(
        static value => value.UtcDateTime,
        static value => JobsStoreClock.AsInstant(value)
    );
