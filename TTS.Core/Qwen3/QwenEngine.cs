using Microsoft.ML.OnnxRuntime;
using System.Numerics.Tensors;
using Outputs = Microsoft.ML.OnnxRuntime.IDisposableReadOnlyCollection<Microsoft.ML.OnnxRuntime.OrtValue>;

namespace TTS.Core.Qwen3;

public sealed class QwenEngine(ModelStore store) : ISpeechEngine
{
    public Task<SpeechResult> SynthesizeAsync(SpeechRequest request, IProgress<string> progress, CancellationToken token)
        => Task.Run(async () =>
        {
            progress.Report("正在检测本机推理设备…");
            var backends = await Acceleration.DiscoverAsync(token);
            return await GenerateAsync(request, backends, progress, token);
        }, token);

    internal async Task<SpeechResult> GenerateAsync(SpeechRequest request, Backend[] plans,
        IProgress<string> progress, CancellationToken token)
    {
        string[] parts = Speech.Split(request.Text).ToArray();
        progress.Report("正在校验语音模型…");
        await store.VerifyAsync(token);
        progress.Report("正在准备音色和分词器…");
        using var embeddings = new Embeddings(store.Folder);
        Graph Open(string name) => new(Path.Combine(store.Folder, name + ".onnx"), plans, progress);
        using var prefill = Open("talker_prefill");
        using var decode = Open("talker_decode");
        using var predictor = Open("code_predictor");
        using var vocoder = Open("vocoder");
        var generator = new Generator(embeddings, prefill, decode, predictor, vocoder, token);
        List<float[]> chunks = [];
        for (int i = 0; i < parts.Length; i++)
        {
            string part = $"第 {i + 1} / {parts.Length} 段";
            progress.Report($"正在合成{part}…");
            float[] prompt = embeddings.Prompt(parts[i], request.Voice, request.Language, token);
            chunks.Add(generator.Render(prompt, frames =>
                progress.Report($"正在合成{part} · 已生成 {frames * 0.08:F1} 秒")));
        }
        token.ThrowIfCancellationRequested();
        string priority = string.Join(" / ", new[] { prefill, decode, predictor, vocoder }
            .Select(g => g.Priority).Distinct());
        return new(Speech.Wave(chunks), priority);
    }
}

internal sealed class Generator(Embeddings table, Graph prefill, Graph decode, Graph predictor,
    Graph vocoder, CancellationToken token)
{
    private const int Width = Embeddings.Width, Layers = 28, Heads = 8, HeadDim = 128;
    private const int Stop = 2150, MaxFrames = 1500;
    private static readonly string[] PredictOutputs = ["logits", "present_keys", "present_values"];
    private static readonly string[] DecodeOutputs = ["logits", "hidden_states", "present_keys", "present_values"];

    private static OrtValue Tensor<T>(T[] buffer, params long[] shape) where T : unmanaged
        => OrtValue.CreateTensorValueFromMemory(buffer, shape);

    private Outputs Start(float[] prompt, int length)
    {
        long[] positions = new long[length * 3];
        for (int i = 0; i < positions.Length; i++) positions[i] = i % length;
        using var x = Tensor(prompt, 1, length, Width);
        using var mask = Tensor(Enumerable.Repeat(1L, length).ToArray(), 1, length);
        using var pos = Tensor(positions, 3, 1, length);
        return prefill.Run(new() { ["inputs_embeds"] = x, ["attention_mask"] = mask, ["position_ids"] = pos },
            null, token);
    }

    // Prefill exports separate K,V outputs for each layer. Decode takes a stacked
    // cache and returns the same layout, so subsequent steps reuse ORT memory.
    private static OrtValue Stack(Outputs initial, int first, int length)
    {
        int stride = length * Heads * HeadDim;
        float[] values = new float[Layers * stride];
        for (int layer = 0; layer < Layers; layer++)
            initial[first + layer * 2].GetTensorDataAsSpan<float>().CopyTo(values.AsSpan(layer * stride, stride));
        return Tensor(values, Layers, 1, Heads, length, HeadDim);
    }

    private Outputs Advance(float[] embedding, long position, OrtValue keys, OrtValue values)
    {
        using var x = Tensor(embedding, 1, 1, Width);
        using var mask = Tensor(Enumerable.Repeat(1L, (int)position + 1).ToArray(), 1, position + 1);
        using var pos = Tensor(new[] { position, position, position }, 3, 1, 1);
        return decode.Run(new()
        {
            ["inputs_embeds"] = x, ["attention_mask"] = mask, ["position_ids"] = pos,
            ["past_keys"] = keys, ["past_values"] = values
        }, DecodeOutputs, token);
    }

    private float[] CompleteFrame(long[] codes, ReadOnlySpan<float> hidden)
    {
        float[] next = table.Code(0, (int)codes[0]).ToArray();
        float[] input = new float[Width * 2];
        hidden[^Width..].CopyTo(input);
        next.CopyTo(input, Width);
        using var noKeys = Tensor(Array.Empty<float>(), 5, 1, Heads, 0, HeadDim);
        using var noValues = Tensor(Array.Empty<float>(), 5, 1, Heads, 0, HeadDim);
        Outputs? previous = null;
        try
        {
            for (int group = 1; group < codes.Length; group++)
            {
                using var x = Tensor(input, 1, group == 1 ? 2 : 1, Width);
                using var step = Tensor(new long[] { group - 1 }, 1);
                Outputs result = predictor.Run(new()
                {
                    ["inputs_embeds"] = x, ["generation_steps"] = step,
                    ["past_keys"] = previous?[1] ?? noKeys, ["past_values"] = previous?[2] ?? noValues
                }, PredictOutputs, token);
                previous?.Dispose();
                previous = result;
                int code = Sample(result[0].GetTensorDataAsSpan<float>()[^2048..], null, false);
                codes[group] = code;
                var embedding = table.Code(group, code);
                TensorPrimitives.Add(next, embedding, next);
                embedding.CopyTo(input);
            }
        }
        finally { previous?.Dispose(); }
        TensorPrimitives.Add(next, table.Padding, next);
        return next;
    }

    public float[] Render(float[] prompt, Action<int> report)
    {
        int length = prompt.Length / Width;
        using var initial = Start(prompt, length);
        using var keys = Stack(initial, 2, length);
        using var values = Stack(initial, 3, length);
        Outputs? state = null;
        List<long[]> frames = [];
        HashSet<int> used = [];
        try
        {
            while (frames.Count < MaxFrames)
            {
                var current = state ?? initial;
                int code = Sample(current[0].GetTensorDataAsSpan<float>()[^3072..], used, frames.Count >= 2);
                if (code == Stop) break;
                used.Add(code);
                long[] codes = new long[16];
                codes[0] = code;
                float[] next = CompleteFrame(codes, current[1].GetTensorDataAsSpan<float>());
                var output = Advance(next, length + frames.Count, state?[2] ?? keys, state?[3] ?? values);
                state?.Dispose();
                state = output;
                frames.Add(codes);
                if (frames.Count % 5 == 0) report(frames.Count);
            }
        }
        finally { state?.Dispose(); }

        if (frames.Count == MaxFrames) throw new InvalidDataException("单段语音过长，请在长句中增加标点后重试。");
        long[] packed = new long[frames.Count * 16];
        for (int i = 0; i < frames.Count; i++)
            for (int g = 0; g < 16; g++) packed[g * frames.Count + i] = frames[i][g];
        using var input = Tensor(packed, 1, 16, frames.Count);
        using var wave = vocoder.Run(new() { ["codes"] = input }, null, token);
        var pcm = wave[0].GetTensorDataAsSpan<float>();
        if (pcm.Length != frames.Count * 1920 || !float.IsFinite(TensorPrimitives.MaxMagnitude(pcm)))
            throw new InvalidDataException("声码器返回了无效的音频。");
        return pcm.ToArray();
    }

    // Top-50 categorical sampling, temperature 0.9. Restrict the talker to audio IDs and EOS.
    internal static int Sample(ReadOnlySpan<float> logits, HashSet<int>? used, bool canStop)
    {
        Span<float> scores = stackalloc float[2049];
        Span<int> indices = stackalloc int[2049];
        logits[..2048].CopyTo(scores);
        scores[2048] = canStop ? logits[Stop] : float.NegativeInfinity;
        for (int i = 0; i < indices.Length; i++) indices[i] = i;
        if (used != null)
            foreach (int id in used) scores[id] *= scores[id] > 0 ? 1 / 1.05f : 1.05f;
        scores.Sort(indices);
        float peak = scores[^1], sum = 0;
        if (!float.IsFinite(peak) || float.IsNaN(scores[0])) throw new InvalidDataException("模型输出异常。");
        for (int i = 1; i <= 50; i++) sum += scores[^i] = MathF.Exp((scores[^i] - peak) / 0.9f);
        float draw = Random.Shared.NextSingle() * sum;
        for (int i = 1; i <= 50; i++)
            if ((draw -= scores[^i]) <= 0) return indices[^i] == 2048 ? Stop : indices[^i];
        return indices[^1] == 2048 ? Stop : indices[^1];
    }
}
