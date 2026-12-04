using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;

namespace Tests.Common;

/// <summary>One decoded instruction.</summary>
/// <param name="Code">What it does.</param>
/// <param name="Kind">What kind of operand it takes.</param>
/// <param name="Operand">
/// The token of a method, a field or whatever <c>ldtoken</c> loads, or the number of an argument or a local. Zero for
/// any other instruction.
/// </param>
internal readonly record struct IlInstruction(ILOpCode Code, OperandType Kind, int Operand);

/// <summary>Decodes a method's compiled instructions without loading the assembly that declares it.</summary>
internal static class IlInstructions
{
    private static readonly Dictionary<ushort, OperandType> Operands = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => unchecked((ushort)o.Value), o => o.OperandType);

    /// <summary>Every instruction in <paramref name="body"/>, in order.</summary>
    public static IReadOnlyList<IlInstruction> Decode(MethodBodyBlock body)
    {
        var instructions = new List<IlInstruction>();
        var il = body.GetILReader();
        while (il.RemainingBytes > 0)
        {
            ushort code = il.ReadByte();
            if (code == 0xFE)
                code = (ushort)(0xFE00 | il.ReadByte());

            var kind = Operands[code];
            var operand = kind switch
            {
                OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineTok => il.ReadInt32(),
                OperandType.ShortInlineVar => il.ReadByte(),
                OperandType.InlineVar => il.ReadUInt16(),
                _ => Skip(ref il, kind),
            };
            instructions.Add(new IlInstruction((ILOpCode)code, kind, operand));
        }

        return instructions;
    }

    private static int Skip(ref BlobReader il, OperandType kind)
    {
        // Worked out first: reading the number of jumps in a switch also moves the offset.
        var size = kind switch
        {
            OperandType.InlineNone => 0,
            OperandType.ShortInlineBrTarget or OperandType.ShortInlineI => 1,
            OperandType.InlineI8 or OperandType.InlineR => 8,
            OperandType.InlineSwitch => 4 * il.ReadInt32(),
            _ => 4,
        };
        il.Offset += size;
        return 0;
    }
}
