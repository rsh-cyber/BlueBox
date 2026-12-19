using Microsoft.ML.OnnxRuntime;
using Tokenizers.HuggingFace.Tokenizer;

namespace BlueBox.Core;

internal sealed class E5Encoder : IDisposable
{
    private const int Dimensions=384;
    private const int MaxLength=192;
    private readonly Tokenizer tokenizer;
    private readonly InferenceSession session;
    private const string ModelHash="4D24E2BC01A447951524466EF533E52944BF48509E6552810BCEE1A2711CB02C";
    private const string VocabularyHash="0B44A9D7B51C3C62626640CDA0E2C2F70FDACDC25BBBD68038369D14EBDF4C39";

    internal E5Encoder(){
        string folder=Path.Combine(AppContext.BaseDirectory,"models","e5");
        string model=CheckedFile(folder,"model_int8.onnx",ModelHash);
        string vocab=CheckedFile(folder,"tokenizer.json",VocabularyHash);
        using var options=new SessionOptions{
            IntraOpNumThreads=Math.Clamp(Environment.ProcessorCount/2,1,4),InterOpNumThreads=1,
            ExecutionMode=ExecutionMode.ORT_SEQUENTIAL
        };
        tokenizer=Tokenizer.FromFile(vocab);
        try{session=new InferenceSession(model,options);}
        catch{tokenizer.Dispose();throw;}
    }
    private static string CheckedFile(string folder,string name,string hash){
        string path=Path.Combine(folder,name);
        if(!File.Exists(path) || !SafeFiles.HashFile(path).Equals(hash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("内置 E5 文件缺失或指纹不符："+name);
        return path;
    }

    internal long[] Tokens(string text, bool passage = false){
        var pieces=tokenizer.Encode((passage ? "passage: " : "query: ")+text,true).First().Ids;
        var ids=pieces.Take(MaxLength).Select(i=>(long)i).ToArray();
        ids[^1]=2; // Preserve the XLM-R end token when truncating.
        return ids;
    }

    internal Dictionary<string,float[]> Encode(IEnumerable<string> texts,CancellationToken token, bool passage = false){
        var vectors=new Dictionary<string,float[]>(StringComparer.Ordinal);
        var items=texts.Distinct(StringComparer.Ordinal).Select(t=>(Text:t,Ids:Tokens(t, passage))).OrderBy(t=>t.Ids.Length);
        foreach(var batch in items.Chunk(16)){
            token.ThrowIfCancellationRequested();
            int width=batch[^1].Ids.Length;long[] shape=[batch.Length,width];
            var ids=new long[batch.Length*width];Array.Fill(ids,1L);
            var mask=new long[ids.Length];
            for(int i=0;i<batch.Length;i++){
                batch[i].Ids.CopyTo(ids,i*width);
                Array.Fill(mask,1L,i*width,batch[i].Ids.Length);
            }
            using var input=OrtValue.CreateTensorValueFromMemory(ids,shape);
            using var attention=OrtValue.CreateTensorValueFromMemory(mask,shape);
            using var types=OrtValue.CreateTensorValueFromMemory(new long[ids.Length],shape);
            var inputs=new Dictionary<string,OrtValue>{{"input_ids",input},{"attention_mask",attention}};
            if(session.InputMetadata.ContainsKey("token_type_ids"))inputs.Add("token_type_ids",types);
            using var options=new RunOptions();
            using var results=session.Run(options,inputs,["last_hidden_state"]);
            var values=results[0].GetTensorDataAsSpan<float>();
            if(values.Length!=batch.Length*width*Dimensions)throw new InvalidDataException("E5 输出维度异常。");
            for(int i=0;i<batch.Length;i++){
                var vector=new float[Dimensions];
                for(int t=0;t<batch[i].Ids.Length;t++){
                    int start=(i*width+t)*Dimensions;
                    for(int d=0;d<Dimensions;d++)vector[d]+=values[start+d];
                }
                // Normalizing the sum is equivalent to normalizing the attention-masked mean.
                float norm=MathF.Sqrt(vector.Sum(x=>x*x));
                if(!float.IsFinite(norm) || norm==0)throw new InvalidDataException("E5 输出无效。");
                for(int d=0;d<Dimensions;d++)vector[d]/=norm;
                vectors.Add(batch[i].Text,vector);
            }
        }
        return vectors;
    }
    public void Dispose(){session.Dispose();tokenizer.Dispose();}
}
