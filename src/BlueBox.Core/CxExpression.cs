namespace BlueBox.Core;

// Evaluates the Cx archive profile as unsigned arithmetic on a single argument.
// Each seed selects a bounded expression. The encoded lengths are part of the
// file format: a rejected construction still consumes the random choices it made.
internal sealed class CxExpression
{
    private delegate uint Formula(uint input);
    private readonly Formula[] formulas = new Formula[128];

    internal CxExpression(uint[] control, byte[] prolog, byte[] odd, byte[] even,
        Func<uint, Func<uint>>? createRandom = null)
    {
        ArgumentNullException.ThrowIfNull(control);
        if (control.Length != 1024)
            throw new ArgumentException("Cx 控制表需要 1024 个控制字。", nameof(control));
        RequirePermutation(prolog, 3);
        RequirePermutation(odd, 6);
        RequirePermutation(even, 8);
        uint[] values = Array.ConvertAll(control, static value => ~value);
        for (int seed = 0; seed < formulas.Length; seed++)
            formulas[seed] = new Builder((uint)seed, values, prolog, odd, even, createRandom?.Invoke((uint)seed)).Build();
    }

    internal (uint Value, uint Positions) Evaluate(uint hash)
    {
        Formula expression = formulas[hash & 127];
        uint input = hash >> 7;
        return (expression(input), expression(~input));
    }

    private static void RequirePermutation(byte[] order, int size)
    {
        if (order == null || order.Length != size || order.Any(value => value >= size) || order.Distinct().Count() != size)
            throw new ArgumentException($"Cx 操作顺序需要 0 至 {size - 1} 的排列。");
    }

    private sealed class BudgetExceeded : Exception { }

    private sealed class Builder(uint seed, uint[] table, byte[] leaves, byte[] pairs, byte[] singles, Func<uint>? random)
    {
        private uint state = seed;
        private int remaining;

        internal Formula Build()
        {
            for (int depth = 5; depth >= 1; depth--)
            {
                remaining = 128;
                try
                {
                    Reserve(9);
                    Formula tree = BuildNode(depth, true);
                    Reserve(6);
                    return tree;
                }
                catch (BudgetExceeded) { }
            }
            throw new InvalidDataException("无法在 Cx 长度限制内构造表达式。");
        }

        private void Reserve(int length)
        {
            if (remaining < length) throw new BudgetExceeded();
            remaining -= length;
        }

        private uint Draw()
        {
            if (random != null) return random();
            uint previous = state;
            state = unchecked(previous * 1103515245u + 12345u);
            return state ^ ((previous >> 16) | (previous << 16));
        }

        private Formula BuildNode(int depth, bool pair)
        {
            if (depth == 1) return Leaf();
            if (pair) Reserve(1);
            Formula first = BuildNode(depth - 1, (Draw() & 1) != 0);
            if (!pair) return Unary(first);
            Reserve(2);
            Formula second = BuildNode(depth - 1, (Draw() & 1) != 0);
            int op = pairs[Draw() % 6];
            Reserve(op switch { 0 or 1 => 9, 3 => 4, 4 => 3, _ => 2 });
            Reserve(1);
            return op switch
            {
                0 => x => second(x) >> (int)(first(x) & 15),
                1 => x => second(x) << (int)(first(x) & 15),
                2 => x => unchecked(first(x) + second(x)),
                3 => x => unchecked(first(x) - second(x)),
                4 => x => unchecked(first(x) * second(x)),
                _ => x => unchecked(second(x) - first(x))
            };
        }

        private Formula Leaf()
        {
            int op = leaves[Draw() % 3];
            if (op == 1)
            {
                Reserve(2);
                return static x => x;
            }
            Reserve(op == 2 ? 7 : 1);
            uint number = Draw();
            Reserve(4);
            uint value = op == 2 ? table[number & 1023] : number;
            return _ => value;
        }

        private Formula Unary(Formula child)
        {
            int op = singles[Draw() & 7];
            if (op >= 6)
            {
                bool add = op == 7 && (Draw() & 1) != 0;
                Reserve(1);
                uint constant = Draw();
                Reserve(4);
                if (op == 6) return x => child(x) ^ constant;
                return add ? x => unchecked(child(x) + constant) : x => unchecked(child(x) - constant);
            }
            Reserve(op switch { 0 or 2 => 2, 4 => 13, 5 => 21, _ => 1 });
            return op switch
            {
                0 => x => ~child(x),
                1 => x => unchecked(child(x) - 1u),
                2 => x => unchecked(0u - child(x)),
                3 => x => unchecked(child(x) + 1u),
                4 => x => table[child(x) & 1023],
                _ => x => SwapBitPairs(child(x))
            };
        }

        private static uint SwapBitPairs(uint value) =>
            ((value >> 1) & 0x55555555u) | ((value & 0x55555555u) << 1);
    }
}
