using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

internal sealed class BurikoProgram
{
    internal const int HeaderSize = 16;
    private const int MaxProgramBytes = 1024 * 1024;

    internal readonly record struct Instruction(int Offset, int Width, byte Opcode, int Operand, byte Modifier)
    {
        internal int Next => Offset + Width;
        internal bool IsInteger => Opcode is 0 or 1 or 2;
    }

    private readonly byte[] bytes;
    private readonly byte[] occupied;
    private readonly Dictionary<int, Instruction> byOffset;
    private readonly HashSet<int> entries;
    private readonly HashSet<int> startup;

    private BurikoProgram(byte[] bytes, byte[] occupied, Dictionary<int, Instruction> byOffset, HashSet<int> entries,
        HashSet<int> startup)
    {
        this.bytes = bytes;
        this.occupied = occupied;
        this.byOffset = byOffset;
        this.entries = entries;
        this.startup = startup;
        Instructions = byOffset.Values.OrderBy(instruction => instruction.Offset).ToArray();
    }

    internal IReadOnlyList<Instruction> Instructions { get; }

    internal bool TryInstruction(int offset, out Instruction instruction) => byOffset.TryGetValue(offset, out instruction);

    internal bool IsEntry(int offset) => entries.Contains(offset);

    internal bool IsStartupReachable(int offset) => startup.Contains(offset);

    internal ReadOnlySpan<byte> Bytes(Instruction instruction) => bytes.AsSpan(instruction.Offset, instruction.Width);

    internal bool IsStraightRun(int first, int end)
    {
        if (first < 0 || first >= end || end > Instructions.Count) return false;
        for (int index = first + 1; index < end; index++)
        {
            var previous = Instructions[index - 1];
            var current = Instructions[index];
            if (previous.Next != current.Offset || IsEntry(current.Offset)) return false;
        }
        return true;
    }

    internal string? Literal(int pointer, int minimum = HeaderSize, int maxLength = 96)
    {
        if (pointer < Math.Max(minimum, HeaderSize) || pointer >= bytes.Length || maxLength < 1) return null;
        var possible = bytes.AsSpan(pointer, Math.Min(maxLength, bytes.Length - pointer - 1) + 1);
        int end = possible.IndexOf((byte)0);
        if (end < 1 || occupied.AsSpan(pointer, end + 1).IndexOfAnyExcept((byte)0) >= 0) return null;
        try { return DataJson.Japanese.GetString(possible[..end]); }
        catch (DecoderFallbackException) { return null; }
    }

    internal struct Cursor(BurikoProgram program, int first)
    {
        private int next = program.Instructions[first].Offset;
        private bool allowEntry = true;
        internal readonly int Offset => next;

        internal bool Enter(int target)
        {
            allowEntry = target == next && program.IsEntry(target);
            return allowEntry;
        }

        internal bool Op(int opcode, int? operand = null)
        {
            if (!Peek(out var instruction) || instruction.Opcode != opcode ||
                operand is int expected && instruction.Operand != expected) return false;
            Advance(instruction);
            return true;
        }

        internal bool Number(out int value)
        {
            value = 0;
            if (!Peek(out var instruction) || !instruction.IsInteger) return false;
            value = instruction.Operand;
            Advance(instruction);
            return true;
        }

        internal bool Number(int value) => Number(out int actual) && actual == value;

        internal bool Local(int offset) => Op(0x04, offset);

        internal bool Local(out int offset) => Operand(0x04, out offset) && offset > 0 && (offset & 3) == 0;

        internal bool Load(int offset) => Local(offset) && Op(0x08, 2);

        internal bool Save(out int offset) => Local(out offset) && Op(0x0a, 2);

        internal bool Pointer(out int target) => Operand(0x05, out target);

        internal bool StoreMany(out int count)
        {
            count = 0;
            if (!Peek(out var instruction) || instruction is not { Opcode: 0x0c, Modifier: 2, Operand: > 0 }) return false;
            count = instruction.Operand;
            Advance(instruction);
            return true;
        }

        internal bool Jump(int operation, out int target, int? condition = null)
        {
            target = 0;
            if (!Peek(out var instruction) || instruction.Opcode != 0x06 || instruction.Modifier != operation ||
                condition is int cc && (instruction.Width != 5 || program.Bytes(instruction)[4] != cc)) return false;
            target = instruction.Operand;
            Advance(instruction);
            return true;
        }

        private readonly bool Peek(out Instruction instruction) =>
            program.TryInstruction(next, out instruction) && (allowEntry || !program.IsEntry(next));

        private bool Operand(int opcode, out int value)
        {
            value = 0;
            if (!Peek(out var instruction) || instruction.Opcode != opcode) return false;
            value = instruction.Operand;
            Advance(instruction);
            return true;
        }

        private void Advance(Instruction instruction)
        {
            next = instruction.Next;
            allowEntry = false;
        }
    }

    internal static BurikoProgram? ReadVerified(ProjectSession project, AssetRecord asset, CancellationToken token)
    {
        if (asset.Error.Length != 0 || asset.Sha256.Length != 64) return null;
        token.ThrowIfCancellationRequested();
        try
        {
            ProjectOrganizer.CheckPath(project.Root, asset.RawPath);
            using var input = File.OpenRead(asset.RawPath);
            if (input.Length is <= HeaderSize or > MaxProgramBytes) return null;
            byte[] bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            return StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexString(SHA256.HashData(bytes)), asset.Sha256)
                ? Decode(bytes, token) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    internal static BurikoProgram? Decode(byte[] bytes, CancellationToken token)
    {
        if (bytes.Length is <= HeaderSize or > MaxProgramBytes ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes) != HeaderSize ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)) != bytes.Length - HeaderSize ||
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(8)) != 0) return null;

        var occupied = new byte[bytes.Length];
        var instructions = new Dictionary<int, Instruction>();
        var pending = new Stack<int>();
        var entries = new HashSet<int> { HeaderSize };
        pending.Push(HeaderSize);
        int operations = 0;
        while (pending.TryPop(out int at))
        {
            token.ThrowIfCancellationRequested();
            for (; at < bytes.Length;)
            {
                if ((operations++ & 4095) == 0) token.ThrowIfCancellationRequested();
                if (occupied[at] == 2) return null;
                if (occupied[at] == 1) break;
                var next = bytes.AsSpan(at);
                int width = Width(next);
                if (width == 0 || width > next.Length ||
                    occupied.AsSpan(at + 1, width - 1).IndexOfAnyExcept((byte)0) >= 0) return null;

                occupied[at] = 1;
                occupied.AsSpan(at + 1, width - 1).Fill(2);
                byte opcode = next[0];
                int operand = opcode switch
                {
                    0x00 => (sbyte)next[1],
                    0x01 => BinaryPrimitives.ReadInt16LittleEndian(next[1..]),
                    0x02 => BinaryPrimitives.ReadInt32LittleEndian(next[1..]),
                    0x04 => BinaryPrimitives.ReadUInt16LittleEndian(next[1..]),
                    0x05 or 0x06 => at + BinaryPrimitives.ReadInt16LittleEndian(next[1..]),
                    0x0c => next[2],
                    _ => width > 1 ? next[1] : 0,
                };
                byte modifier = opcode switch
                {
                    0x06 when width > 3 => next[3],
                    0x0c => next[1],
                    _ => 0,
                };
                var instruction = new Instruction(at, width, opcode, operand, modifier);
                instructions.Add(at, instruction);
                if (opcode == 0x06)
                {
                    if (operand < HeaderSize || operand >= bytes.Length) return null;
                    if (entries.Add(operand)) pending.Push(operand);
                    if (modifier == 0x14) break;
                }
                if (opcode is 0x14 or 0x17 || opcode == 0xff && operand == 0xf8) break;
                at = instruction.Next;
            }
        }
        return new(bytes, occupied, instructions, entries, Startup(instructions, token));
    }

    private static HashSet<int> Startup(Dictionary<int, Instruction> instructions, CancellationToken token)
    {
        var reached = new HashSet<int>();
        var pending = new Stack<int>();
        pending.Push(HeaderSize);
        int operations = 0;
        while (pending.TryPop(out int at))
        {
            while (instructions.TryGetValue(at, out var op) && reached.Add(at))
            {
                if ((operations++ & 4095) == 0) token.ThrowIfCancellationRequested();
                // A raw code pointer can be a stored callback. Control-flow edges require a transfer instruction.
                if (op.Opcode == 0x06 && op.Modifier is 0x14 or 0x15 or 0x16) pending.Push(op.Operand);
                if (op.Opcode is 0x14 or 0x17 || op is { Opcode: 0x06, Modifier: 0x14 } or
                    { Opcode: 0xff, Operand: 0xf8 } or { Opcode: 0x80, Operand: 0x45 }) break;
                at = op.Next;
            }
        }
        return reached;
    }

    private static int Width(ReadOnlySpan<byte> instruction) => instruction[0] switch
    {
        0x00 or 0x80 or 0x81 or 0x90 or 0x91 or 0x92 or 0xa0 or 0xb0 or 0xc0 or 0xff => 2,
        0x08 or 0x09 or 0x0a => instruction.Length > 1 && instruction[1] <= 2 ? 2 : 0,
        0x01 or 0x04 or 0x05 => 3,
        0x0c => instruction.Length > 1 && instruction[1] <= 2 ? 3 : 0,
        0x02 => 5,
        0x06 => instruction.Length < 4 ? 0 : instruction[3] switch
        {
            0x14 or 0x16 => 4,
            0x15 => instruction.Length > 4 && instruction[4] <= 5 ? 5 : 0,
            _ => 3,
        },
        0x0b => instruction.Length > 1 ? 2 + instruction[1] : 0,
        0x10 or 0x11 or 0x14 or 0x16 or 0x17 or >= 0x20 and <= 0x2b or >= 0x30 and <= 0x35 or
            >= 0x38 and <= 0x3a or 0x40 or >= 0x42 and <= 0x45 or 0x48 or 0x49 or
            >= 0x50 and <= 0x5b or >= 0x5d and <= 0x71 or >= 0x74 and <= 0x7f => 1,
        _ => 0,
    };
}
