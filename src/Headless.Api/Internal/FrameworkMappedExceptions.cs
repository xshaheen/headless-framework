// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using FluentValidation;
using Headless.MultiTenancy;
using Microsoft.AspNetCore.Http;

namespace Headless.Api;

/// <summary>
/// Single source of truth for the framework-mapped exceptions handled by <see cref="HeadlessApiExceptionHandler"/>
/// and guarded against user override by <see cref="HeadlessProblemDetailsOptions.MapException{TException}"/>.
/// </summary>
internal static class FrameworkMappedExceptions
{
    public const string DbUpdateConcurrencyExceptionFullName =
        "Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException";

    public const string DbUpdateExceptionFullName = "Microsoft.EntityFrameworkCore.DbUpdateException";

    // Sealed, so an exact name match is complete; matched by name so this package references no lock package.
    public const string LockAcquisitionTimeoutExceptionFullName =
        "Headless.DistributedLocks.LockAcquisitionTimeoutException";

    // Every exception type whose handler case runs before HeadlessProblemDetailsOptions.TryGetMapping, so a user
    // registration for any of them (or a derived type) would be shadowed.
    private static readonly Type[] _FrameworkExceptions =
    [
        typeof(OperationCanceledException),
        typeof(MissingTenantContextException),
        typeof(UnauthorizedException),
        typeof(ForbiddenException),
        typeof(ConflictException),
        typeof(TooManyRequestsException),
        typeof(IfMatchRequiredException),
        typeof(IfMatchInvalidException),
        typeof(PreconditionFailedException),
        typeof(ValidationException),
        typeof(EntityNotFoundException),
        typeof(CrossTenantWriteException),
        typeof(TenantMismatchException),
        typeof(ServiceUnavailableException),
        typeof(ErrorException),
        typeof(TimeoutException),
        typeof(NotImplementedException),
        typeof(BadHttpRequestException),
    ];

    // Matched by full name in the handler, because this package references neither EF Core nor the lock package.
    // Includes DbUpdateException because unique-constraint violations are caught before user mappings.
    private static readonly string[] _FrameworkExceptionNames =
    [
        DbUpdateConcurrencyExceptionFullName,
        DbUpdateExceptionFullName,
        LockAcquisitionTimeoutExceptionFullName,
    ];

    // Cached per concrete exception type to avoid re-walking the inheritance chain on every hit.
    // ConditionalWeakTable lets entries (and their owning AssemblyLoadContext) unload when the
    // exception type is no longer referenced elsewhere.
    private static readonly ConditionalWeakTable<Type, StrongBox<bool>> _DbUpdateConcurrencyTypeCache = [];

    private static readonly ConditionalWeakTable<
        Type,
        StrongBox<bool>
    >.CreateValueCallback _DbUpdateConcurrencyFactory = static type =>
        _MatchesExceptionFullName(type, DbUpdateConcurrencyExceptionFullName);

    private static readonly ConditionalWeakTable<Type, StrongBox<bool>> _DbUpdateTypeCache = [];

    private static readonly ConditionalWeakTable<Type, StrongBox<bool>>.CreateValueCallback _DbUpdateFactory =
        static type => _MatchesExceptionFullName(type, DbUpdateExceptionFullName);

    public static bool IsDbUpdateConcurrencyException(Exception exception) =>
        _DbUpdateConcurrencyTypeCache.GetValue(exception.GetType(), _DbUpdateConcurrencyFactory).Value;

    public static bool IsDbUpdateException(Exception exception) =>
        _DbUpdateTypeCache.GetValue(exception.GetType(), _DbUpdateFactory).Value;

    public static bool IsLockAcquisitionTimeout(Exception exception) =>
        string.Equals(exception.GetType().FullName, LockAcquisitionTimeoutExceptionFullName, StringComparison.Ordinal);

    public static bool IsFrameworkMapped(Type type)
    {
        if (Array.Exists(_FrameworkExceptions, known => known.IsAssignableFrom(type)))
        {
            return true;
        }

        for (var current = type; current is not null && current != typeof(Exception); current = current.BaseType)
        {
            if (
                Array.Exists(_FrameworkExceptionNames, name =>
                    string.Equals(current.FullName, name, StringComparison.Ordinal)
                )
            )
            {
                return true;
            }
        }

        return false;
    }

    private static StrongBox<bool> _MatchesExceptionFullName(Type type, string fullName)
    {
        for (var t = type; t is not null && t != typeof(Exception); t = t.BaseType)
        {
            if (string.Equals(t.FullName, fullName, StringComparison.Ordinal))
            {
                return new StrongBox<bool>(value: true);
            }
        }

        return new StrongBox<bool>(value: false);
    }
}
