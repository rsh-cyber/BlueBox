using System.Buffers.Binary;

namespace BlueBox.Core;

/// <summary>Bounded value-only interpreter. The numeric instruction identifiers are data, never callable addresses.</summary>
internal sealed class Xp3DripProgram(uint[] holder, uint[] context, Xp3DripProgram.Instruction[][] lanes)
{
    internal const int MaxSteps = 512;
    private const int MaxDepth = 16;

    internal enum Op : uint
    {
        Add = 0x17C50, Enter = 0x17C60, AddSaved = 0x17CB0, Multiply = 0x17CD0, Difference = 0x17CF0,
        Left = 0x17D10, Right = 0x17D30, SubtractSaved = 0x17D50, Shuffle = 0x17D70, Literal = 0x17DA0,
        Input = 0x17DB0, Decrement = 0x17DD0, Increment = 0x17DE0, Negate = 0x17DF0, Invert = 0x17E00,
        Lookup = 0x17E10, MaskedLookup = 0x17E30, Subtract = 0x17E50, Save = 0x17E60, Xor = 0x17E80,
        Return = 0x51D90
    }

    internal readonly record struct Instruction(uint Operand, Op Code);

    internal static void Validate(ReadOnlySpan<Instruction> code, int contextLength)
    {
        int depth = 0;
        foreach (var step in code)
        {
            if (depth < 0) throw new InvalidDataException("Drip lane 终止后仍有指令。");
            if (!Enum.IsDefined(step.Code)) throw new InvalidDataException("Drip 操作码不在许可表中。");
            if (step.Code is Op.Lookup or Op.MaskedLookup && step.Operand >= contextLength)
                throw new InvalidDataException("Drip 上下文索引或掩码越界。");
            if (step.Code == Op.Enter && ++depth > MaxDepth) throw new InvalidDataException("Drip 嵌套深度超限。");
            if (step.Code == Op.Return) --depth;
        }
        if (depth != -1) throw new InvalidDataException("Drip lane 或子程序未结束。");
    }

    // Each instruction consumes exactly one record. Subexpressions inherit the saved value and return only the accumulator.
    private uint Evaluate(Instruction[] steps, uint seed)
    {
        Span<uint> stack = stackalloc uint[MaxDepth];
        uint result = 0, saved = 0;
        int depth = 0;
        if (steps.Length > MaxSteps) throw new InvalidDataException("Drip 求值步数超限。");
        foreach (var (arg, op) in steps)
        {
            switch (op)
            {
                case Op.Enter:
                    if (depth == stack.Length) throw new InvalidDataException("Drip 求值嵌套超限。");
                    stack[depth++] = saved;
                    break;
                case Op.Return:
                    if (depth == 0) return result;
                    saved = stack[--depth];
                    break;
                case Op.Save:
                    saved = result;
                    break;
                default:
                    result = unchecked(op switch
                    {
                        Op.Add => result + arg,
                        Op.AddSaved => result + saved,
                        Op.Multiply => result * saved,
                        Op.Difference => saved - result,
                        Op.Left => result << (int)(saved & 15),
                        Op.Right => result >> (int)(saved & 15),
                        Op.SubtractSaved => result - saved,
                        Op.Shuffle => ((result & ~arg) << 1) | ((result & arg) >> 1),
                        Op.Literal => arg,
                        Op.Input => seed,
                        Op.Decrement => result - 1,
                        Op.Increment => result + 1,
                        Op.Negate => 0U - result,
                        Op.Invert => ~result,
                        Op.Lookup => context[arg],
                        Op.MaskedLookup => context[arg & result],
                        Op.Subtract => result - arg,
                        Op.Xor => result ^ arg,
                        _ => throw new InvalidDataException("Drip 操作码无效。")
                    });
                    break;
            }
        }
        throw new InvalidDataException("Drip lane 缺少终止指令。");
    }

    private ulong Expand(uint word)
    {
        var steps = lanes[word & 127];
        uint seed = word >> 7;
        return ((ulong)Evaluate(steps, ~seed) << 32) | Evaluate(steps, seed);
    }

    // The mode bit belongs to the Hxv4 descriptor. Per-record filter indices identify members, not modes.
    internal void Transform(Span<byte> data, ulong key, int filterFlag, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var transform = Prepare(key, filterFlag);
        for (int offset = 0; !data.IsEmpty;)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(data.Length, 64 * 1024);
            transform.ApplyChunk(data[..count], offset);
            offset += count;
            data = data[count..];
        }
    }

    internal ChunkTransform Prepare(ulong key, int filterFlag)
    {
        if (filterFlag is not (0 or 1)) throw new InvalidDataException("Drip 需要 Hxv4 描述符的单一模式位。");
        if (filterFlag == 0) key ^= ((ulong)holder[3] << 32) | holder[2];
        uint split = unchecked(holder[5] + (holder[4] & (uint)(key >> 16)));
        ulong first = Expand((uint)key), second = Expand((uint)(key >> 32));
        ulong prefix = ~Expand(~(uint)key);
        var header = new byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(header, prefix);
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(8), ~Expand((uint)prefix));
        return new(header, split, first, second);
    }

    // The header and both sparse pairs use absolute member positions, even in the second range.
    internal sealed class ChunkTransform(byte[] header, uint split, ulong firstState, ulong secondState)
    {
        private readonly RangeMask first = new(firstState);
        private readonly RangeMask second = new(secondState);

        internal void ApplyChunk(Span<byte> buffer, long memberOffset)
        {
            if (memberOffset < 0 || memberOffset > long.MaxValue - buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(memberOffset));
            if (memberOffset < header.Length)
            {
                int start = (int)memberOffset;
                int count = Math.Min(buffer.Length, header.Length - start);
                for (int i = 0; i < count; i++) buffer[i] ^= header[i + start];
            }
            int cut = (int)Math.Clamp(split - memberOffset, 0L, buffer.Length);
            first.Apply(buffer[..cut], memberOffset);
            second.Apply(buffer[cut..], memberOffset + cut);
        }
    }

    private readonly struct RangeMask
    {
        private readonly int sparseA, sparseB;
        private readonly byte mask, byteA, byteB;

        internal RangeMask(ulong state)
        {
            mask = (byte)state;
            if (mask == 0) mask = 0xA5;
            sparseA = (ushort)(state >> 48);
            sparseB = (ushort)(state >> 32);
            if (sparseB == sparseA) sparseB++; // 65535 + 1 must not wrap back to zero.
            byteA = (byte)(state >> 8);
            byteB = (byte)(state >> 16);
        }

        internal void Apply(Span<byte> range, long offset)
        {
            for (int i = 0; i < range.Length; i++) range[i] ^= mask;
            long a = sparseA - offset, b = sparseB - offset;
            if ((ulong)a < (ulong)range.Length) range[(int)a] ^= byteA;
            if ((ulong)b < (ulong)range.Length) range[(int)b] ^= byteB;
        }
    }
}
