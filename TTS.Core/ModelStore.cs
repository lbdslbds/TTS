using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace TTS.Core;

public record ModelFile(string Name, long Size, string Sha256);
public record ModelInfo(string Name, string Revision, Uri Source, IReadOnlyList<ModelFile> Files)
{
    public long DownloadBytes => Files.DistinctBy(f => f.Sha256).Sum(f => f.Size);
}

public record Transfer(string File, long Bytes, long Total, bool Checking = false);

/// <summary>Only InstallAsync accesses the network. A partial file is never an inference input.</summary>
public sealed class ModelStore(ModelInfo model, string directory, HttpClient client)
{
    public ModelInfo Model => model;
    public string Folder => directory;
    private string Receipt => Path.Combine(directory, ".ready-" + model.Revision);
    private string PathOf(ModelFile file) => Path.Combine(directory, file.Name);
    private readonly Dictionary<string, DateTime> _verifiedWrites = [];

    public bool Installed => File.Exists(Receipt) && model.Files.All(f =>
        new FileInfo(PathOf(f)) is { Exists: true } info && info.Length == f.Size);

    // The UI serializes installation, synthesis and removal. Recheck modified files,
    // but avoid reading several GB again on each utterance in this process.
    public async Task VerifyAsync(CancellationToken token)
    {
        if (!Installed) throw new InvalidDataException("请先在设置中下载语音模型。");
        foreach (var file in model.Files)
        {
            token.ThrowIfCancellationRequested();
            string path = PathOf(file);
            var written = File.GetLastWriteTimeUtc(path);
            if (_verifiedWrites.TryGetValue(path, out var checkedAt) && written == checkedAt) continue;
            if (!await ValidAsync(path, file, token))
                throw new InvalidDataException($"模型文件 {file.Name} 损坏，请在设置中校验并修复。");
            _verifiedWrites[path] = written;
        }
    }

    public async Task InstallAsync(IProgress<Transfer> progress, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        _verifiedWrites.Clear();
        File.Delete(Receipt);
        Dictionary<string, string> verified = [];
        long completed = 0, total = model.DownloadBytes;
        foreach (var file in model.Files)
        {
            token.ThrowIfCancellationRequested();
            string target = PathOf(file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            progress.Report(new(file.Name, completed, total, true));
            if (verified.TryGetValue(file.Sha256, out string? original))
            {
                if (!await ValidAsync(target, file, token))
                {
                    File.Delete(target);
                    try { File.CreateHardLink(target, original); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                    {
                        File.Copy(original, target);
                    }
                }
                _verifiedWrites[target] = File.GetLastWriteTimeUtc(target);
                continue;
            }

            if (!await ValidAsync(target, file, token))
            {
                string part = target + ".part";
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        await FetchAsync(file, part, offset =>
                            progress.Report(new(file.Name, completed + offset, total)), token);
                        progress.Report(new(file.Name, completed + file.Size, total, true));
                        if (!await ValidAsync(part, file, token))
                        {
                            File.Delete(part);
                            throw new InvalidDataException($"SHA-256 校验失败，已丢弃 {file.Name}，请重新下载。");
                        }
                        File.Move(part, target, overwrite: true);
                        break;
                    }
                    catch (Exception ex) when (attempt < 2 && !token.IsCancellationRequested &&
                        ex is HttpRequestException or IOException or OperationCanceledException)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1 << attempt), token);
                    }
                }
            }
            verified.Add(file.Sha256, target);
            _verifiedWrites[target] = File.GetLastWriteTimeUtc(target);
            completed += file.Size;
        }
        token.ThrowIfCancellationRequested();
        await File.WriteAllTextAsync(Receipt, model.Revision, token);
        progress.Report(new("完成", total, total));
    }

    public void Remove()
    {
        _verifiedWrites.Clear();
        if (!Directory.Exists(directory)) return;
        File.Delete(Receipt);
        foreach (var file in model.Files)
        {
            File.Delete(PathOf(file));
            File.Delete(PathOf(file) + ".part");
        }
    }

    private static async Task<bool> ValidAsync(string path, ModelFile file, CancellationToken token)
    {
        if (!File.Exists(path)) return false;
        await using var stream = File.OpenRead(path);
        if (stream.Length != file.Size) return false;
        byte[] digest = await SHA256.HashDataAsync(stream, token);
        return Convert.ToHexStringLower(digest) == file.Sha256;
    }

    private async Task FetchAsync(ModelFile file, string part, Action<long> report, CancellationToken token)
    {
        long start = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (start == file.Size) return;
        if (start > file.Size) start = 0;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(model.Source, file.Name));
        if (start > 0) request.Headers.Range = new RangeHeaderValue(start, null);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && start > 0)
            File.Delete(part);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            if (response.Content.Headers.ContentRange is not { From: long first, Length: long length } ||
                first != start || length != file.Size)
                throw new InvalidDataException("服务器返回的续传位置有误。");
        }
        else start = 0; // Some mirrors ignore Range and send a full response.

        await using var source = await response.Content.ReadAsStreamAsync(token);
        await using var output = new FileStream(part, start > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] buffer = new byte[131072];
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
        long lastUpdate = 0;
        while (true)
        {
            stall.CancelAfter(TimeSpan.FromSeconds(90));
            int read = await source.ReadAsync(buffer, stall.Token);
            if (read == 0) break;
            if (start + read > file.Size) throw new InvalidDataException("下载内容超出模型文件大小。");
            await output.WriteAsync(buffer.AsMemory(0, read), token);
            start += read;
            if (Environment.TickCount64 - lastUpdate >= 125)
            {
                report(start);
                lastUpdate = Environment.TickCount64;
            }
        }
        if (start != file.Size) throw new EndOfStreamException($"{file.Name} 下载中断，可继续下载。");
    }
}
