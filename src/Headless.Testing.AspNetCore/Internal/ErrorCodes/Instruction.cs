// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;

namespace Headless.Testing.AspNetCore.Internal.ErrorCodes;

/// <summary>One IL instruction with its operand resolved.</summary>
/// <param name="Offset">The offset in the method body.</param>
/// <param name="OpCode">The instruction, with its effect on the stack.</param>
/// <param name="Operand">
/// The string, the member, the variable's index, the target offset of a branch, or the target offsets of a switch;
/// <see langword="null"/> when the walk does not need it.
/// </param>
internal readonly record struct Instruction(int Offset, OpCode OpCode, object? Operand)
{
    private static readonly FrozenDictionary<ILOpCode, OpCode> _OpCodes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(static field => (OpCode)field.GetValue(null)!)
        .ToFrozenDictionary(_CodeOf);

    public ILOpCode Code => _CodeOf(OpCode);

    /// <summary>Reads a method body.</summary>
    /// <remarks>Members come closed over the type arguments of <paramref name="scope"/>.</remarks>
    public static List<Instruction> Read(byte[] il, MethodBase scope)
    {
        var typeArguments = scope.DeclaringType is { IsGenericType: true } type ? type.GetGenericArguments() : null;
        var methodArguments = scope is MethodInfo { IsGenericMethod: true } ? scope.GetGenericArguments() : null;
        var module = scope.Module;
        var instructions = new List<Instruction>(il.Length / 2);
        var position = 0;

        while (position < il.Length)
        {
            var offset = position;
            int value = il[position++];

            if (value == 0xFE)
            {
                value = (value << 8) | il[position++];
            }

            var code = _OpCodes[(ILOpCode)value];
            var rest = il.AsSpan(position);
            object? operand = null;

            switch (code.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                    position += 1;
                    operand = position + (sbyte)rest[0];
                    break;
                case OperandType.InlineBrTarget:
                    position += 4;
                    operand = position + BinaryPrimitives.ReadInt32LittleEndian(rest);
                    break;
                case OperandType.InlineSwitch:
                    var targets = new int[BinaryPrimitives.ReadInt32LittleEndian(rest)];
                    position += 4 + (4 * targets.Length);

                    for (var index = 0; index < targets.Length; index++)
                    {
                        targets[index] = position + BinaryPrimitives.ReadInt32LittleEndian(rest[(4 + (4 * index))..]);
                    }

                    operand = targets;
                    break;
                case OperandType.ShortInlineVar:
                    position += 1;
                    operand = (int)rest[0];
                    break;
                case OperandType.InlineVar:
                    position += 2;
                    operand = (int)BinaryPrimitives.ReadUInt16LittleEndian(rest);
                    break;
                case OperandType.ShortInlineI:
                    position += 1;
                    operand = (int)(sbyte)rest[0];
                    break;
                case OperandType.InlineI:
                    position += 4;
                    operand = BinaryPrimitives.ReadInt32LittleEndian(rest);
                    break;
                case OperandType.InlineString:
                    position += 4;
                    operand = module.ResolveString(BinaryPrimitives.ReadInt32LittleEndian(rest));
                    break;
                case OperandType.InlineMethod:
                    position += 4;
                    operand = module.ResolveMethod(
                        BinaryPrimitives.ReadInt32LittleEndian(rest),
                        typeArguments,
                        methodArguments
                    );
                    break;
                case OperandType.InlineField:
                    position += 4;
                    operand = module.ResolveField(
                        BinaryPrimitives.ReadInt32LittleEndian(rest),
                        typeArguments,
                        methodArguments
                    );
                    break;
                case OperandType.InlineType:
                    position += 4;
                    operand = module.ResolveType(
                        BinaryPrimitives.ReadInt32LittleEndian(rest),
                        typeArguments,
                        methodArguments
                    );
                    break;
                case OperandType.InlineSig:
                    position += 4;
                    operand = module.ResolveSignature(BinaryPrimitives.ReadInt32LittleEndian(rest));
                    break;
                case OperandType.InlineTok:
                case OperandType.ShortInlineR:
                    position += 4;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    position += 8;
                    break;
                default:
                    throw new NotSupportedException($"The IL operand type {code.OperandType} is unknown.");
            }

            instructions.Add(new(offset, code, operand));
        }

        return instructions;
    }

    private static ILOpCode _CodeOf(OpCode code) => (ILOpCode)unchecked((ushort)code.Value);
}
