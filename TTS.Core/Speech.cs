using System.Buffers.Binary;
using System.Text;

namespace TTS.Core;

public record SpeechRequest(string Text, string Voice, string Language);
public record SpeechResult(byte[] Wave, string Devices);

public interface ISpeechEngine
{
    Task<SpeechResult> SynthesizeAsync(SpeechRequest request, IProgress<string> progress, CancellationToken token);
}

internal static class Speech
{
    // Bound the KV cache and vocoder working set. Prefer sentence boundaries.
    internal static IEnumerable<string> Split(string input, int limit = 100)
    {
        string text = input.Trim();
        if (text.Length == 0) throw new ArgumentException("请先输入朗读文本。");
        while (text.Length > limit)
        {
            int count = text.LastIndexOfAny(['。', '！', '？', '.', '!', '?', '\n', '；'], limit - 1, limit) + 1;
            if (count == 0) count = text.LastIndexOfAny(['，', ',', ' ', '、'], limit - 1, limit) + 1;
            if (count == 0) count = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
            yield return text[..count].Trim();
            text = text[count..].TrimStart();
        }
        if (text.Length > 0) yield return text;
    }

    internal static byte[] Wave(IReadOnlyList<float[]> chunks)
    {
        const int rate = 24000;
        int samples = chunks.Sum(c => c.Length) + (chunks.Count - 1) * 3600;
        if (samples <= 0) throw new InvalidDataException("模型未生成有效音频。");
        var data = new byte[checked(44 + samples * 2)];
        using var stream = new MemoryStream(data);
        using var writer = new BinaryWriter(stream, Encoding.ASCII);
        writer.Write("RIFF"u8);
        writer.Write(data.Length - 8);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(data.Length - 44);
        int index = 44;
        foreach (float[] chunk in chunks)
        {
            foreach (float sample in chunk)
            {
                if (!float.IsFinite(sample)) throw new InvalidDataException("音频样本异常，请重试。");
                short pcm = (short)MathF.Round(Math.Clamp(sample, -1, 1) * 32767);
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(index), pcm);
                index += 2;
            }
            index += 7200; // 150 ms silence between chunks
        }
        return data;
    }
}
