// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Headless.AuditLog;
using Headless.Checks;
using Headless.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Internal;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Headless.EntityFramework;

internal sealed class EfAuditChangeCapture(
    IOptions<AuditLogOptions> options,
    ILogger<EfAuditChangeCapture>? logger = null
) : IAuditChangeCapture, IAuditEntityIdResolver
{
    // Optional logger at parity with the sibling save-pipeline services (HeadlessAuditPersistence,
    // HeadlessSaveChangesPipeline): callers wiring this capture by hand — tests, minimal hosts — need not
    // register ILogger<T>. Defaults to NullLogger rather than forcing an AddLogging() dependency.
    private readonly ILogger<EfAuditChangeCapture> _logger = logger ?? NullLogger<EfAuditChangeCapture>.Instance;

    // Filter verdicts are memoized per delegate INSTANCE rather than globally per Type: two hosts (or two
    // options snapshots) can supply different EntityFilter/PropertyFilter delegates, so a Type-only key
    // would leak one filter's verdict into another's. Keying the outer weak table on the delegate keeps each
    // filter's memo private and releases it together with the options snapshot that owns it. These must be
    // static — this capture is registered Scoped, so instance caches would be thrown away every request and
    // the user-supplied delegates would re-run on every save.
    private static readonly ConditionalWeakTable<
        Func<Type, bool>,
        ConcurrentDictionary<Type, bool>
    > _EntityFilterCache = [];

    private static readonly ConditionalWeakTable<
        Func<Type, bool>,
        ConcurrentDictionary<Type, bool>
    >.CreateValueCallback _CreateEntityFilterMemo = static _ => new ConcurrentDictionary<Type, bool>();

    // EF metadata annotations are frozen once the model is built, so an entity type's audit policy is a pure
    // function of the metadata instance. An owned entry resolves its policy from the runtime principal on every save,
    // so the policy is memoized on that instance; the weak table releases the memo when the model is collected.
    private static readonly ConditionalWeakTable<IEntityType, EntityAuditPolicy> _EntityPolicyCache = [];

    private static readonly ConditionalWeakTable<
        IEntityType,
        EntityAuditPolicy
    >.CreateValueCallback _CreateEntityPolicy = static entityType => new EntityAuditPolicy(
        HeadlessAuditPolicyResolver.FindConfiguredIsAudited(entityType)
    );

    // Which properties of an entity type are captured, and how, depends only on the frozen model and the options, so it
    // is resolved once per entity type and options instance instead of per property on every save.
    private const string _CapturePlanAnnotation = "Headless:AuditLog:CapturePlan";

    // Deferred store-generated value resolution, keyed on the produced data object itself so
    // interleaved captures on the same scoped instance (e.g. a domain-event handler saving a
    // second DbContext mid-save) cannot clobber each other's state. Entries intentionally stay
    // registered after resolution so execution-strategy retries can re-resolve; the table
    // releases them together with their data objects.
    private readonly ConditionalWeakTable<AuditLogEntryData, DeferredEntryResolution> _deferredResolutions = [];

    private bool _hasLoggedDisabledWarning;

    /// <inheritdoc />
    public IReadOnlyList<AuditLogEntryData> CaptureChanges(IEnumerable<object> entries, AuditCaptureContext context)
    {
        Argument.IsNotNull(entries);
        Argument.IsNotNull(context);

        var opts = options.Value;
        if (!opts.IsEnabled)
        {
            _LogDisabledWarningOnce();
            return [];
        }

        List<AuditLogEntryData>? result = null;

        foreach (var obj in entries)
        {
            if (obj is not EntityEntry entry)
            {
                continue;
            }

            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
            {
                continue;
            }

            try
            {
                var plan = _GetCapturePlan(entry.Metadata, opts);

                if (!_ShouldAudit(entry, plan, opts))
                {
                    continue;
                }

                var data = _CaptureEntry(entry, plan, opts, context);

                if (data is not null)
                {
                    result ??= [];
                    result.Add(data);
                }
            }
            catch (Exception e)
                when (e is not OptionsValidationException && opts.CaptureErrorStrategy == CaptureErrorStrategy.Continue)
            {
                // Continue-only: under CaptureErrorStrategy.Throw the failure propagates so the
                // save aborts instead of committing an entity change without its audit row.
                _logger.LogAuditCaptureFailed(e, entry.Metadata.ClrType.FullName);
            }
        }

        return result ?? [];
    }

    /// <inheritdoc />
    public void ResolveEntityIds(IReadOnlyList<AuditLogEntryData> entries)
    {
        Argument.IsNotNull(entries);

        foreach (var data in entries)
        {
            if (!_deferredResolutions.TryGetValue(data, out var resolution))
            {
                continue;
            }

            if (resolution.ResolveEntityId)
            {
                var (_, entityId) = _GetEntityIdentity(resolution.Entry);
                data.EntityId = entityId;
            }

            if (resolution.TemporaryValuePatches is not null)
            {
                foreach (var patch in resolution.TemporaryValuePatches)
                {
                    patch.Target[patch.PropertyName] = patch.Property.CurrentValue;
                }
            }
        }
    }

    /// <inheritdoc />
    public bool RequiresDeferredResolution(AuditLogEntryData entry)
    {
        Argument.IsNotNull(entry);

        return _deferredResolutions.TryGetValue(entry, out _);
    }

    // The identity is final when every property it is built from already holds its real value. A key the store
    // generates is temporary, or still the CLR default when a database default (not an EF generator) fills it.
    private static bool _IdentityNeedsStoreValue(EntityEntry entry, AuditCapturePlan plan)
    {
        foreach (var keyProperty in plan.KeyProperties)
        {
            var property = entry.Property(keyProperty.Metadata);

            if (property.IsTemporary)
            {
                return true;
            }

            if (
                keyProperty.ValueGeneratedOnAdd
                && (property.CurrentValue is null || Equals(property.CurrentValue, keyProperty.DefaultValue))
            )
            {
                return true;
            }
        }

        return false;
    }

    private void _LogDisabledWarningOnce()
    {
        if (_hasLoggedDisabledWarning)
        {
            return;
        }

        _hasLoggedDisabledWarning = true;
        _logger.LogAuditDisabled();
    }

    private static bool _ShouldAudit(EntityEntry entry, AuditCapturePlan plan, AuditLogOptions opts)
    {
        return plan.IsAudited ?? _ShouldAudit(_GetPolicyEntityType(entry), opts);
    }

    private static bool _ShouldAudit(IEntityType policyEntityType, AuditLogOptions opts)
    {
        var configured = _EntityPolicyCache.GetValue(policyEntityType, _CreateEntityPolicy).IsAudited;

        return (configured ?? opts.AuditByDefault) && !_ShouldExcludeEntity(policyEntityType.ClrType, opts);
    }

    private static AuditCapturePlan _GetCapturePlan(IEntityType entityType, AuditLogOptions opts)
    {
        // An options reload yields a new instance, which builds a new plan; concurrent first saves may each build one.
        if (
            entityType.FindRuntimeAnnotationValue(_CapturePlanAnnotation) is AuditCapturePlan plan
            && ReferenceEquals(plan.Options, opts)
        )
        {
            return plan;
        }

        plan = _CreateCapturePlan(entityType, opts);
        entityType.SetRuntimeAnnotation(_CapturePlanAnnotation, plan);

        return plan;
    }

    private static AuditCapturePlan _CreateCapturePlan(IEntityType entityType, AuditLogOptions opts)
    {
        var clrType = entityType.ClrType;
        var properties = new List<CapturedProperty>();

        var keyProperties = entityType.IsOwned()
            ? entityType.FindOwnership()!.Properties
            : entityType.FindPrimaryKey()?.Properties;

        CapturedKeyProperty[] capturedKeyProperties;

        if (keyProperties is { Count: > 0 })
        {
            capturedKeyProperties = new CapturedKeyProperty[keyProperties.Count];

            for (var i = 0; i < keyProperties.Count; i++)
            {
                var keyProperty = keyProperties[i];
                var valueGeneratedOnAdd = keyProperty.ValueGenerated.HasFlag(ValueGenerated.OnAdd);
                capturedKeyProperties[i] = new CapturedKeyProperty(
                    keyProperty,
                    valueGeneratedOnAdd,
                    valueGeneratedOnAdd ? keyProperty.ClrType.GetDefaultValue() : null
                );
            }
        }
        else
        {
            capturedKeyProperties = [];
        }

        foreach (var path in HeadlessAuditPolicyResolver.GetAuditableProperties(entityType))
        {
            var policy = HeadlessAuditPolicyResolver.ResolveProperty(path, clrType, opts);

            if (policy.IsCaptured)
            {
                // Capture runs against the runtime model, whose metadata implements the IProperty and IComplexProperty the entry API takes.
                var propertyMetadata = (IProperty)path.Property;
                IComplexProperty[] complexChain = [.. path.ComplexChain.Cast<IComplexProperty>()];
                var valueGeneratedOnAddKey = false;
                object? defaultValue = null;

                if (complexChain.Length == 0)
                {
                    foreach (var keyProperty in capturedKeyProperties)
                    {
                        if (keyProperty.ValueGeneratedOnAdd && ReferenceEquals(keyProperty.Metadata, propertyMetadata))
                        {
                            valueGeneratedOnAddKey = true;
                            defaultValue = keyProperty.DefaultValue;
                            break;
                        }
                    }
                }

                properties.Add(
                    new CapturedProperty(
                        propertyMetadata,
                        policy,
                        path.Path,
                        complexChain,
                        valueGeneratedOnAddKey,
                        defaultValue
                    )
                );
            }
        }

        // An owned type's policy comes from the runtime principal of each entry, so it is not decided here.
        bool? isAudited = entityType.IsOwned() ? null : _ShouldAudit(entityType, opts);

        return new AuditCapturePlan(opts, isAudited, [.. properties], capturedKeyProperties);
    }

    private static IEntityType _GetPolicyEntityType(EntityEntry entry)
    {
        if (!entry.Metadata.IsOwned())
        {
            return entry.Metadata;
        }

#pragma warning disable EF1001 // Internal EF Core API usage.
        // EF metadata points to the declared base principal; the exact tracked entry is required to recover
        // the runtime principal when one CLR instance participates in multiple owned navigations.
        var stateManager = entry.Context.GetDependencies().StateManager;
        var internalEntry = entry.GetInfrastructure();

        while (entry.Metadata.IsOwned())
        {
            var ownership = entry.Metadata.FindOwnership()!;
            var principal = stateManager.FindPrincipal(internalEntry, ownership);

            if (principal is null)
            {
                // The ownership of a runtime entity type points at runtime entity types, so the owner is one too.
                return (IEntityType)HeadlessAuditPolicyResolver.GetOwnerFromMetadata(entry.Metadata);
            }

            entry = principal.ToEntityEntry();
            internalEntry = principal;
        }
#pragma warning restore EF1001

        return entry.Metadata;
    }

    private static bool _ShouldExcludeEntity(Type clrType, AuditLogOptions opts)
    {
        var filter = opts.EntityFilter;

        if (filter is null)
        {
            return false;
        }

        return _EntityFilterCache
            .GetValue(filter, _CreateEntityFilterMemo)
            .GetOrAdd(clrType, static (type, f) => f(type), filter);
    }

    private AuditLogEntryData? _CaptureEntry(
        EntityEntry entry,
        AuditCapturePlan plan,
        AuditLogOptions opts,
        AuditCaptureContext context
    )
    {
        var clrType = entry.Metadata.ClrType;

        AuditChangeType? changeType = entry.State switch
        {
            EntityState.Added => AuditChangeType.Created,
            EntityState.Modified => AuditChangeType.Updated,
            EntityState.Deleted => AuditChangeType.Deleted,
            _ => null,
        };

        if (changeType is null)
        {
            return null;
        }

        var hasUnknownOriginals =
            changeType == AuditChangeType.Updated
            && entry.Context is IHeadlessDbContextRuntimeOwner owner
            && owner.Runtime.HasUnknownOriginalValues(entry);

        var oldValues = new Dictionary<string, object?>(StringComparer.Ordinal);
        var newValues = new Dictionary<string, object?>(StringComparer.Ordinal);
        var changedFields = new List<string>();
        var actionContext = new ActionContext();
        List<TemporaryValuePatch>? temporaryValuePatches = null;

        foreach (
            var (metadata, policy, propertyName, complexChain, valueGeneratedOnAddKey, defaultValue) in plan.Properties
        )
        {
            var property = _GetPropertyEntry(entry, metadata, complexChain);

            _CaptureActionFlags(actionContext, propertyName, property);

            var isChanged =
                changeType == AuditChangeType.Updated
                    ? (hasUnknownOriginals ? property.IsModified : _HasValueChanged(property))
                    : property.IsModified;

            if (policy.IsSensitive)
            {
                var strategy = policy.SensitiveDataStrategy!.Value;
                _ApplySensitiveValues(
                    changeType.Value,
                    strategy,
                    property,
                    opts,
                    clrType,
                    propertyName,
                    oldValues,
                    newValues,
                    changedFields,
                    isChanged,
                    includeOldValue: !hasUnknownOriginals
                );
                continue;
            }

            // Normal property
            _ApplyValues(
                changeType.Value,
                oldValues,
                newValues,
                changedFields,
                propertyName,
                property.OriginalValue,
                property.CurrentValue,
                isChanged,
                includeOldValue: !hasUnknownOriginals
            );

            // Store-generated keys (either EF temporary values or database defaults still at CLR default) and FKs
            // pointing at just-added principals do not hold their final value until SaveChanges runs; remember where
            // the value landed so ResolveEntityIds can patch in the real value post-save.
            var needsDeferredValue =
                property.IsTemporary
                || (
                    changeType is AuditChangeType.Created
                    && valueGeneratedOnAddKey
                    && (property.CurrentValue is null || Equals(property.CurrentValue, defaultValue))
                );

            if (
                needsDeferredValue
                && (changeType is AuditChangeType.Created || (changeType is AuditChangeType.Updated && isChanged))
            )
            {
                (temporaryValuePatches ??= []).Add(new TemporaryValuePatch(newValues, propertyName, property));
            }
        }

        // Skip updates with no real changed fields
        if (changeType == AuditChangeType.Updated && changedFields.Count == 0)
        {
            return null;
        }

        var action = _DetermineAction(changeType.Value, actionContext);
        var (entityType, entityId) = _GetEntityIdentity(entry);

        var data = new AuditLogEntryData
        {
            UserId = context.UserId,
            AccountId = context.AccountId,
            TenantId = context.TenantId,
            IpAddress = context.IpAddress,
            UserAgent = context.UserAgent,
            CorrelationId = context.CorrelationId,
            Action = action,
            ChangeType = changeType,
            EntityType = entityType,
            EntityId = entityId,
            OldValues = changeType == AuditChangeType.Created ? null : (oldValues.Count > 0 ? oldValues : null),
            NewValues = changeType == AuditChangeType.Deleted ? null : (newValues.Count > 0 ? newValues : null),
            ChangedFields = changedFields.Count > 0 ? changedFields : null,
            CreatedAt = context.Timestamp,
        };

        // Created entries whose key the store assigns need EntityId re-resolution once it does; a Created entry with a
        // client-assigned key is already complete. Any entry may additionally carry temporary property values that
        // need patching post-save.
        var resolveEntityId = changeType is AuditChangeType.Created && _IdentityNeedsStoreValue(entry, plan);

        if (resolveEntityId || temporaryValuePatches is not null)
        {
            _deferredResolutions.Add(data, new DeferredEntryResolution(entry, resolveEntityId, temporaryValuePatches));
        }

        return data;
    }

    private static PropertyEntry _GetPropertyEntry(
        EntityEntry entry,
        IProperty metadata,
        IComplexProperty[] complexChain
    )
    {
        if (complexChain.Length == 0)
        {
            return entry.Property(metadata);
        }

        var complex = entry.ComplexProperty(complexChain[0]);

        for (var i = 1; i < complexChain.Length; i++)
        {
            complex = complex.ComplexProperty(complexChain[i]);
        }

        return complex.Property(metadata);
    }

    private static void _CaptureActionFlags(ActionContext context, string propertyName, PropertyEntry property)
    {
        if (!property.IsModified)
        {
            return;
        }

        if (string.Equals(propertyName, nameof(IDeleteAudit.IsDeleted), StringComparison.Ordinal))
        {
            var nowDeleted = property.CurrentValue is true;
            var wasDeleted = property.OriginalValue is true;

            context.IsSoftDeleted = !wasDeleted && nowDeleted;
            context.IsRestored = wasDeleted && !nowDeleted;
        }
    }

    private static string _DetermineAction(AuditChangeType changeType, ActionContext context)
    {
        if (changeType == AuditChangeType.Updated)
        {
            if (context.IsSoftDeleted)
            {
                return AuditActionNames.SoftDeleted;
            }

            if (context.IsRestored)
            {
                return AuditActionNames.Restored;
            }
        }

        return changeType switch
        {
            AuditChangeType.Created => AuditActionNames.Created,
            AuditChangeType.Updated => AuditActionNames.Updated,
            AuditChangeType.Deleted => AuditActionNames.Deleted,
            _ => AuditActionNames.Unknown,
        };
    }

    /// <summary>
    /// Returns <see langword="true"/> when EF marked the property modified and its value actually moved. Full-entity
    /// updates such as <c>DbContext.Update</c> or ASP.NET Core Identity's <c>UserManager.UpdateAsync</c> mark every
    /// property modified even when its value stayed identical; checking the property's EF <c>ValueComparer</c> keeps
    /// unchanged fields out of <c>ChangedFields</c>, <c>OldValues</c>, and <c>NewValues</c>.
    /// </summary>
    private static bool _HasValueChanged(PropertyEntry property)
    {
        if (!property.IsModified)
        {
            return false;
        }

        if (property.IsTemporary)
        {
            return true;
        }

        var comparer = property.Metadata.GetValueComparer();

        return comparer is not null
            ? !comparer.Equals(property.OriginalValue, property.CurrentValue)
            : !Equals(property.OriginalValue, property.CurrentValue);
    }

    private void _ApplySensitiveValues(
        AuditChangeType changeType,
        SensitiveDataStrategy strategy,
        PropertyEntry property,
        AuditLogOptions opts,
        Type clrType,
        string propertyName,
        Dictionary<string, object?> oldValues,
        Dictionary<string, object?> newValues,
        List<string> changedFields,
        bool isChanged,
        bool includeOldValue
    )
    {
        if (changeType == AuditChangeType.Updated && !isChanged)
        {
            return;
        }

        switch (strategy)
        {
            case SensitiveDataStrategy.Exclude:
                return;

            case SensitiveDataStrategy.Redact:
                _ApplyValues(
                    changeType,
                    oldValues,
                    newValues,
                    changedFields,
                    propertyName,
                    "***",
                    "***",
                    isChanged,
                    includeOldValue
                );
                break;

            case SensitiveDataStrategy.Transform:
                var transformer = opts.SensitiveValueTransformer
                    ?? throw new OptionsValidationException(
                        nameof(AuditLogOptions),
                        typeof(AuditLogOptions),
                        ["SensitiveValueTransformer must be configured when SensitiveDataStrategy is Transform."]
                    );

                try
                {
                    var entityTypeName = clrType.FullName ?? clrType.Name;
                    var transformedNew =
                        changeType != AuditChangeType.Deleted
                            ? transformer(
                                new SensitiveValueContext(
                                    entityTypeName,
                                    propertyName,
                                    property.Metadata.ClrType,
                                    property.CurrentValue
                                )
                            )
                            : null;
                    var transformedOld =
                        changeType != AuditChangeType.Created && includeOldValue
                            ? transformer(
                                new SensitiveValueContext(
                                    entityTypeName,
                                    propertyName,
                                    property.Metadata.ClrType,
                                    property.OriginalValue
                                )
                            )
                            : null;

                    _ApplyValues(
                        changeType,
                        oldValues,
                        newValues,
                        changedFields,
                        propertyName,
                        transformedOld,
                        transformedNew,
                        isChanged,
                        includeOldValue
                    );
                }
                catch (Exception ex)
                {
                    // Only the exception type is logged: the transformer received the raw value, so its message,
                    // data, or inner exception can carry the very value this strategy exists to keep out of logs.
                    _logger.LogSensitiveTransformerFailed(
                        clrType.FullName ?? clrType.Name,
                        propertyName,
                        ex.GetType().FullName ?? ex.GetType().Name
                    );

                    _ApplyValues(
                        changeType,
                        oldValues,
                        newValues,
                        changedFields,
                        propertyName,
                        "***",
                        "***",
                        isChanged,
                        includeOldValue
                    );
                }

                break;

            default:
                throw new InvalidOperationException($"Unsupported sensitive data strategy '{strategy}'.");
        }
    }

    private static void _ApplyValues(
        AuditChangeType changeType,
        Dictionary<string, object?> oldValues,
        Dictionary<string, object?> newValues,
        List<string> changedFields,
        string propertyName,
        object? oldValue,
        object? newValue,
        bool isModified,
        bool includeOldValue
    )
    {
        switch (changeType)
        {
            case AuditChangeType.Created:
                newValues[propertyName] = newValue;
                break;

            case AuditChangeType.Deleted:
                oldValues[propertyName] = oldValue;
                break;

            case AuditChangeType.Updated when isModified:
                if (includeOldValue)
                {
                    oldValues[propertyName] = oldValue;
                }

                newValues[propertyName] = newValue;
                changedFields.Add(propertyName);
                break;
        }
    }

    private static (string? entityType, string? entityId) _GetEntityIdentity(EntityEntry entry)
    {
        if (entry.Metadata.IsOwned())
        {
            var ownership = entry.Metadata.FindOwnership()!;
            var ownerType = ownership.PrincipalEntityType.ClrType;
            var ownedType = entry.Metadata.ClrType;

            var entityType = $"{ownerType.FullName}.{ownedType.Name}";

            return (entityType, _FormatEntityId(entry, ownership.Properties));
        }

        var key = entry.Metadata.FindPrimaryKey();

        if (key is null)
        {
            return (entry.Metadata.ClrType.FullName, null);
        }

        return (entry.Metadata.ClrType.FullName, _FormatEntityId(entry, key.Properties));
    }

    // Runs once per audited entry, so the common single-column key reads its one value without building arrays, and
    // every read goes through the property metadata instead of a by-name lookup.
    private static string? _FormatEntityId(EntityEntry entry, IReadOnlyList<IProperty> properties)
    {
        if (properties.Count == 0)
        {
            return null;
        }

        if (properties.Count == 1)
        {
            return _FormatKeyValue(entry.Property(properties[0]).CurrentValue);
        }

        var values = new string?[properties.Count];

        for (var i = 0; i < values.Length; i++)
        {
            values[i] = _FormatKeyValue(entry.Property(properties[i]).CurrentValue);
        }

        return JsonSerializer.Serialize(values);
    }

    private static string? _FormatKeyValue(object? value)
    {
        // Numeric source-generated primitives implement IConvertible but not IFormattable, and their ToString()
        // reads CultureInfo.CurrentCulture.
        return value switch
        {
            null => null,
            IFormattable formattable => formattable.ToString(format: null, CultureInfo.InvariantCulture),
            IConvertible convertible => convertible.ToString(CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };
    }

    /// <summary>Annotation-derived audit policy for one entity type, memoized on its metadata instance.</summary>
    private sealed record EntityAuditPolicy(bool? IsAudited);

    /// <summary>
    /// The captured properties of one entity type in declaration order, and whether the type is audited at all, for one
    /// options instance. <see cref="IsAudited"/> is <see langword="null"/> for an owned type, whose policy comes from
    /// the runtime principal of each entry.
    /// </summary>
    private sealed record AuditCapturePlan(
        AuditLogOptions Options,
        bool? IsAudited,
        CapturedProperty[] Properties,
        CapturedKeyProperty[] KeyProperties
    );

    private readonly record struct CapturedKeyProperty(
        IProperty Metadata,
        bool ValueGeneratedOnAdd,
        object? DefaultValue
    );

    /// <summary>
    /// One captured scalar property: <see cref="Path"/> is the name its values are recorded under (dotted for a complex
    /// type's property), and <see cref="ComplexChain"/> the complex properties the entry walks to reach it.
    /// </summary>
    private readonly record struct CapturedProperty(
        IProperty Metadata,
        AuditPropertyPolicy Policy,
        string Path,
        IComplexProperty[] ComplexChain,
        bool ValueGeneratedOnAddKey,
        object? DefaultValue
    );

    private sealed record DeferredEntryResolution(
        EntityEntry Entry,
        bool ResolveEntityId,
        List<TemporaryValuePatch>? TemporaryValuePatches
    );

    private readonly record struct TemporaryValuePatch(
        Dictionary<string, object?> Target,
        string PropertyName,
        PropertyEntry Property
    );

    private sealed class ActionContext
    {
        public bool IsSoftDeleted { get; set; }

        public bool IsRestored { get; set; }
    }
}

internal static partial class EfAuditChangeCaptureLog
{
    // Error, not Warning: with CaptureErrorStrategy.Continue this entity's change is about to be
    // persisted without its audit row — operators must see that in logs.
    [LoggerMessage(
        EventId = 1,
        EventName = "AuditCaptureFailed",
        Level = LogLevel.Error,
        Message = "Audit capture failed for entity {EntityType}. Audit entry skipped; entity save continues."
    )]
    internal static partial void LogAuditCaptureFailed(this ILogger logger, Exception exception, string? entityType);

    [LoggerMessage(
        EventId = 2,
        EventName = "AuditDisabled",
        Level = LogLevel.Warning,
        Message = "Audit logging is disabled. Set AuditLogOptions.IsEnabled = true to enable audit capture."
    )]
    internal static partial void LogAuditDisabled(this ILogger logger);

    [LoggerMessage(
        EventId = 3,
        EventName = "SensitiveTransformerFailed",
        Level = LogLevel.Warning,
        Message = "Sensitive value transformer threw {ExceptionType} for {EntityType}.{PropertyName}. Falling back to Redact."
    )]
    internal static partial void LogSensitiveTransformerFailed(
        this ILogger logger,
        string entityType,
        string propertyName,
        string exceptionType
    );
}
