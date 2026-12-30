using System.Globalization;

namespace TTS.Core.Qwen3;

public static class QwenModel
{
    public const string Revision = "bbf4181ac201ef617b35158113e21ab7f42e9731";
    public const string Repository = "elbruno/Qwen3-TTS-12Hz-0.6B-CustomVoice-ONNX";
    public static readonly ModelInfo Info = new("Qwen3-TTS · 0.6B CustomVoice", Revision,
        new Uri($"https://huggingface.co/{Repository}/resolve/{Revision}/"), ReadManifest());

    private static List<ModelFile> ReadManifest()
    {
        using var stream = typeof(QwenModel).Assembly.GetManifestResourceStream("TTS.Core.Qwen3.files.txt")!;
        using var reader = new StreamReader(stream);
        List<ModelFile> files = [];
        while (reader.ReadLine() is { } line)
        {
            string[] parts = line.Split(' ');
            files.Add(new(parts[2], long.Parse(parts[1], CultureInfo.InvariantCulture), parts[0]));
        }
        return files;
    }
}
