using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using TTS.Core;
using TTS.Core.Qwen3;

static void Check(bool passed, string message)
{
    if (!passed) throw new Exception(message);
    Console.WriteLine($"PASS  {message}");
}

ModelInfo model = QwenModel.Info;
Check(model.Files.Count == 32 && model.DownloadBytes == 4096152026, "Pinned model, deduplicated download size");
Check(model.Files.All(f => f.Sha256.Length == 64 && f.Size > 0 &&
    !Path.IsPathRooted(f.Name) && !f.Name.Contains("..")), "Manifest entries");
var chunks = Speech.Split("你好世界。明天见！𠀀测试", 5).ToArray();
Check(chunks.SequenceEqual(new[] { "你好世界。", "明天见！", "𠀀测试" }), "Sentence and surrogate boundaries");
byte[] wav = Speech.Wave(new float[][] { [-1, 0, 1], [0.5f] });
Check(wav.Length == 44 + 8 + 7200 && BitConverter.ToInt32(wav, 24) == 24000 &&
    BitConverter.ToInt32(wav, 40) == wav.Length - 44 && BitConverter.ToInt16(wav, 44) == -32767 &&
    BitConverter.ToInt16(wav, 48) == 32767, "24 kHz mono PCM16 with inter-sentence pause");
float[] logits = new float[3072];
logits[2150] = 999;
logits[42] = 500;
logits[3000] = 9999;
Check(Generator.Sample(logits, [], false) == 42 && Generator.Sample(logits, [], true) == 2150,
    "Reserved codec tokens excluded, EOS gated");
var fallback = Acceleration.Plan([], []);
Check(fallback[0].DirectML && fallback[^1] == Backend.Cpu, "DirectML before CPU without plug-in providers");

var temp = Directory.CreateTempSubdirectory("TTS-check-");
try
{
    File.WriteAllText(Path.Combine(temp.FullName, "vocab.json"), """{"a":0,"b":1,"ab":2}""");
    File.WriteAllText(Path.Combine(temp.FullName, "merges.txt"), "#version: 0.2\na b\n");
    var tokenizer = Embeddings.CreateTokenizer(temp.FullName);
    Check(tokenizer.EncodeToIds("ab").SequenceEqual(new[] { 2 }), "BPE loads without runtime JSON reflection");
    byte[] data = "test content"u8.ToArray();
    string hash = Convert.ToHexStringLower(SHA256.HashData(data));
    var sample = new ModelFile("test.bin", data.Length, hash);
    var manifest = new ModelInfo("test", "abc", new Uri("https://example.invalid/"),
        new ModelFile[] { sample, sample with { Name = "copy.bin" } });
    var handler = new RangeHandler(data);
    using var mock = new HttpClient(handler);
    var store = new ModelStore(manifest, temp.FullName, mock);
    string file = Path.Combine(temp.FullName, sample.Name);
    await File.WriteAllBytesAsync(file + ".part", data[..4]);
    Check(!store.Installed, "Incomplete download cannot be loaded");
    await store.InstallAsync(new Report<Transfer>(_ => { }), default);
    Check(handler.Count == 1 && handler.Start == 4 && store.Installed, "Resume and reuse identical weights");
    await store.VerifyAsync(default);
    var originalWrite = File.GetLastWriteTimeUtc(file);
    await File.WriteAllBytesAsync(file, new byte[data.Length]);
    File.SetLastWriteTimeUtc(file, originalWrite.AddMinutes(-1));
    bool detected = false;
    try { await store.VerifyAsync(default); }
    catch (InvalidDataException) { detected = true; }
    Check(detected, "Same-length corruption rejected");
    await store.InstallAsync(new Report<Transfer>(_ => { }), default);
    await store.VerifyAsync(default);
    store.Remove();
    Check(!store.Installed && !File.Exists(file), "Repair and removal");
    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    try { await store.InstallAsync(new Report<Transfer>(_ => { }), canceled.Token); }
    catch (OperationCanceledException) { }
    Check(!store.Installed && handler.Count == 2, "Canceled install stays offline");

    if (args.Contains("--model"))
    {
        // This mode runs only on request. No files are uploaded by the workflow.
        using var client = new HttpClient();
        var real = new ModelStore(model, temp.FullName, client);
        string last = "";
        await real.InstallAsync(new Report<Transfer>(t =>
        {
            if (last == t.File) return;
            Console.WriteLine($"Download {t.File}");
            last = t.File;
        }), default);
        var engine = new QwenEngine(real);
        var result = await engine.GenerateAsync(new("你好，世界。", "vivian", "chinese"),
            [Backend.Cpu], new Report<string>(Console.WriteLine), default);
        var audio = result.Wave;
        Check(audio.AsSpan(0, 4).SequenceEqual("RIFF"u8) && audio.Length > 12044 && audio.Length < 960044,
            $"Real Qwen3 synthesis produced {(audio.Length - 44) / 48000.0:F2} s of speech on CPU");
        var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(audio.AsSpan(44));
        int peak = 0;
        foreach (var s in samples) peak = Math.Max(peak, Math.Abs((int)s));
        Check(peak > 100, $"Non-silent waveform, peak {peak}");
    }
}
finally { temp.Delete(true); }

internal sealed partial class Report<T>(Action<T> report) : IProgress<T>
{
    void IProgress<T>.Report(T value) => report(value);
}

internal sealed partial class RangeHandler(byte[] data) : HttpMessageHandler
{
    public int Count { get; private set; }
    public int Start { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Count++;
        Start = (int)(request.Headers.Range?.Ranges.First().From ?? 0);
        var result = new HttpResponseMessage(Start > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(data[Start..])
        };
        if (Start > 0) result.Content.Headers.ContentRange = new ContentRangeHeaderValue(Start, data.Length - 1, data.Length);
        return Task.FromResult(result);
    }
}
