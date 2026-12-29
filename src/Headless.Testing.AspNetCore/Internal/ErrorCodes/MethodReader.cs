// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using Headless.Mediator;

namespace Headless.Testing.AspNetCore.Internal.ErrorCodes;

/// <summary>
/// Reads which calls a method body makes, with what is known of their receivers and arguments: the created type, the
/// string constant, or the parameter a value came from.
/// </summary>
/// <remarks>
/// <para>
/// It follows every path of the body and keeps, for each instruction, what holds on all paths to it. It leaves out only
/// the branches behind a constant or behind a type test that cannot succeed, so a mediator behavior that acts on marked
/// requests counts for those alone.
/// </para>
/// <para>
/// An async method or an iterator is read from its state machine, whose fields stand for the parameters. A method the
/// runtime suspends itself has no state machine and is read like any other.
/// </para>
/// </remarks>
internal sealed class MethodReader
{
    private const string _OuterInstanceField = "<>4__this";

    private readonly CodeLocation _location;
    private readonly MethodBase _body;
    private readonly bool _isStateMachine;
    private readonly bool _isBehavior;
    private readonly List<Instruction> _instructions;
    private readonly Dictionary<int, int> _indexes = [];
    private readonly IList<ExceptionHandlingClause> _handlers;
    private readonly StackValue[] _arguments;
    private readonly StackValue[] _locals;
    private readonly HashSet<int> _sharedLocals = [];
    private readonly Dictionary<string, StackValue> _parameterFields = [with(StringComparer.Ordinal)];
    private readonly State?[] _states;
    private readonly Queue<int> _queue = [];
    private readonly List<MethodCall> _calls = [];
    private readonly HashSet<FieldInfo> _staticFields = [];
    private readonly HashSet<FieldInfo> _capturedDelegates = [];
    private string? _problem;

    private MethodReader(CodeLocation location)
    {
        _location = location;
        _body = _FindBody(location.Method);
        _isStateMachine = _body != location.Method;
        _isBehavior = MemberNames.WrittenTypeOf(location.Method)?.IsAssignableTo(typeof(IRequestBehavior)) is true;

        var body = _body.GetMethodBody()!;

        _instructions = Instruction.Read(body.GetILAsByteArray() ?? [], _body);
        _handlers = body.ExceptionHandlingClauses;
        _locals = [.. body.LocalVariables.Select(static x => StackValue.Of(x.LocalType))];
        _arguments = _isStateMachine ? [StackValue.Exactly(_body.DeclaringType!)] : _ArgumentsOf(location);
        _states = new State?[_instructions.Count];

        if (_isStateMachine)
        {
            foreach (var parameter in location.Method.GetParameters())
            {
                _parameterFields[parameter.Name ?? string.Empty] = _ValueOf(parameter);
            }
        }

        for (var index = 0; index < _instructions.Count; index++)
        {
            var instruction = _instructions[index];
            _indexes.Add(instruction.Offset, index);
            _ForgetAssigned(instruction);
        }
    }

    public static MethodFacts Read(CodeLocation location)
    {
        try
        {
            return new MethodReader(location)._Read();
        }
        // The members a body names may be missing at run time, and reflection reports that in many ways.
        catch (Exception exception)
            when (exception
                    is ArgumentException
                        or BadImageFormatException
                        or IOException
                        or KeyNotFoundException
                        or MemberAccessException
                        or NotSupportedException
                        or TypeLoadException
            )
        {
            return new([], [], [], exception.Message);
        }
    }

    private MethodFacts _Read()
    {
        var first = 0;
        var last = _instructions.Count - 1;

        if (_location.Field is { } field && !_FindInitializer(field, out first, out last))
        {
            return new([], [], []);
        }

        _Follow();

        for (var index = first; index <= last; index++)
        {
            if (_states[index] is { } state)
            {
                _Step(index, state, isFinal: true);
            }
        }

        return new(_calls, [.. _staticFields], [.. _capturedDelegates], _problem);
    }

    private static MethodBase _FindBody(MethodBase method)
    {
        if (method.GetCustomAttribute<StateMachineAttribute>(inherit: false) is not { StateMachineType: var type })
        {
            return method;
        }

        if (type.IsGenericTypeDefinition)
        {
            Type[] arguments =
            [
                .. method.DeclaringType!.GetGenericArguments(),
                .. method.IsGenericMethod ? method.GetGenericArguments() : [],
            ];
            type = type.MakeGenericType(arguments);
        }

        return type.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? method;
    }

    private StackValue[] _ArgumentsOf(CodeLocation location)
    {
        var parameters = location.Method.GetParameters().Select(_ValueOf);

        if (location.Method.IsStatic)
        {
            return [.. parameters];
        }

        var type = location.Method.DeclaringType!;

        return
        [
            MemberNames.IsGenerated(type) ? StackValue.Exactly(type)
            : location.Self is { } self ? StackValue.Exactly(self)
            : StackValue.Of(type),
            .. parameters,
        ];
    }

    private StackValue _ValueOf(ParameterInfo parameter)
    {
        var declared = _isBehavior
            ? parameter.Member.Module.ResolveMethod(parameter.Member.MetadataToken)!.GetParameters()[parameter.Position]
            : parameter;

        return _Declare(parameter.ParameterType, declared.ParameterType) with
        {
            Parameter = parameter.Position,
        };
    }

    // Dispatch closes a behavior over the request's own type, so a value of its type parameter is exactly that. Anywhere
    // else another assembly can derive from the type.
    private StackValue _Declare(Type type, Type declared)
    {
        return
            _isBehavior
            && declared.IsGenericParameter
            && type is { IsAbstract: false }
            && type.IsAssignableTo(typeof(IBaseRequest))
            ? StackValue.Exactly(type)
            : StackValue.Of(type);
    }

    // A variable whose address is taken, or a parameter that can be written, keeps only its type.
    private void _ForgetAssigned(Instruction instruction)
    {
        switch (instruction.Code)
        {
            case ILOpCode.Ldloca or ILOpCode.Ldloca_s:
                _sharedLocals.Add((int)instruction.Operand!);
                break;
            case ILOpCode.Starg
            or ILOpCode.Starg_s
            or ILOpCode.Ldarga
            or ILOpCode.Ldarga_s when instruction.Operand is int index:
                _arguments[index] = _arguments[index] with { Parameter = null };
                break;
            case ILOpCode.Stfld
            or ILOpCode.Ldflda
                when instruction.Operand is FieldInfo field
                    && _parameterFields.TryGetValue(field.Name, out var parameter)
                    && _IsOwnField(field):
                _parameterFields[field.Name] = parameter with { Parameter = null };
                break;
            default:
                break;
        }
    }

    // The initializers of a type run in one static constructor, one statement after the other. One the source declares
    // can assign a field anywhere, so all of it counts. The compiler marks the types without one.
    private bool _FindInitializer(FieldInfo field, out int first, out int last)
    {
        first = 0;
        last = _instructions.Count - 1;

        if (!_body.DeclaringType!.Attributes.HasFlag(TypeAttributes.BeforeFieldInit))
        {
            return true;
        }

        for (var index = 0; index < _instructions.Count; index++)
        {
            if (
                _instructions[index] is not { Code: ILOpCode.Stsfld, Operand: FieldInfo stored }
                || stored.DeclaringType != field.DeclaringType
            )
            {
                continue;
            }

            if (stored.MetadataToken == field.MetadataToken)
            {
                last = index;
                return true;
            }

            first = index + 1;
        }

        return false;
    }

    private void _Follow()
    {
        if (_instructions.Count == 0)
        {
            return;
        }

        _states[0] = new(values: null, _locals);
        _queue.Enqueue(0);

        List<ExceptionHandlingClause> waiting = [.. _handlers];

        do
        {
            while (_queue.TryDequeue(out var index))
            {
                _Step(index, _states[index]!, isFinal: false);
            }

            // What runs before the exception is unknown, so a handler starts with nothing but the declared types.
            foreach (var handler in waiting.ToArray())
            {
                if (!_IsReached(handler))
                {
                    continue;
                }

                waiting.Remove(handler);

                var caught = handler.Flags switch
                {
                    ExceptionHandlingClauseOptions.Clause => StackValue.Of(handler.CatchType ?? typeof(object)),
                    ExceptionHandlingClauseOptions.Filter => StackValue.Unknown,
                    _ => null,
                };
                var state = new State(caught is null ? null : new(caught, next: null), _locals);

                _Continue(_indexes[handler.HandlerOffset], state);

                if (handler.Flags is ExceptionHandlingClauseOptions.Filter)
                {
                    _Continue(_indexes[handler.FilterOffset], state);
                }
            }
        } while (_queue.Count > 0);
    }

    private bool _IsReached(ExceptionHandlingClause handler)
    {
        for (
            var index = _indexes[handler.TryOffset];
            index < _instructions.Count && _instructions[index].Offset < handler.TryOffset + handler.TryLength;
            index++
        )
        {
            if (_states[index] is not null)
            {
                return true;
            }
        }

        return false;
    }

    private void _Continue(int index, State state)
    {
        var known = _states[index];
        var merged = known is null ? state : known.Merge(state, _locals);

        if (!ReferenceEquals(known, merged))
        {
            _states[index] = merged;
            _queue.Enqueue(index);
        }
    }

    private void _Step(int index, State state, bool isFinal)
    {
        var instruction = _instructions[index];
        var stack = new Stack(state.Values);
        var locals = state.Locals;

        switch (instruction.Code)
        {
            case ILOpCode.Ldarg_0 or ILOpCode.Ldarg_1 or ILOpCode.Ldarg_2 or ILOpCode.Ldarg_3:
                stack.Push(_arguments[instruction.Code - ILOpCode.Ldarg_0]);
                break;
            case ILOpCode.Ldarg or ILOpCode.Ldarg_s or ILOpCode.Ldarga or ILOpCode.Ldarga_s:
                stack.Push(_arguments[(int)instruction.Operand!]);
                break;
            case ILOpCode.Ldloc_0 or ILOpCode.Ldloc_1 or ILOpCode.Ldloc_2 or ILOpCode.Ldloc_3:
                stack.Push(locals[instruction.Code - ILOpCode.Ldloc_0]);
                break;
            case ILOpCode.Ldloc or ILOpCode.Ldloc_s or ILOpCode.Ldloca or ILOpCode.Ldloca_s:
                stack.Push(locals[(int)instruction.Operand!]);
                break;
            case ILOpCode.Stloc_0 or ILOpCode.Stloc_1 or ILOpCode.Stloc_2 or ILOpCode.Stloc_3:
                locals = _Store(locals, instruction.Code - ILOpCode.Stloc_0, stack.Pop());
                break;
            case ILOpCode.Stloc or ILOpCode.Stloc_s:
                locals = _Store(locals, (int)instruction.Operand!, stack.Pop());
                break;
            case ILOpCode.Ldstr:
                stack.Push(StackValue.Constant((string)instruction.Operand!));
                break;
            case ILOpCode.Ldnull:
                stack.Push(StackValue.Null);
                break;
            case ILOpCode.Ldc_i4_0 or ILOpCode.Ldc_i4_1:
                stack.Push(StackValue.Constant(instruction.Code is ILOpCode.Ldc_i4_1));
                break;
            case ILOpCode.Dup:
                var copied = stack.Pop();
                stack.Push(copied);
                stack.Push(copied);
                break;
            case ILOpCode.Ldind_ref or ILOpCode.Ldobj:
                break;
            case ILOpCode.Ldfld or ILOpCode.Ldflda:
                stack.Pop();
                var read = _ValueOf((FieldInfo)instruction.Operand!);
                stack.Push(read);

                if (
                    isFinal
                    && read is { Field: { } captured, Type: { } capturedType }
                    && capturedType.IsAssignableTo(typeof(Delegate))
                    && MemberNames.IsGenerated(captured.DeclaringType!)
                )
                {
                    _capturedDelegates.Add(captured);
                }

                break;
            case ILOpCode.Ldsfld or ILOpCode.Ldsflda:
                var field = (FieldInfo)instruction.Operand!;
                stack.Push(_ValueOf(field));

                if (isFinal)
                {
                    _staticFields.Add(field);
                }

                break;
            case ILOpCode.Ldelem_ref:
                stack.Pop();
                var array = stack.Pop();
                stack.Push(
                    array.Type is { IsArray: true } type ? StackValue.Of(type.GetElementType()!) : StackValue.Unknown
                );
                break;
            case ILOpCode.Ldelem:
                stack.Pop();
                stack.Pop();
                stack.Push(StackValue.Of((Type)instruction.Operand!));
                break;
            case ILOpCode.Castclass:
                stack.Push(stack.Pop().As((Type)instruction.Operand!));
                break;
            case ILOpCode.Box or ILOpCode.Unbox_any or ILOpCode.Unbox:
                // A box is an object even when the value in it is false or zero.
                stack.Push(stack.Pop().As((Type)instruction.Operand!) with { Truth = null });
                break;
            case ILOpCode.Isinst:
                var tested = (Type)instruction.Operand!;
                var value = stack.Pop();
                stack.Push(value.As(tested) with { Truth = _CanBe(value, tested) ? null : false });
                break;
            case ILOpCode.Ceq or ILOpCode.Cgt_un:
                var right = stack.Pop();
                var left = stack.Pop();
                stack.Push(_Compare(left, right, isEquality: instruction.Code is ILOpCode.Ceq));
                break;
            case ILOpCode.Ldftn:
                stack.Push(StackValue.Unknown with { Function = (MethodBase)instruction.Operand! });
                break;
            case ILOpCode.Ldvirtftn:
                stack.Pop();
                stack.Push(
                    StackValue.Unknown with
                    {
                        Function = (MethodBase)instruction.Operand!,
                        IsVirtualFunction = true,
                    }
                );
                break;
            case ILOpCode.Call or ILOpCode.Callvirt or ILOpCode.Newobj:
                _Call(index, instruction, stack, isFinal);
                break;
            case ILOpCode.Calli:
                // The number of values it takes hides in the signature, and what follows is unknown without it.
                _problem = "it calls a function pointer";
                return;
            case ILOpCode.Jmp:
                _problem = "it leaves through a jump to another method";
                return;
            case ILOpCode.Ret or ILOpCode.Throw or ILOpCode.Rethrow or ILOpCode.Endfinally or ILOpCode.Endfilter:
                return;
            case ILOpCode.Leave or ILOpCode.Leave_s:
                var end = (int)instruction.Operand!;
                var kept = _AfterFinally(locals, instruction.Offset, end);
                _ContinueUnlessFinal(isFinal, _indexes[end], new(values: null, kept));
                return;
            case ILOpCode.Br or ILOpCode.Br_s:
                _ContinueUnlessFinal(isFinal, _indexes[(int)instruction.Operand!], new(stack.Top, locals));
                return;
            case ILOpCode.Brtrue or ILOpCode.Brtrue_s or ILOpCode.Brfalse or ILOpCode.Brfalse_s:
                var truth = stack.Pop().Truth;
                var jumpsWhen = instruction.Code is ILOpCode.Brtrue or ILOpCode.Brtrue_s;

                if (truth is null || truth == jumpsWhen)
                {
                    _ContinueUnlessFinal(isFinal, _indexes[(int)instruction.Operand!], new(stack.Top, locals));
                }

                if (truth is not null && truth == jumpsWhen)
                {
                    return;
                }

                break;
            case ILOpCode.Switch:
                stack.Pop();

                foreach (var target in (int[])instruction.Operand!)
                {
                    _ContinueUnlessFinal(isFinal, _indexes[target], new(stack.Top, locals));
                }

                break;
            default:
                stack.Apply(instruction.OpCode);

                if (instruction.OpCode.FlowControl is FlowControl.Cond_Branch)
                {
                    _ContinueUnlessFinal(isFinal, _indexes[(int)instruction.Operand!], new(stack.Top, locals));
                }

                break;
        }

        if (index + 1 < _instructions.Count)
        {
            _ContinueUnlessFinal(isFinal, index + 1, new(stack.Top, locals));
        }
    }

    private void _ContinueUnlessFinal(bool isFinal, int index, State state)
    {
        if (!isFinal)
        {
            _Continue(index, state);
        }
    }

    private void _Call(int index, Instruction instruction, Stack stack, bool isFinal)
    {
        var method = (MethodBase)instruction.Operand!;
        var arguments = new StackValue[method.GetParameters().Length];

        for (var position = arguments.Length - 1; position >= 0; position--)
        {
            arguments[position] = stack.Pop();
        }

        var isNew = instruction.Code is ILOpCode.Newobj;
        var receiver = isNew || method.IsStatic ? null : stack.Pop();
        var constraint =
            index > 0 && _instructions[index - 1] is { Code: ILOpCode.Constrained, Operand: Type type } ? type : null;

        if (constraint is not null)
        {
            receiver = receiver?.As(constraint) ?? StackValue.Exactly(constraint);
        }

        if (isNew)
        {
            stack.Push(StackValue.Exactly(method.DeclaringType!));
        }
        else if (method is MethodInfo { ReturnType: var returned } && returned != typeof(void))
        {
            stack.Push(StackValue.Of(returned) with { Source = method });
        }

        if (!isFinal)
        {
            return;
        }

        if (isNew && typeof(Delegate).IsAssignableFrom(method.DeclaringType))
        {
            if (arguments is [var target, { Function: { } function } pointer])
            {
                _calls.Add(new(function, CallKind.Reference, pointer.IsVirtualFunction, target, []));
            }

            // The constructor itself says which delegate types the code creates.
            _calls.Add(new(method, CallKind.New, IsVirtual: false, Receiver: null, []));
            return;
        }

        _calls.Add(
            new(
                method,
                isNew ? CallKind.New : CallKind.Call,
                IsVirtual: instruction.Code is ILOpCode.Callvirt || constraint is not null,
                receiver,
                arguments
            )
        );
    }

    private StackValue[] _Store(StackValue[] locals, int index, StackValue value)
    {
        if (_sharedLocals.Contains(index) || locals[index] == value)
        {
            return locals;
        }

        StackValue[] changed = [.. locals];
        changed[index] = value.As(_locals[index].Type!);

        return changed;
    }

    private StackValue _ValueOf(FieldInfo field)
    {
        if (string.Equals(field.Name, _OuterInstanceField, StringComparison.Ordinal))
        {
            return
                !MemberNames.IsGenerated(field.FieldType)
                && _location.Self is { } self
                && field.FieldType.IsAssignableFrom(self)
                ? StackValue.Exactly(self)
                : StackValue.Of(field.FieldType);
        }

        if (_parameterFields.TryGetValue(field.Name, out var parameter) && _IsOwnField(field))
        {
            return parameter;
        }

        // The compiler keeps its own delegates in static fields and the variables of a state machine in instance ones.
        var isOwn =
            field.DeclaringType is { } type && MemberNames.IsGenerated(type) && (field.IsStatic || _IsOwnField(field));

        var declared = _isBehavior ? field.Module.ResolveField(field.MetadataToken)! : field;

        return _Declare(field.FieldType, declared.FieldType) with
        {
            Field = isOwn ? null : field,
        };
    }

    // The jump out of a try block runs its finally block first, which can write the variables again.
    private StackValue[] _AfterFinally(StackValue[] locals, int from, int to)
    {
        var kept = locals;

        foreach (var handler in _handlers)
        {
            if (
                handler.Flags is not ExceptionHandlingClauseOptions.Finally
                || !isInTry(handler, from)
                || isInTry(handler, to)
            )
            {
                continue;
            }

            for (
                var index = _indexes[handler.HandlerOffset];
                index < _instructions.Count
                    && _instructions[index].Offset < handler.HandlerOffset + handler.HandlerLength;
                index++
            )
            {
                if (_StoredLocal(_instructions[index]) is { } local && kept[local] != _locals[local])
                {
                    kept = ReferenceEquals(kept, locals) ? [.. locals] : kept;
                    kept[local] = _locals[local];
                }
            }
        }

        return kept;

        static bool isInTry(ExceptionHandlingClause handler, int offset) =>
            offset >= handler.TryOffset && offset < handler.TryOffset + handler.TryLength;
    }

    private static int? _StoredLocal(Instruction instruction)
    {
        return instruction.Code switch
        {
            ILOpCode.Stloc_0 or ILOpCode.Stloc_1 or ILOpCode.Stloc_2 or ILOpCode.Stloc_3 => instruction.Code
                - ILOpCode.Stloc_0,
            ILOpCode.Stloc or ILOpCode.Stloc_s => (int)instruction.Operand!,
            _ => null,
        };
    }

    private bool _IsOwnField(FieldInfo field) => _isStateMachine && field.DeclaringType == _body.DeclaringType;

    private static StackValue _Compare(StackValue left, StackValue right, bool isEquality)
    {
        // "x is T" compiles to a comparison of the test's result with null, and "!x" to one with zero.
        return right.Truth is false && left.Truth is { } truth
            ? StackValue.Constant(truth != isEquality)
            : StackValue.Of(typeof(bool));
    }

    private static bool _CanBe(StackValue value, Type type)
    {
        if (value.Type is not { } known)
        {
            return true;
        }

        known = Nullable.GetUnderlyingType(known) ?? known;

        if (type.IsAssignableFrom(known) || known.ContainsGenericParameters || type.ContainsGenericParameters)
        {
            return true;
        }

        if (value.IsExact)
        {
            return false;
        }

        return known.IsInterface || type.IsInterface || known.IsAssignableFrom(type);
    }

    /// <summary>What holds before an instruction. Instances are shared and never change.</summary>
    private sealed class State(Cell? values, StackValue[] locals)
    {
        public Cell? Values { get; } = values;

        public StackValue[] Locals { get; } = locals;

        public State Merge(State other, StackValue[] declared)
        {
            var mergedValues = _Merge(Values, other.Values);
            var mergedLocals = Locals;

            if (!ReferenceEquals(Locals, other.Locals))
            {
                for (var index = 0; index < Locals.Length; index++)
                {
                    var merged = StackValue.Merge(Locals[index], other.Locals[index]);

                    if (merged.Type is null && merged != StackValue.Null)
                    {
                        merged = declared[index];
                    }

                    if (merged != Locals[index])
                    {
                        mergedLocals = ReferenceEquals(mergedLocals, Locals) ? [.. Locals] : mergedLocals;
                        mergedLocals[index] = merged;
                    }
                }
            }

            return ReferenceEquals(mergedValues, Values) && ReferenceEquals(mergedLocals, Locals)
                ? this
                : new(mergedValues, mergedLocals);
        }

        private static Cell? _Merge(Cell? left, Cell? right)
        {
            if (left is null || right is null || ReferenceEquals(left, right))
            {
                return left;
            }

            var next = _Merge(left.Next, right.Next);
            var value = StackValue.Merge(left.Value, right.Value);

            return ReferenceEquals(next, left.Next) && value == left.Value ? left : new(value, next);
        }
    }

    private sealed class Cell(StackValue value, Cell? next)
    {
        public StackValue Value { get; } = value;

        public Cell? Next { get; } = next;
    }

    private sealed class Stack(Cell? top)
    {
        public Cell? Top { get; private set; } = top;

        public void Push(StackValue value) => Top = new(value, Top);

        public StackValue Pop()
        {
            var value = Top?.Value ?? StackValue.Unknown;
            Top = Top?.Next;

            return value;
        }

        public void Apply(OpCode code)
        {
            for (var count = _Popped(code.StackBehaviourPop); count > 0; count--)
            {
                Pop();
            }

            switch (code.StackBehaviourPush)
            {
                case StackBehaviour.Push0:
                    break;
                case StackBehaviour.Push1_push1:
                    Push(StackValue.Unknown);
                    Push(StackValue.Unknown);
                    break;
                default:
                    Push(StackValue.Unknown);
                    break;
            }
        }

        private static int _Popped(StackBehaviour behaviour)
        {
            return behaviour switch
            {
                StackBehaviour.Pop0 => 0,
                StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
                StackBehaviour.Pop1_pop1
                or StackBehaviour.Popi_pop1
                or StackBehaviour.Popi_popi
                or StackBehaviour.Popi_popi8
                or StackBehaviour.Popi_popr4
                or StackBehaviour.Popi_popr8
                or StackBehaviour.Popref_pop1
                or StackBehaviour.Popref_popi => 2,
                StackBehaviour.Popi_popi_popi
                or StackBehaviour.Popref_popi_popi
                or StackBehaviour.Popref_popi_popi8
                or StackBehaviour.Popref_popi_popr4
                or StackBehaviour.Popref_popi_popr8
                or StackBehaviour.Popref_popi_popref
                or StackBehaviour.Popref_popi_pop1 => 3,
                _ => throw new NotSupportedException($"The IL stack behavior {behaviour} is unknown."),
            };
        }
    }
}
