namespace BlueBox.Core;

internal sealed class EntisHuffman
{
    private const int Escape=int.MaxValue;
    private readonly Tree?[] trees=new Tree?[257];
    private int context,pendingZeros;

    internal void Reset()
    {
        Array.Clear(trees);
        context=0;pendingZeros=0;
    }

    internal void Decode(ReadOnlySpan<byte> encoded,Span<byte> output,CancellationToken token)
    {
        var bits=new BurikoBits(encoded);
        Decode(ref bits,output,token);
    }

    internal int ReadSymbol(ref BurikoBits bits) => (trees[0]??=new()).Read(ref bits,false);

    internal void Decode(ref BurikoBits bits,Span<byte> output,CancellationToken token)
    {
        int at=Math.Min(output.Length,pendingZeros);
        output[..at].Clear();
        pendingZeros-=at;
        while(at<output.Length)
        {
            if((at&0x3fff)==0)token.ThrowIfCancellationRequested();
            int symbol=(trees[context]??=new()).Read(ref bits,false);
            output[at++]=(byte)symbol;
            context=symbol;
            if(symbol!=0)continue;
            int zeros=(trees[256]??=new()).Read(ref bits,true)-1;
            int emit=Math.Min(zeros,output.Length-at);
            output.Slice(at,emit).Clear();
            at+=emit;pendingZeros=zeros-emit;
        }
    }

    private sealed class Tree
    {
        private const int Root=512;
        private struct Node(int weight,int parent,int code)
        {
            internal int Weight=weight, Parent=parent, Code=code;
        }

        private readonly Node[] nodes=new Node[Root+1];
        private int first=Root;

        internal int Read(ref BurikoBits bits,bool length)
        {
            if(first<Root)
            {
                int index=Root;
                while(nodes[index].Code>=0)index=nodes[index].Code+bits.Take(1);
                int value=~nodes[index].Code;
                nodes[index].Weight++;
                Normalize(index);
                if(nodes[Root].Weight>=0x4000)Rebuild();
                if(value!=Escape)return value;
            }
            int fresh=length?Gamma(ref bits):bits.Take(8);
            Insert(fresh);
            return fresh;
        }

        private static int Gamma(ref BurikoBits bits)
        {
            int value=1;
            while(bits.Take(1)!=0)
            {
                if(value>1<<26)throw new InvalidDataException("Entis 音频的零游程过长");
                value=2*value+bits.Take(1);
            }
            return value;
        }

        private void Insert(int symbol)
        {
            if(first==0)
            {
                int slot=nodes[0].Code==~Escape?1:0;
                nodes[slot].Code=~symbol;
                return;
            }
            first-=2;
            int index=first;
            if(index==Root-2)
            {
                nodes[index]=new(1,Root,~symbol);
                nodes[index+1]=new(1,Root,~Escape);
                nodes[Root]=new(2,-1,index);
                return;
            }
            int parent=index+2;
            var small=nodes[parent];
            nodes[index]=new(1,parent,~symbol);
            nodes[index+1]=small;
            nodes[index+1].Parent=parent;
            RepairChildren(index+1);
            nodes[parent]=new(1+small.Weight,small.Parent,index);
            Normalize(parent);
        }

        private void Normalize(int index)
        {
            while(index<Root)
            {
                int weight=nodes[index].Weight;
                int replacement=index+1;
                while(replacement<Root && nodes[replacement].Weight<weight)replacement++;
                replacement--;
                if(replacement!=index)
                {
                    int sourceParent=nodes[index].Parent,targetParent=nodes[replacement].Parent;
                    (nodes[index],nodes[replacement])=(nodes[replacement],nodes[index]);
                    nodes[index].Parent=sourceParent;nodes[replacement].Parent=targetParent;
                    RepairChildren(index);RepairChildren(replacement);
                }
                index=nodes[replacement].Parent;
                int child=nodes[index].Code;
                nodes[index].Weight=nodes[child].Weight+nodes[child+1].Weight;
            }
        }

        private void RepairChildren(int at)
        {
            int child=nodes[at].Code;
            if(child<0)return;
            nodes[child].Parent=at;nodes[child+1].Parent=at;
        }

        private void Rebuild()
        {
            var queue=new List<Node>(257);
            for(int i=first;i<Root;i++)
            {
                var node=nodes[i];
                if(node.Code>=0)continue;
                node.Weight=(node.Weight+1)/2;
                queue.Add(node);
            }
            for(int at=first;queue.Count>1;at+=2)
            {
                nodes[at]=queue[0];nodes[at+1]=queue[1];
                RepairChildren(at);RepairChildren(at+1);
                int weight=queue[0].Weight+queue[1].Weight;
                queue.RemoveRange(0,2);
                int position=queue.FindIndex(n=>n.Weight>=weight);
                queue.Insert(position<0?queue.Count:position,new(weight,-1,at));
            }
            nodes[Root]=queue[0];
            RepairChildren(Root);
        }
    }
}
