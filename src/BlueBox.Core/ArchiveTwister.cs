namespace BlueBox.Core;

internal sealed class ArchiveTwister
{
    private const int StateLength=624,Period=397;
    private readonly uint[] state=new uint[StateLength];
    private int next=StateLength;

    private ArchiveTwister() { }

    internal static ArchiveTwister FromMt19937Seed(uint seed)
    {
        var random = new ArchiveTwister();
        random.state[0] = seed;
        for (int i = 1; i < random.state.Length; i++)
        {
            seed = unchecked(1812433253u * (seed ^ (seed >> 30)) + (uint)i);
            random.state[i] = seed;
        }
        return random;
    }

    internal ArchiveTwister(uint seed)
    {
        for(int i=0;i<state.Length;i++)
        {
            uint upper=seed&0xffff0000;
            seed=unchecked(seed*69069+1);
            state[i]=upper|(seed>>16);
            seed=unchecked(seed*69069+1);
        }
    }

    internal uint Next()
    {
        if(next==StateLength)
        {
            for(int i=0;i<state.Length;i++)
            {
                uint value=(state[i]&0x80000000)|(state[(i+1)%StateLength]&0x7fffffff);
                state[i]=state[(i+Period)%StateLength]^(value>>1)^((value&1)!=0?0x9908b0dfu:0u);
            }
            next=0;
        }
        uint word=state[next++];
        word^=word>>11;
        word^=(word<<7)&0x9d2c5680;
        word^=(word<<15)&0xefc60000;
        return word^(word>>18);
    }
}
