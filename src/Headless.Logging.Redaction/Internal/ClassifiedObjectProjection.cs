// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq.Expressions;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Compliance.Classification;
using Microsoft.Extensions.Compliance.Redaction;

namespace Headless.Logging.Internal;

/// <summary>
/// Replaces a logged object that carries a classified member, directly or through a nested value, with a redacted text
/// form before any provider prints it.
/// </summary>
/// <remarks>
/// <para>
/// Under Microsoft.Extensions.Logging a provider prints an object hole, <c>{@Value}</c> included, through the object's
/// <c>ToString()</c>, so a record's <c>[PrivateData]</c> member would reach the console and the exporter raw.
/// </para>
/// <para>
/// The projection never shows more than the provider would have printed. A record with the compiler's <c>ToString()</c>,
/// or a value captured as <c>{@Name}</c>, becomes <c>Type { Member = value, ... }</c> with classified members redacted.
/// Any other type becomes its type name, which is what the default <c>ToString()</c> prints, so an override that might
/// print a member is not trusted.
/// </para>
/// <para>
/// A type whose members are all scalar or sealed, and unclassified all the way down, is remembered as safe and costs one
/// lookup afterwards. A member declared as <see cref="object"/>, an interface, or a type that can be derived from is checked by
/// the value it holds, because that value can be a classified type.
/// </para>
/// <para>
/// The walk stops below a fixed depth and fails closed there: a value it does not reach is printed as its type name,
/// unless its type alone shows it is safe.
/// </para>
/// <para>
/// Only a materialized collection is read. A sequence that is not one (a LINQ query, an iterator, an EF Core
/// <c>DbSet</c> or any other <see cref="IQueryable"/>) is never enumerated: enumerating it inside a log call could run a
/// database query or throw, so it prints as its type name. An exception is never walked. Its members can lead to
/// graphs such as the EF Core change tracker and context. A captured exception reaches the provider as text from
/// <c>ToString()</c>, so a provider that destructures captured values cannot read those members. A getter or an
/// enumerator that throws prints a message naming the exception type and never fails the log call.
/// </para>
/// <para>
/// Some types are never walked because reading their members has effects: a task's <c>Result</c> blocks, a
/// <c>Lazy&lt;T&gt;</c>'s <c>Value</c> runs its factory, a cancellation token's <c>WaitHandle</c> allocates, and an EF Core
/// context, an entry, or a lazy-loading entity runs queries from its getters. They print as their type name. Each getter
/// runs at most once per log call, and one log call reads a bounded number of values and prints a bounded amount of text;
/// past either budget a value prints as its type name. Anything else that throws during the walk turns the whole value into
/// a placeholder naming the exception type.
/// </para>
/// </remarks>
internal sealed class ClassifiedObjectProjection(IRedactorProvider redactorProvider)
{
    internal const int MaxDepth = 8;

    // A sequence is read this far and no further, so one log call never walks an unbounded or huge collection.
    internal const int MaxElements = 100;

    internal const string Truncated = "...";

    // One log call looks at this many values at most, so a wide graph costs a bounded walk rather than one that grows
    // with the product of its collection sizes.
    private const int _MaxVisits = 4096;

    // One log call prints at most this much text; a value reached past it prints as its type name.
    private const int _MaxChars = 32 * 1024;

    // Reflection metadata does not depend on the redactor provider, so it is shared across instances.
    private static readonly ConcurrentDictionary<Type, TypeShape> _Shapes = new();

    /// <summary>
    /// Whether every value a slot declared as <paramref name="type"/> can hold is safe, decided once per type. A slot
    /// declared as <see cref="object"/> or a type that can be derived from is not: its value decides.
    /// </summary>
    public static bool IsStaticallySafe(Type type) =>
        _DeclaredSafe.GetOrAdd(type, static t => _IsStaticallySafeDeclared(t, []));

    private static readonly ConcurrentDictionary<Type, bool> _DeclaredSafe = new();

    /// <summary>
    /// Fast scalar check that rules out primitives, strings, enums, and common framework value types before the shape
    /// lookup.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MayNeedProjection(object value) =>
        Type.GetTypeCode(value.GetType()) == TypeCode.Object
        && value is not (Guid or DateTimeOffset or TimeSpan or DateOnly or TimeOnly);

    /// <summary>
    /// Whether <paramref name="type"/> has a classification on itself, an unshown classified member, or any own member
    /// that is classified or not statically safe. Decided once per type.
    /// </summary>
    internal static bool HasOwnMembersToCheck(Type type) => _GetShape(type).HasOwnMembersToCheck;

    /// <summary>
    /// Projects a pair-sequence state when the state type itself is classified, has an unshown classified member, or
    /// holds a classified value in one of its own members. The sequence's elements are never read, because the named
    /// pass handles them separately.
    /// </summary>
    public bool TryProjectOwnMembers(object? value, out string projection)
    {
        projection = null!;

        if (value is null || !MayNeedProjection(value))
        {
            return false;
        }

        Walk? walk = null;

        try
        {
            var shape = _GetShape(value.GetType());

            if (!shape.HasOwnMembersToCheck)
            {
                return false;
            }

            walk = _cachedWalk ?? new Walk();
            _cachedWalk = null;

            if (!_NeedsOwnMembers(value, shape, walk))
            {
                return false;
            }

            _ProjectOwnMembers(value, shape, walk);
            var builder = walk.Builder;
            projection = builder.Length > _MaxChars ? builder.ToString(0, _MaxChars) + Truncated : builder.ToString();

            return true;
        }
#pragma warning disable CA1031 // A log call is the boundary: a state whose members, redactor, or metadata throw is replaced, never rethrown into the caller.
        catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
        {
            projection = RedactionFailure.Text(value, ex);

            return true;
        }
        finally
        {
            if (walk is not null && walk.TryReset())
            {
                _cachedWalk = walk;
            }
        }
    }

    /// <summary>
    /// Returns the projected text when <paramref name="value"/> needs one; otherwise <see langword="false"/> and no
    /// allocation.
    /// </summary>
    /// <param name="value">The logged value.</param>
    /// <param name="captured">The hole was written <c>{@Name}</c>, so members may be shown.</param>
    /// <param name="projection">The redacted text form.</param>
    public bool TryProject(object? value, bool captured, out string projection)
    {
        projection = null!;

        // Most logged values are strings, numbers, dates, GUIDs, and enums: rule them out before the shape lookup,
        // which every entry would otherwise pay once per value.
        if (value is null || !MayNeedProjection(value))
        {
            return false;
        }

        Walk? walk = null;

        try
        {
            // A safe type is decided before any walk state is allocated, so the common case stays allocation-free.
            var shape = _GetShape(value.GetType());

            // `{@Name}` asks for the members, which a type whose ToString prints only its name would otherwise lose.
            var expand = captured && shape.ExpandsWhenCaptured;

            if ((shape.Kind == ShapeKind.Safe && !expand) || (shape.Kind == ShapeKind.Exception && !captured))
            {
                return false;
            }

            // The thread's walk is taken out of its slot while in use: a getter or redactor that logs projects with a
            // walk of its own instead of clearing this one halfway through.
            walk = _cachedWalk ?? new Walk();
            _cachedWalk = null;

            if (!expand && !_Needs(value, captured, 0, walk, inProjection: false))
            {
                return false;
            }

            _Project(value, captured, 0, walk);
            var builder = walk.Builder;

            // A single long member can overshoot the budget between checks; the text is cut there.
            projection = builder.Length > _MaxChars ? builder.ToString(0, _MaxChars) + Truncated : builder.ToString();

            return true;
        }
#pragma warning disable CA1031 // A log call is the boundary: a value whose ToString, redactor, or metadata throws is replaced, never rethrown into the caller.
        catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
        {
            projection = RedactionFailure.Text(value, ex);

            return true;
        }
        finally
        {
            if (walk is not null && walk.TryReset())
            {
                _cachedWalk = walk;
            }
        }
    }

    private static bool _NeedsOwnMembers(object value, TypeShape shape, Walk walk)
    {
        if (shape.Kind == ShapeKind.TypeClassified || shape.AlwaysProject)
        {
            return true;
        }

        walk.Seen.Add(value);

        foreach (var member in shape.Members)
        {
            if (member.Classifications is not null)
            {
                return true;
            }

            if (member.StaticallySafe)
            {
                continue;
            }

            if (!_TryGet(member, value, walk, out var nested))
            {
                return true;
            }

            if (nested is not null && _Needs(nested, captured: false, depth: 1, walk, inProjection: false))
            {
                return true;
            }
        }

        return false;
    }

    private void _ProjectOwnMembers(object value, TypeShape shape, Walk walk)
    {
        if (shape.Kind == ShapeKind.TypeClassified)
        {
            walk.Builder.Append(_RedactScalar(redactorProvider.GetRedactor(shape.TypeClassifications!), value));

            return;
        }

        if (!shape.IsRecord)
        {
            walk.Builder.Append(value.GetType().ToString());

            return;
        }

        walk.Projecting.Add(value);

        try
        {
            _ProjectComposite(value, shape, captured: false, depth: 0, walk);
        }
        finally
        {
            walk.Projecting.Remove(value);
        }
    }

    [ThreadStatic]
    private static Walk? _cachedWalk;

    /// <summary>Whether <paramref name="value"/> needs projection before it reaches the provider.</summary>
    /// <param name="value">The value to look at.</param>
    /// <param name="captured">The value is in a hole that asks the provider to destructure it.</param>
    /// <param name="depth">How far below the logged value it sits.</param>
    /// <param name="walk">
    /// The log call's walk. Its <see cref="Walk.Seen"/> set holds the instances this check already looked at: one met
    /// again adds nothing, because the check stops at the first classified member or the depth cap, so a finished visit
    /// found neither, and an unfinished one is still being looked at higher up.
    /// </param>
    /// <param name="inProjection">
    /// The check runs inside a projection. An instance being projected around this value, reached again, does need
    /// projection here: printing this value raw would print that instance raw.
    /// </param>
    private static bool _Needs(object value, bool captured, int depth, Walk walk, bool inProjection)
    {
        if (!MayNeedProjection(value))
        {
            return false;
        }

        var shape = _GetShape(value.GetType());

        switch (shape.Kind)
        {
            case ShapeKind.Safe:
                return false;
            case ShapeKind.Exception:
                return captured;
            // A sequence the walk does not read may hold a classified element, so it fails closed.
            case ShapeKind.TypeClassified or ShapeKind.Opaque:
                return true;
        }

        if (shape.AlwaysProject)
        {
            return true;
        }

        // Below the cap nothing is looked at, so a value its type does not prove safe may hold a classified member.
        if (depth > MaxDepth)
        {
            return true;
        }

        if (inProjection && walk.Projecting.Contains(value))
        {
            return true;
        }

        if (!walk.Seen.Add(value))
        {
            return false;
        }

        // Past the budget nothing more is looked at, so the value may hold a classified member.
        if (!walk.TrySpend())
        {
            return true;
        }

        foreach (var member in shape.Members)
        {
            if (member.Classifications is not null)
            {
                return true;
            }

            if (member.StaticallySafe)
            {
                continue;
            }

            if (!_TryGet(member, value, walk, out var nested))
            {
                return true;
            }

            if (nested is not null && _Needs(nested, captured, depth + 1, walk, inProjection))
            {
                return true;
            }
        }

        if (shape.Kind != ShapeKind.Sequence || shape.ElementsSafe)
        {
            return false;
        }

        // Elements that are not read, because the sequence computes them, its enumerator threw, or they lie past the cap,
        // may hold a classified member.
        if (!shape.IsMaterialized || walk.Reads.Read((IEnumerable)value) is not { } items || items.Count > MaxElements)
        {
            return true;
        }

        foreach (var item in items)
        {
            if (item is not null && _Needs(item, captured, depth + 1, walk, inProjection))
            {
                return true;
            }
        }

        return false;
    }

    // Each level appends to the walk's one builder, so a nested object costs no string of its own.
    private void _Project(object value, bool captured, int depth, Walk walk)
    {
        var shape = _GetShape(value.GetType());

        if (shape.Kind == ShapeKind.TypeClassified)
        {
            walk.Builder.Append(_RedactScalar(redactorProvider.GetRedactor(shape.TypeClassifications!), value));

            return;
        }

        if (shape.Kind == ShapeKind.Opaque)
        {
            walk.Builder.Append(value.GetType().ToString());

            return;
        }

        if (shape.Kind == ShapeKind.Exception)
        {
            walk.Builder.Append(value.ToString());

            return;
        }

        walk.Projecting.Add(value);

        try
        {
            _ProjectComposite(value, shape, captured, depth, walk);
        }
        finally
        {
            walk.Projecting.Remove(value);
        }
    }

    private void _ProjectComposite(object value, TypeShape shape, bool captured, int depth, Walk walk)
    {
        var builder = walk.Builder;

        // A record prints its members even when it is a sequence.
        if (shape is { Kind: ShapeKind.Sequence, IsRecord: false })
        {
            if (!shape.IsMaterialized)
            {
                builder.Append(value.GetType().ToString());

                return;
            }

            if (walk.Reads.Read((IEnumerable)value) is not { } items)
            {
                builder.Append(_EnumeratorThrew(walk.Reads, value));

                return;
            }

            var count = Math.Min(items.Count, MaxElements);

            for (var i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    builder.Append(", ");
                }

                if (items[i] is { } item)
                {
                    _Format(item, captured, depth + 1, walk);
                }
                else
                {
                    builder.Append(LogPropertyRedactors.NullText);
                }
            }

            _AppendTruncation(builder, items.Count);

            return;
        }

        if (!captured && !shape.IsRecord)
        {
            builder.Append(value.GetType().ToString());

            return;
        }

        builder.Append(value.GetType().Name).Append(" { ");
        var first = true;

        foreach (var member in shape.Members)
        {
            if (member.IsHidden)
            {
                continue;
            }

            if (!first)
            {
                builder.Append(", ");
            }

            first = false;
            builder.Append(member.Member.Name).Append(" = ");

            if (!_TryGet(member, value, walk, out var memberValue))
            {
                builder.Append(memberValue);
                continue;
            }

            if (memberValue is null)
            {
                continue;
            }

            if (member.Classifications is { } classifications)
            {
                _AppendRedactedMember(memberValue, classifications, walk);
            }
            else
            {
                _Format(memberValue, captured, depth + 1, walk);
            }
        }

        builder.Append(" }");
    }

    private void _Format(object value, bool captured, int depth, Walk walk)
    {
        var builder = walk.Builder;

        if (!MayNeedProjection(value))
        {
            _AppendPlain(builder, value);

            return;
        }

        // An instance met again inside its own projection is a cycle; its type name ends it.
        if (walk.Projecting.Contains(value))
        {
            builder.Append(value.GetType().ToString());

            return;
        }

        var shape = _GetShape(value.GetType());
        var kind = shape.Kind;

        // The check runs between appends, never inside another check, so it reuses the walk's one set of visits.
        if (
            !(captured && shape.ExpandsWhenCaptured)
            && (kind == ShapeKind.Safe || !_NeedsFresh(value, captured, depth, walk))
        )
        {
            _AppendPlain(builder, value);

            return;
        }

        // Below the depth cap or past the budget a value is not walked: a classified type is still redacted whole, and
        // anything else prints as its type name, never through a ToString that could print a classified member.
        if ((depth > MaxDepth || walk.Exhausted) && kind != ShapeKind.TypeClassified)
        {
            builder.Append(value.GetType().ToString());

            return;
        }

        _Project(value, captured, depth, walk);
    }

    private static bool _NeedsFresh(object value, bool captured, int depth, Walk walk)
    {
        walk.Seen.Clear();

        return _Needs(value, captured, depth, walk, inProjection: true);
    }

    // Logging renders a hole with the invariant culture; a span-formattable value is written straight into the builder.
    private static void _AppendPlain(StringBuilder builder, object value)
    {
        if (value is string text)
        {
            builder.Append(text);

            return;
        }

        builder.Append(CultureInfo.InvariantCulture, $"{value}");
    }

    private void _AppendRedactedMember(object value, DataClassificationSet classifications, Walk walk)
    {
        var redactor = redactorProvider.GetRedactor(classifications);
        var builder = walk.Builder;

        if (value is not IEnumerable sequence || _IsSingleValue(value))
        {
            builder.Append(_RedactScalar(redactor, value));

            return;
        }

        // A sequence the walk does not read prints as its type name without enumerating or calling its own ToString().
        if (!IsMaterialized(value.GetType()))
        {
            builder.Append(value.GetType().ToString());

            return;
        }

        if (walk.Reads.Read(sequence) is not { } items)
        {
            builder.Append(_EnumeratorThrew(walk.Reads, value));

            return;
        }

        var count = Math.Min(items.Count, MaxElements);
        builder.Append('[');

        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append(items[i] is { } item ? _RedactScalar(redactor, item) : LogPropertyRedactors.NullText);
        }

        _AppendTruncation(builder, items.Count);
        builder.Append(']');
    }

    // At most the element cap is printed, then a marker when the sequence held more.
    private static void _AppendTruncation(StringBuilder builder, int read)
    {
        if (read > MaxElements)
        {
            builder.Append(", ").Append(Truncated);
        }
    }

    // A string or buffer is one value; redacting it element by element would give each character its own token.
    private static bool _IsSingleValue(object value) => value is string or char[] or byte[];

    private static string _RedactScalar(Redactor redactor, object value) =>
        value switch
        {
            char[] chars => redactor.Redact(new string(chars)),
            byte[] bytes => redactor.Redact(Convert.ToBase64String(bytes)),
            // Invariant culture keeps a pseudonym the same on every host.
            _ => redactor.Redact(value, format: null, CultureInfo.InvariantCulture),
        };

    private static string _EnumeratorThrew(SequenceReads reads, object sequence) =>
        "The enumerator threw an exception: " + reads.Failure(sequence);

    // A getter runs once per log call: the check and the projection see the same value, and a re-check of a subtree
    // does not run its getters again.
    private static bool _TryGet(MemberShape member, object instance, Walk walk, out object? value)
    {
        var getters = walk.Getters;
        var key = new GetterKey(instance, member.Member);

        if (getters.TryGetValue(key, out var read))
        {
            value = read.Value;

            return read.Succeeded;
        }

        var succeeded = _Invoke(member, instance, out value);
        getters[key] = new GetterRead(succeeded, value);

        return succeeded;
    }

    // A throwing getter becomes a value naming the exception type, so one bad member does not fail the log call.
    private static bool _Invoke(MemberShape member, object instance, out object? value)
    {
        if (member.Getter is { } getter)
        {
            try
            {
                value = getter(instance);

                return true;
            }
#pragma warning disable CA1031 // A log call is the boundary: a throwing getter becomes a placeholder, never fails the log call.
            catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
            {
                value = "The property accessor threw an exception: " + ex.GetType().Name;

                return false;
            }
        }

        try
        {
            value = member.Member is FieldInfo field
                ? field.GetValue(instance)
                : ((PropertyInfo)member.Member).GetValue(instance);

            return true;
        }
        catch (TargetInvocationException ex)
            when (ex.InnerException is null || RedactionFailure.IsContained(ex.InnerException))
        {
            value = "The property accessor threw an exception: " + ex.InnerException?.GetType().Name;

            return false;
        }
        catch (NotSupportedException)
        {
            value = "Accessing this property is not supported via Reflection API";

            return false;
        }
    }

    private static Func<object, object?>? _CompileGetter(MemberInfo member)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            return null;
        }

        var declaringType = member.DeclaringType;
        var memberType = _MemberType(member);

        if (declaringType is null || memberType.IsByRefLike || memberType.IsPointer || memberType.IsByRef)
        {
            return null;
        }

        try
        {
            var instance = Expression.Parameter(typeof(object), "instance");
            var typedInstance = Expression.Convert(instance, declaringType);
            Expression access = member is FieldInfo field
                ? Expression.Field(typedInstance, field)
                : Expression.Property(typedInstance, (PropertyInfo)member);
            var boxed = access.Type.IsValueType ? Expression.Convert(access, typeof(object)) : access;

            return Expression.Lambda<Func<object, object?>>(boxed, instance).Compile();
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static TypeShape _GetShape(Type type) => _Shapes.GetOrAdd(type, static t => _CreateShape(t, []));

    private static TypeShape _CreateShape(Type type, HashSet<Type> inProgress)
    {
        if (_Shapes.TryGetValue(type, out var known))
        {
            return known;
        }

        if (_IsScalar(type))
        {
            return TypeShape.Safe;
        }

        if (_ReadTypeClassifications(type) is { } typeClassifications)
        {
            return new TypeShape(ShapeKind.TypeClassified, typeClassifications, [], IsRecord: false)
            {
                HasOwnMembersToCheck = true,
            };
        }

        if (WalkLeaves.IsLeaf(type))
        {
            return TypeShape.Opaque;
        }

        // Marked before any edge is followed, so a type reached again through its own element or member type ends the
        // walk instead of recursing; only the call that marked it unmarks it.
        var marked = inProgress.Add(type);

        try
        {
            return _CreateComposite(type, inProgress);
        }
        finally
        {
            if (marked)
            {
                inProgress.Remove(type);
            }
        }
    }

    private static TypeShape _CreateComposite(Type type, HashSet<Type> inProgress)
    {
        // A distinct shape keeps captures of an exception or a collection of sealed exceptions from passing
        // the type-only safety check. Plain exception arguments can still reach providers as the same instance.
        if (typeof(Exception).IsAssignableFrom(type))
        {
            return TypeShape.Exception;
        }

        if (type.IsArray)
        {
            return _CreateSequence(type, [], inProgress);
        }

        if (_IsMemoryOrSpan(type))
        {
            return _IsStaticallySafeDeclared(type.GetGenericArguments()[0], inProgress)
                ? TypeShape.Safe
                : TypeShape.Opaque;
        }

        var (members, hasDirectClassification, hasUnshownClassifiedMember, allSafe) = _CollectMembers(type, inProgress);

        // A sequence that declares a classified member of its own is shown by its members, like any other object.
        if (typeof(IEnumerable).IsAssignableFrom(type) && !hasDirectClassification && !hasUnshownClassifiedMember)
        {
            return _CreateSequence(type, members, inProgress);
        }

        var expandsWhenCaptured = members.Count > 0 && _PrintsOnlyItsName(type);

        return new TypeShape(
            allSafe ? ShapeKind.Safe : ShapeKind.Members,
            TypeClassifications: null,
            _InPrintOrder(members, compileGetters: !allSafe || expandsWhenCaptured),
            _IsRecord(type)
        )
        {
            ExpandsWhenCaptured = expandsWhenCaptured,
            AlwaysProject = hasUnshownClassifiedMember,
            HasOwnMembersToCheck = !allSafe,
        };
    }

    // Base members first, as a record prints them. Reflection keeps no order between a type's fields and its properties,
    // so a type that interleaves them prints its properties first. The getters are compiled once per shape, and only when
    // the members can be walked.
    private static MemberShape[] _InPrintOrder(List<MemberShape> members, bool compileGetters) =>
        [
            .. members
                .OrderBy(static m => _InheritanceDepth(m.Member.DeclaringType))
                .Select(m => compileGetters ? m with { Getter = _CompileGetter(m.Member) } : m),
        ];

    // The members of a sequence are checked by value, because a provider that calls its ToString() can print what they
    // hold. Only a record is shown by its members; any other sequence prints as its elements and keeps the members to
    // check.
    private static TypeShape _CreateSequence(Type type, List<MemberShape> members, HashSet<Type> inProgress)
    {
        var isRecord = _IsRecord(type);
        var elementsSafe = _HasOnlyStaticallySafeElements(type, inProgress);
        var kept = isRecord
            ? members
            : members.FindAll(static m => !m.StaticallySafe && !_IsDeclaredByFramework(m.Member));

        if (elementsSafe && kept.TrueForAll(static m => m.StaticallySafe))
        {
            return TypeShape.Safe;
        }

        var isMaterialized = IsMaterialized(type);

        // Its elements are never read, so one of them could hold a classified member unnoticed.
        if (!isMaterialized && !elementsSafe && !isRecord)
        {
            return kept.Count == 0
                ? TypeShape.Opaque
                : new TypeShape(
                    ShapeKind.Opaque,
                    TypeClassifications: null,
                    _InPrintOrder(kept, compileGetters: true),
                    IsRecord: false
                )
                {
                    HasOwnMembersToCheck = true,
                };
        }

        return new TypeShape(
            ShapeKind.Sequence,
            TypeClassifications: null,
            _InPrintOrder(kept, compileGetters: true),
            isRecord
        )
        {
            ElementsSafe = elementsSafe,
            IsMaterialized = isMaterialized,
            HasOwnMembersToCheck = kept.Exists(static m => m.Classifications is not null || !m.StaticallySafe),
        };
    }

    private static (
        List<MemberShape> Members,
        bool HasDirectClassification,
        bool HasUnshownClassifiedMember,
        bool AllSafe
    ) _CollectMembers(Type type, HashSet<Type> inProgress)
    {
        List<MemberShape> members = [];
        Dictionary<string, int> memberIndexes = [with(StringComparer.Ordinal)];
        var hasDirectClassification = false;
        var hasUnshownClassifiedMember = false;
        var allSafe = true;

        const BindingFlags publicFlags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        const BindingFlags nonPublicFlags = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        // Walk most-derived first so a member hidden with `new` is shown once, as the derived declaration. The hidden
        // declaration still counts: its classification moves to the shown member, and its value is checked. Within one
        // type properties come before fields.
        for (
            var current = type;
            current is not null && current != typeof(object) && current != typeof(ValueType);
            current = current.BaseType
        )
        {
            foreach (var property in current.GetProperties(publicFlags))
            {
                if (_IsRecordContract(property))
                {
                    continue;
                }

                if (!_IsDataMember(property))
                {
                    if (_ReadClassifications(property) is not null)
                    {
                        hasUnshownClassifiedMember = true;
                        allSafe = false;
                    }

                    continue;
                }

                _AddPublicMember(
                    property,
                    type,
                    current,
                    inProgress,
                    members,
                    memberIndexes,
                    ref hasDirectClassification,
                    ref allSafe
                );
            }

            foreach (var field in current.GetFields(publicFlags))
            {
                if (!_IsDataMember(field))
                {
                    if (_ReadClassifications(field) is not null)
                    {
                        hasUnshownClassifiedMember = true;
                        allSafe = false;
                    }

                    continue;
                }

                _AddPublicMember(
                    field,
                    type,
                    current,
                    inProgress,
                    members,
                    memberIndexes,
                    ref hasDirectClassification,
                    ref allSafe
                );
            }

            // A classified non-public property, indexer, explicit interface member, or field cannot be shown, so the
            // type must always project instead of letting its own ToString() run.
            if (!hasUnshownClassifiedMember)
            {
                foreach (var property in current.GetProperties(nonPublicFlags))
                {
                    if (_ReadClassifications(property) is not null)
                    {
                        hasUnshownClassifiedMember = true;
                        allSafe = false;

                        break;
                    }
                }
            }

            if (!hasUnshownClassifiedMember)
            {
                foreach (var field in current.GetFields(nonPublicFlags))
                {
                    if (_ReadClassifications(field) is not null)
                    {
                        hasUnshownClassifiedMember = true;
                        allSafe = false;

                        break;
                    }
                }
            }
        }

        // Classifications declared on an interface property apply to the type's public member of the same name, or
        // force projection when the type has no public member of that name (explicit or default interface member).
        const BindingFlags interfaceFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        foreach (var contract in type.GetInterfaces())
        {
            foreach (var property in contract.GetProperties(interfaceFlags))
            {
                var interfaceClassifications = _ReadClassifications(property);

                if (interfaceClassifications is null)
                {
                    continue;
                }

                if (
                    property.GetMethod is { IsPublic: true }
                    && property.GetIndexParameters().Length == 0
                    && memberIndexes.TryGetValue(property.Name, out var existingIndex)
                )
                {
                    var existing = members[existingIndex];
                    var merged = existing.Classifications is { } existingClassifications
                        ? existingClassifications.Union(interfaceClassifications)
                        : interfaceClassifications;
                    members[existingIndex] = existing with { Classifications = merged, StaticallySafe = false };
                    hasDirectClassification = true;
                    allSafe = false;
                }
                else
                {
                    hasUnshownClassifiedMember = true;
                    allSafe = false;
                }
            }
        }

        return (members, hasDirectClassification, hasUnshownClassifiedMember, allSafe);
    }

    private static void _AddPublicMember(
        MemberInfo member,
        Type shapedType,
        Type declaringType,
        HashSet<Type> inProgress,
        List<MemberShape> members,
        Dictionary<string, int> memberIndexes,
        ref bool hasDirectClassification,
        ref bool allSafe
    )
    {
        if (memberIndexes.TryGetValue(member.Name, out var existingIndex))
        {
            var hiddenClassifications = member is PropertyInfo hiddenProperty
                ? _ReadPropertyClassifications(hiddenProperty, declaringType)
                : _ReadClassifications(member);

            if (hiddenClassifications is not null)
            {
                var existing = members[existingIndex];
                var merged = existing.Classifications is { } existingClassifications
                    ? existingClassifications.Union(hiddenClassifications)
                    : hiddenClassifications;
                members[existingIndex] = existing with { Classifications = merged, StaticallySafe = false };
                hasDirectClassification = true;
                allSafe = false;
            }
            else if (
                !_IsOverrideOf(members[existingIndex].Member, member)
                && !_IsStaticallySafeDeclared(_MemberType(member), inProgress)
            )
            {
                members.Add(
                    new MemberShape(member, Classifications: null, StaticallySafe: false, Getter: null)
                    {
                        IsHidden = true,
                    }
                );
                allSafe = false;
            }

            return;
        }

        var classifications = member is PropertyInfo property
            ? _ReadPropertyClassifications(property, shapedType)
            : _ReadClassifications(member);

        var memberSafe = classifications is null && _IsStaticallySafeDeclared(_MemberType(member), inProgress);
        hasDirectClassification |= classifications is not null;
        allSafe &= memberSafe;
        memberIndexes[member.Name] = members.Count;
        members.Add(new MemberShape(member, classifications, memberSafe, Getter: null));
    }

    // The members a .NET or ASP.NET Core collection declares (Comparer, Keys, SyncRoot, Root) describe its storage or
    // repeat its elements, which are checked anyway.
    private static bool _IsDeclaredByFramework(MemberInfo member) =>
        member.DeclaringType?.Namespace is { } name
        && (
            string.Equals(name, "System", StringComparison.Ordinal)
            || name.StartsWith("System.", StringComparison.Ordinal)
            || name.StartsWith("Microsoft.", StringComparison.Ordinal)
        );

    // A by-ref-like span cannot be read through reflection, and a memory's elements are not its members, so the element
    // type alone decides.
    private static bool _IsMemoryOrSpan(Type type) =>
        type.IsGenericType
        && type.GetGenericTypeDefinition() is var definition
        && (
            definition == typeof(Memory<>)
            || definition == typeof(ReadOnlyMemory<>)
            || definition == typeof(Span<>)
            || definition == typeof(ReadOnlySpan<>)
        );

    private static bool _IsOverrideOf(MemberInfo derived, MemberInfo baseMember) =>
        derived is PropertyInfo derivedProperty
        && baseMember is PropertyInfo baseProperty
        && derivedProperty.GetMethod is { } derivedGet
        && baseProperty.GetMethod is { } baseGet
        && derivedGet.GetBaseDefinition() == baseGet.GetBaseDefinition();

    private static bool _IsDataMember(MemberInfo member)
    {
        if (member is PropertyInfo property)
        {
            return property.GetMethod is { IsPublic: true }
                && property.GetIndexParameters().Length == 0
                && !_IsRecordContract(property);
        }

        // Backing fields are never public, but a compiler-generated field is not data the type declared.
        return !member.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
            && !member.Name.StartsWith('<', StringComparison.Ordinal);
    }

    private static Type _MemberType(MemberInfo member) =>
        member is FieldInfo field ? field.FieldType : ((PropertyInfo)member).PropertyType;

    // A declared member type is safe without looking at values only when no value it can hold carries a classification:
    // scalars, and sealed types (value types included) whose own members are safe the same way.
    private static bool _IsStaticallySafeDeclared(Type declared, HashSet<Type> inProgress)
    {
        var type = Nullable.GetUnderlyingType(declared) ?? declared;

        // A slot declared as an interface or an unsealed class can hold a classified subclass or a type with classified
        // members, so its runtime value decides.
        if (!type.IsValueType && !type.IsSealed)
        {
            return false;
        }

        if (_IsScalar(type))
        {
            return true;
        }

        // A type already being shaped higher up refers to itself; its values are checked at log time.
        if (inProgress.Contains(type))
        {
            return false;
        }

        var shape = _Shapes.TryGetValue(type, out var known) ? known : _CreateShape(type, inProgress);
        _Shapes.TryAdd(type, shape);

        return shape.Kind == ShapeKind.Safe;
    }

    private static bool _IsScalar(Type type) =>
        type.IsPrimitive
        || type.IsEnum
        || type == typeof(string)
        || type == typeof(decimal)
        || type == typeof(DateTime)
        || type == typeof(DateTimeOffset)
        || type == typeof(DateOnly)
        || type == typeof(TimeOnly)
        || type == typeof(TimeSpan)
        || type == typeof(Guid)
        || type == typeof(Uri)
        || type == typeof(Version)
        || type == typeof(byte[])
        || type == typeof(char[])
        || _IsReflectionMetadata(type)
        // Its Directory, Parent, and Root chain reaches the depth cap, and reading its members stats the file on every
        // log call; the provider prints the path it was created with.
        || typeof(FileSystemInfo).IsAssignableFrom(type)
        // A JSON node is text, and its Parent and Root lead from any node to the whole document.
        || typeof(JsonNode).IsAssignableFrom(type)
        // Headers are text, and reading a typed header parses and caches its values.
        || type == typeof(HttpRequestHeaders)
        || type == typeof(HttpResponseHeaders)
        || type == typeof(HttpContentHeaders)
        // It holds no data of its own, and reading its WaitHandle allocates an event the token then keeps.
        || type == typeof(CancellationToken)
        || (Nullable.GetUnderlyingType(type) is { } underlying && _IsScalar(underlying));

    // A logged Type, MethodInfo, or Assembly is a runtime subclass (RuntimeType, RuntimeMethodInfo, RuntimeAssembly), so
    // an exact type test never matches it. Walked as a composite, its member graph reaches the depth cap and prints the
    // runtime class name instead of the name the provider would print.
    private static bool _IsReflectionMetadata(Type type) =>
        typeof(MemberInfo).IsAssignableFrom(type)
        || typeof(ParameterInfo).IsAssignableFrom(type)
        || typeof(Assembly).IsAssignableFrom(type)
        || typeof(Module).IsAssignableFrom(type);

    /// <summary>
    /// Whether enumerating a value of <paramref name="type"/> only reads elements it already holds. A query, an iterator,
    /// or an EF Core <c>DbSet</c> computes them on enumeration, which can run a database query or throw.
    /// </summary>
    internal static bool IsMaterialized(Type type) => _Materialized.GetOrAdd(type, static t => _ComputeMaterialized(t));

    private static readonly ConcurrentDictionary<Type, bool> _Materialized = new();

    private static bool _ComputeMaterialized(Type type)
    {
        if (typeof(IQueryable).IsAssignableFrom(type) || WalkLeaves.IsLeaf(type))
        {
            return false;
        }

        if (type.IsArray || typeof(ICollection).IsAssignableFrom(type))
        {
            return true;
        }

        foreach (var contract in type.GetInterfaces())
        {
            if (
                contract.IsGenericType
                && contract.GetGenericTypeDefinition() is var definition
                && (definition == typeof(ICollection<>) || definition == typeof(IReadOnlyCollection<>))
            )
            {
                return true;
            }
        }

        return false;
    }

    private static bool _HasOnlyStaticallySafeElements(Type type, HashSet<Type> inProgress)
    {
        if (type.IsArray)
        {
            return type.GetElementType() is { } element && _IsStaticallySafeDeclared(element, inProgress);
        }

        var found = false;

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            found = true;

            if (!_IsStaticallySafeDeclared(type.GetGenericArguments()[0], inProgress))
            {
                return false;
            }
        }

        foreach (var contract in type.GetInterfaces())
        {
            if (contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                found = true;

                if (!_IsStaticallySafeDeclared(contract.GetGenericArguments()[0], inProgress))
                {
                    return false;
                }
            }
        }

        return found;
    }

    // The compiler adds EqualityContract to records; it is not data.
    private static bool _IsRecordContract(PropertyInfo property) =>
        string.Equals(property.Name, "EqualityContract", StringComparison.Ordinal)
        && property.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false);

    // A record (class or struct) whose ToString is the compiler's prints its members, so showing them hides nothing it
    // did not show. Both record classes and record structs synthesize PrintMembers(StringBuilder), whereas <Clone>$ is
    // emitted for record classes only.
    private static bool _IsRecord(Type type) =>
        type.GetMethod(
            "PrintMembers",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            [typeof(StringBuilder)],
            modifiers: null
        )
            is not null
        && type.GetMethod(nameof(ToString), Type.EmptyTypes) is { } toString
        && toString.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false);

    /// <summary>
    /// Whether <paramref name="type"/> overrides <see cref="object.ToString"/> (neither <see cref="object"/>'s nor
    /// <see cref="ValueType"/>'s default), decided once per type.
    /// </summary>
    internal static bool HasCustomToString(Type type) =>
        _CustomToString.GetOrAdd(type, static t => !_PrintsOnlyItsName(t));

    private static readonly ConcurrentDictionary<Type, bool> _CustomToString = new();

    // The ToString of object and ValueType prints the type name; any override is the type's own chosen text.
    private static bool _PrintsOnlyItsName(Type type) =>
        type.GetMethod(nameof(ToString), Type.EmptyTypes)?.DeclaringType is { } declaring
        && (declaring == typeof(object) || declaring == typeof(ValueType));

    private static DataClassificationSet? _ReadTypeClassifications(Type type)
    {
        List<DataClassification>? classifications = null;
        _Collect(
            Attribute.GetCustomAttributes(type, typeof(DataClassificationAttribute), inherit: true),
            ref classifications
        );

        foreach (var contract in type.GetInterfaces())
        {
            _Collect(
                Attribute.GetCustomAttributes(contract, typeof(DataClassificationAttribute), inherit: false),
                ref classifications
            );
        }

        return classifications is null ? null : new DataClassificationSet(classifications);
    }

    private static DataClassificationSet? _ReadClassifications(MemberInfo member)
    {
        List<DataClassification>? classifications = null;
        _Collect(
            Attribute.GetCustomAttributes(member, typeof(DataClassificationAttribute), inherit: true),
            ref classifications
        );

        return classifications is null ? null : new DataClassificationSet(classifications);
    }

    // An untargeted attribute on a positional record or primary-constructor parameter lands on the parameter only, yet
    // the same-named property prints that value, so the parameter's classification is the property's too.
    private static DataClassificationSet? _ReadPropertyClassifications(PropertyInfo property, Type shapedType)
    {
        List<DataClassification>? classifications = null;
        _Collect(
            Attribute.GetCustomAttributes(property, typeof(DataClassificationAttribute), inherit: true),
            ref classifications
        );

        for (var current = shapedType; current is not null && current != typeof(object); current = current.BaseType)
        {
            _CollectParameters(current, property, ref classifications);
        }

        return classifications is null ? null : new DataClassificationSet(classifications);
    }

    private static void _CollectParameters(
        Type type,
        PropertyInfo property,
        ref List<DataClassification>? classifications
    )
    {
        // An abstract record's primary constructor is protected, so non-public constructors count too.
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        foreach (var constructor in type.GetConstructors(flags))
        {
            foreach (var parameter in constructor.GetParameters())
            {
                if (
                    parameter.ParameterType == property.PropertyType
                    && string.Equals(parameter.Name, property.Name, StringComparison.Ordinal)
                )
                {
                    _Collect(
                        Attribute.GetCustomAttributes(parameter, typeof(DataClassificationAttribute), inherit: true),
                        ref classifications
                    );
                }
            }
        }
    }

    private static void _Collect(Attribute[] attributes, ref List<DataClassification>? classifications)
    {
        foreach (var attribute in attributes)
        {
            var classification = ((DataClassificationAttribute)attribute).Classification;

            if (classification != DataClassification.None)
            {
                (classifications ??= []).Add(classification);
            }
        }
    }

    private static int _InheritanceDepth(Type? type)
    {
        var depth = 0;

        for (var current = type; current is not null; current = current.BaseType)
        {
            depth++;
        }

        return depth;
    }

    private enum ShapeKind
    {
        Safe,
        TypeClassified,
        Exception,

        /// <summary>
        /// A collection, read at most once per log call, or a sequence of safe elements whose own members have to be
        /// checked.
        /// </summary>
        Sequence,

        /// <summary>
        /// A sequence that is not a collection and could hold a classified element, or a type whose members have effects;
        /// it is never read and prints as its type name.
        /// </summary>
        Opaque,
        Members,
    }

    private sealed record TypeShape(
        ShapeKind Kind,
        DataClassificationSet? TypeClassifications,
        MemberShape[] Members,
        bool IsRecord
    )
    {
        public static readonly TypeShape Safe = new(ShapeKind.Safe, TypeClassifications: null, [], IsRecord: false);

        public static readonly TypeShape Exception = new(
            ShapeKind.Exception,
            TypeClassifications: null,
            [],
            IsRecord: false
        );

        public static readonly TypeShape Opaque = new(ShapeKind.Opaque, TypeClassifications: null, [], IsRecord: false);

        /// <summary>
        /// A value captured as <c>{@Name}</c> prints its members: the type has some, and its ToString would print
        /// only its name.
        /// </summary>
        public bool ExpandsWhenCaptured { get; init; }

        /// <summary>
        /// The type has a classified member that cannot be shown, which its own <c>ToString()</c> could print.
        /// </summary>
        public bool AlwaysProject { get; init; }

        /// <summary>
        /// Every element type of a <see cref="ShapeKind.Sequence"/> is statically safe, so the check skips its elements.
        /// </summary>
        public bool ElementsSafe { get; init; }

        /// <summary>
        /// The elements of a <see cref="ShapeKind.Sequence"/> can be read. When they cannot and the sequence needs
        /// projection, it prints as its type name, or by its members when it is a record.
        /// </summary>
        public bool IsMaterialized { get; init; }

        /// <summary>
        /// The type itself is classified, has an unshown classified member, or declares an own member that is
        /// classified or not statically safe.
        /// </summary>
        public bool HasOwnMembersToCheck { get; init; }
    }

    // The elements a collection gave, or the name of the exception its enumerator threw.
    private readonly record struct SequenceRead(List<object?>? Items, string? Failure);

    // One getter of one instance. The instance is compared by reference: a record's own Equals walks its members.
    private readonly struct GetterKey(object instance, MemberInfo member) : IEquatable<GetterKey>
    {
        private readonly object _instance = instance;
        private readonly MemberInfo _member = member;

        public bool Equals(GetterKey other) => ReferenceEquals(_instance, other._instance) && _member == other._member;

        public override bool Equals(object? obj) => obj is GetterKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(_instance), _member);
    }

    private readonly record struct GetterRead(bool Succeeded, object? Value);

    // A public property or a public instance field.
    private sealed record MemberShape(
        MemberInfo Member,
        DataClassificationSet? Classifications,
        bool StaticallySafe,
        Func<object, object?>? Getter
    )
    {
        /// <summary>
        /// A derived type hides this member with <see langword="new"/>: its value is checked and never shown.
        /// </summary>
        public bool IsHidden { get; init; }
    }

    // The elements each collection gave during one log call, so detection and rendering see the same elements even
    // when another thread changes the collection between them, and each collection is enumerated once. A logged
    // sequence whose element type is safe is passed through without being read.
    private sealed class SequenceReads
    {
        private Dictionary<object, SequenceRead>? _reads;

        /// <summary>The elements read, or <see langword="null"/> when the enumerator threw.</summary>
        public List<object?>? Read(IEnumerable sequence)
        {
            _reads ??= [with(ReferenceEqualityComparer.Instance)];

            if (_reads.TryGetValue(sequence, out var read))
            {
                return read.Items;
            }

            read = _ReadOnce(sequence);
            _reads[sequence] = read;

            return read.Items;
        }

        public string? Failure(object sequence) =>
            _reads is not null && _reads.TryGetValue(sequence, out var read) ? read.Failure : null;

        private static SequenceRead _ReadOnce(IEnumerable sequence)
        {
            List<object?> items = [];

            try
            {
                foreach (var item in sequence)
                {
                    items.Add(item);

                    // One element past the cap is enough to know the sequence was cut.
                    if (items.Count > MaxElements)
                    {
                        break;
                    }
                }
            }
#pragma warning disable CA1031 // A log call is the boundary: whatever a collection's enumerator throws, the entry still logs with a placeholder.
            catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
            {
                return new SequenceRead(Items: null, ex.GetType().Name);
            }

            return new SequenceRead(items, Failure: null);
        }

        public int Capacity => _reads?.EnsureCapacity(0) ?? 0;

        public void Clear() => _reads?.Clear();
    }

    /// <summary>
    /// The state one projection works in, kept per thread and cleared after each log call, so a steady stream of
    /// classified objects allocates only the text it prints.
    /// </summary>
    private sealed class Walk
    {
        // A walk that grew past these after one large object is dropped rather than kept for the thread's lifetime.
        private const int _MaxKeptInstances = 256;
        private const int _MaxKeptChars = 4096;

        // Reference equality: a record's own Equals and GetHashCode walk its members, and on a cyclic graph never
        // return.
        public HashSet<object> Seen { get; } = [with(ReferenceEqualityComparer.Instance)];

        public HashSet<object> Projecting { get; } = [with(ReferenceEqualityComparer.Instance)];

        public SequenceReads Reads { get; } = new();

        public Dictionary<GetterKey, GetterRead> Getters { get; } = [];

        public StringBuilder Builder { get; } = new();

        private int _visits;

        /// <summary>Whether the log call spent its budget of values or text.</summary>
        public bool Exhausted => _visits >= _MaxVisits || Builder.Length >= _MaxChars;

        /// <summary>Counts one more value looked at; returns whether the budget allowed it.</summary>
        public bool TrySpend()
        {
            if (Exhausted)
            {
                return false;
            }

            _visits++;

            return true;
        }

        /// <summary>Clears every reference the walk held; returns whether it is small enough to keep.</summary>
        public bool TryReset()
        {
            Seen.Clear();
            Projecting.Clear();
            Reads.Clear();
            Getters.Clear();
            Builder.Clear();
            _visits = 0;

            return Seen.EnsureCapacity(0) <= _MaxKeptInstances
                && Projecting.EnsureCapacity(0) <= _MaxKeptInstances
                && Reads.Capacity <= _MaxKeptInstances
                && Getters.EnsureCapacity(0) <= _MaxKeptInstances
                && Builder.Capacity <= _MaxKeptChars;
        }
    }
}

/// <summary>
/// Whether a message state of type <typeparamref name="TState"/> can carry an object or own classified members,
/// decided once per type, so ordinary struct states are never boxed to look.
/// </summary>
internal static class LogStateShape<TState>
{
    public static readonly bool MayCarryObjects = _ComputeMayCarryObjects(typeof(TState));

    public static readonly bool MayHaveOwnClassifiedMembers = _ComputeMayHaveOwnClassifiedMembers(typeof(TState));

    private static bool _ComputeMayCarryObjects(Type type)
    {
        // A reference-type state is read without boxing, so it is always looked at.
        if (!type.IsValueType)
        {
            return true;
        }

        try
        {
            // Microsoft's LoggerMessage.Define states are generic structs over the message's argument types.
            return !type.IsGenericType || !type.GetGenericArguments().All(ClassifiedObjectProjection.IsStaticallySafe);
        }
#pragma warning disable CA1031 // A type whose classification attribute throws fails closed so TryProject can contain it.
        catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
        {
            return true;
        }
    }

    private static bool _ComputeMayHaveOwnClassifiedMembers(Type type)
    {
        // Reference types are inspected by runtime type without boxing; value types decide once here so ordinary
        // struct states (FormattedLogValues, LoggerMessage.Define structs) are never boxed for the question.
        if (!type.IsValueType)
        {
            return true;
        }

        try
        {
            return ClassifiedObjectProjection.HasOwnMembersToCheck(type);
        }
#pragma warning disable CA1031 // A type whose classification attribute throws fails closed so TryProjectOwnMembers can contain it.
        catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
        {
            return true;
        }
    }
}
