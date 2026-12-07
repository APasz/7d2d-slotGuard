using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;

internal static class MethodCompiler
{
    private static readonly IReadOnlyDictionary<short, OpCode> Opcodes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.FieldType == typeof(OpCode)).Select(field => (OpCode)field.GetValue(null)!).ToDictionary(code => code.Value);

    internal static Delegate Compile(MethodInfo original, MethodInfo transpiler)
    {
        Type[] parameters = new[] { original.DeclaringType! }.Concat(original.GetParameters().Select(parameter => parameter.ParameterType)).ToArray();
        var replacement = new DynamicMethod("Checked_" + original.Name, original.ReturnType, parameters, original.Module, skipVisibility: true);
        ILGenerator generator = replacement.GetILGenerator();
        var rewritten = (IEnumerable<CodeInstruction>)transpiler.Invoke(null, new object[] { Read(original, generator), original })!;
        foreach (CodeInstruction code in rewritten)
        {
            if (code.blocks.Count != 0) throw new InvalidOperationException("Unexpected exception boundary in inventory patch.");
            foreach (Label label in code.labels) generator.MarkLabel(label);
            OpCode opcode = code.opcode;
            if (opcode.OperandType == OperandType.ShortInlineBrTarget)
                opcode = Opcodes.Values.Single(value => value.Name == opcode.Name!.Substring(0, opcode.Name.Length - 2));
            Emit(generator, opcode, code.operand);
        }
        Type signature = Expression.GetDelegateType(parameters.Concat(new[] { original.ReturnType }).ToArray());
        Delegate compiled = replacement.CreateDelegate(signature);
        RuntimeHelpers.PrepareDelegate(compiled);
        return compiled;
    }

    private static List<CodeInstruction> Read(MethodInfo method, ILGenerator generator)
    {
        MethodBody body = method.GetMethodBody() ?? throw new InvalidOperationException($"No body in {method}.");
        if (body.ExceptionHandlingClauses.Count != 0) throw new InvalidOperationException("Inventory method contains exception handlers.");
        LocalBuilder[] locals = body.LocalVariables.Select(local => generator.DeclareLocal(local.LocalType, local.IsPinned)).ToArray();
        var instructions = new List<(int Offset, CodeInstruction Code)>();
        using var stream = new MemoryStream(body.GetILAsByteArray()!);
        using var reader = new BinaryReader(stream);
        Type[]? typeArguments = method.DeclaringType!.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
        Type[]? methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        while (stream.Position < stream.Length)
        {
            int offset = checked((int)stream.Position);
            byte first = reader.ReadByte();
            short value = first == 0xfe ? unchecked((short)(0xfe00 | reader.ReadByte())) : first;
            OpCode opcode = Opcodes[value];
            object? operand;
            switch (opcode.OperandType)
            {
                case OperandType.InlineNone: operand = null; break;
                case OperandType.ShortInlineI: operand = reader.ReadSByte(); break;
                case OperandType.InlineI: operand = reader.ReadInt32(); break;
                case OperandType.InlineI8: operand = reader.ReadInt64(); break;
                case OperandType.ShortInlineR: operand = reader.ReadSingle(); break;
                case OperandType.InlineR: operand = reader.ReadDouble(); break;
                case OperandType.InlineString: operand = method.Module.ResolveString(reader.ReadInt32()); break;
                case OperandType.InlineField: operand = method.Module.ResolveField(reader.ReadInt32(), typeArguments, methodArguments); break;
                case OperandType.InlineMethod: operand = method.Module.ResolveMethod(reader.ReadInt32(), typeArguments, methodArguments); break;
                case OperandType.InlineType: operand = method.Module.ResolveType(reader.ReadInt32(), typeArguments, methodArguments); break;
                case OperandType.InlineTok: operand = method.Module.ResolveMember(reader.ReadInt32(), typeArguments, methodArguments); break;
                case OperandType.InlineVar:
                case OperandType.ShortInlineVar:
                    int index = opcode.OperandType == OperandType.InlineVar ? reader.ReadUInt16() : reader.ReadByte();
                    operand = opcode.Name!.Contains("loc") ? locals[index] : (object)(short)index;
                    break;
                case OperandType.InlineBrTarget:
                case OperandType.ShortInlineBrTarget:
                    int relative = opcode.OperandType == OperandType.InlineBrTarget ? reader.ReadInt32() : reader.ReadSByte();
                    operand = checked((int)stream.Position + relative);
                    break;
                case OperandType.InlineSwitch:
                    int count = reader.ReadInt32();
                    var targets = new int[count];
                    for (int i = 0; i < count; i++) targets[i] = reader.ReadInt32();
                    int end = checked((int)stream.Position);
                    operand = targets.Select(target => target + end).ToArray();
                    break;
                default: throw new InvalidOperationException($"Unsupported operand type {opcode.OperandType}.");
            }
            instructions.Add((offset, new CodeInstruction(opcode, operand)));
        }
        var labels = new Dictionary<int, Label>();
        Label BranchLabel(int offset)
        {
            if (labels.TryGetValue(offset, out Label label)) return label;
            label = generator.DefineLabel();
            labels.Add(offset, label);
            instructions.Single(instruction => instruction.Offset == offset).Code.labels.Add(label);
            return label;
        }
        foreach ((int _, CodeInstruction code) in instructions)
        {
            if (code.opcode.OperandType == OperandType.InlineBrTarget || code.opcode.OperandType == OperandType.ShortInlineBrTarget)
                code.operand = BranchLabel((int)code.operand);
            else if (code.opcode.OperandType == OperandType.InlineSwitch)
                code.operand = ((int[])code.operand).Select(BranchLabel).ToArray();
        }
        return instructions.Select(instruction => instruction.Code).ToList();
    }

    private static void Emit(ILGenerator generator, OpCode opcode, object? operand)
    {
        switch (operand)
        {
            case null: generator.Emit(opcode); break;
            case LocalBuilder local: generator.Emit(opcode, local); break;
            case Label label: generator.Emit(opcode, label); break;
            case Label[] labels: generator.Emit(opcode, labels); break;
            case FieldInfo field: generator.Emit(opcode, field); break;
            case ConstructorInfo constructor: generator.Emit(opcode, constructor); break;
            case MethodInfo method: generator.Emit(opcode, method); break;
            case Type type: generator.Emit(opcode, type); break;
            case string text: generator.Emit(opcode, text); break;
            case sbyte number: generator.Emit(opcode, number); break;
            case short number: generator.Emit(opcode, number); break;
            case int number: generator.Emit(opcode, number); break;
            case long number: generator.Emit(opcode, number); break;
            case float number: generator.Emit(opcode, number); break;
            case double number: generator.Emit(opcode, number); break;
            default: throw new InvalidOperationException($"Unsupported IL operand {operand.GetType()}.");
        }
    }
}
