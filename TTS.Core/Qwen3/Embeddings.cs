using Microsoft.ML.Tokenizers;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TTS.Core.Qwen3;

// Dimensions and control tokens belong to the pinned 0.6B CustomVoice export.
internal sealed partial class Embeddings : IDisposable
{
    internal const int Width = 1024;
    private const int TextWidth = 2048;
    private const int HeaderLength = 128; // All the pinned float32 NPY arrays use v1 headers.
    private readonly BpeTokenizer _tokenizer;
    private readonly JsonElement _config, _voices;
    private readonly float[] _fc1, _bias1, _fc2, _bias2;
    private readonly float[][] _codebooks;
    private readonly FileStream _text;
    private readonly Dictionary<int, float[]> _projected = [];

    internal static BpeTokenizer CreateTokenizer(string vocab)
    {
        // The filename overload deserializes vocabulary via reflection, which is
        // unavailable in Native AOT. Pass already-parsed entries to Tokenizers.
        var json = JsonElement.Parse(File.ReadAllBytes(Path.Combine(vocab, "vocab.json")));
        var entries = json.EnumerateObject().Select(p => KeyValuePair.Create(p.Name, p.Value.GetInt32()));
        return BpeTokenizer.Create(new BpeOptions(entries)
        {
            Merges = File.ReadLines(Path.Combine(vocab, "merges.txt")).Skip(1),
            PreTokenizer = new RegexPreTokenizer(Pieces(), null),
            ByteLevel = true,
            FuseUnknownTokens = false
        });
    }

    public Embeddings(string directory)
    {
        string path = Path.Combine(directory, "embeddings");
        _tokenizer = CreateTokenizer(Path.Combine(directory, "tokenizer"));
        _voices = JsonElement.Parse(File.ReadAllBytes(Path.Combine(path, "speaker_ids.json")));
        _config = JsonElement.Parse(File.ReadAllBytes(Path.Combine(path, "config.json")));
        float[] Load(string name)
        {
            using var file = File.OpenRead(Path.Combine(path, name + ".npy"));
            file.Position = HeaderLength;
            float[] values = new float[(file.Length - HeaderLength) / sizeof(float)];
            file.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
            return values;
        }

        _fc1 = Load("text_projection_fc1_weight");
        _bias1 = Load("text_projection_fc1_bias");
        _fc2 = Load("text_projection_fc2_weight");
        _bias2 = Load("text_projection_fc2_bias");
        _codebooks = new float[16][];
        _codebooks[0] = Load("talker_codec_embedding");
        for (int i = 1; i < 16; i++) _codebooks[i] = Load($"cp_codec_embedding_{i - 1}");
        // Only read the rows in the prompt instead of loading 1.24 GB per request.
        _text = File.OpenRead(Path.Combine(path, "text_embedding.npy"));
    }

    [GeneratedRegex(@"(?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+")]
    private static partial Regex Pieces();

    public ReadOnlySpan<float> Code(int group, int id) => _codebooks[group].AsSpan(id * Width, Width);
    public ReadOnlySpan<float> Padding => Project(151671);

    private float[] Project(int id)
    {
        if (_projected.TryGetValue(id, out var value)) return value;
        Span<float> input = stackalloc float[TextWidth];
        _text.Position = HeaderLength + (long)id * TextWidth * sizeof(float);
        _text.ReadExactly(MemoryMarshal.AsBytes(input));
        Span<float> hidden = stackalloc float[TextWidth];
        for (int i = 0; i < hidden.Length; i++)
        {
            float x = TensorPrimitives.Dot(input, _fc1.AsSpan(i * TextWidth, TextWidth)) + _bias1[i];
            hidden[i] = x / (1 + MathF.Exp(-x));
        }
        value = new float[Width];
        for (int i = 0; i < Width; i++)
            value[i] = TensorPrimitives.Dot(hidden, _fc2.AsSpan(i * TextWidth, TextWidth)) + _bias2[i];
        return _projected[id] = value;
    }

    // Qwen non-streaming prompt: role, language and voice, full text + EOS, then codec BOS.
    public float[] Prompt(string text, string voice, string language, CancellationToken token)
    {
        JsonElement dialect = _config.GetProperty("speaker_dialect").GetProperty(voice);
        if (language is "auto" or "chinese" && dialect.ValueKind == JsonValueKind.String)
            language = dialect.GetString()!;
        int[] prefix = language == "auto" ? [2155, 2156, 2157] :
            [2154, 2156, _config.GetProperty("language_ids").GetProperty(language).GetInt32(), 2157];
        var ids = _tokenizer.EncodeToIds(text, considerNormalization: false);
        float[] result = new float[(3 + prefix.Length + 2 + ids.Count + 2) * Width];
        int offset = 0;
        void Row(int word, int? code = null)
        {
            token.ThrowIfCancellationRequested();
            var dest = result.AsSpan(offset, Width);
            Project(word).CopyTo(dest);
            if (code.HasValue) TensorPrimitives.Add(dest, Code(0, code.Value), dest);
            offset += Width;
        }

        Row(151644); Row(77091); Row(198); // <|im_start|>assistant followed by a newline
        foreach (int languageCode in prefix) Row(151671, languageCode);
        Row(151671, _voices.GetProperty(voice).GetInt32());
        Row(151672, 2148);
        foreach (int id in ids) Row(id, 2148);
        Row(151673, 2148);
        Row(151671, 2149);
        return result;
    }

    public void Dispose() => _text.Dispose();
}
