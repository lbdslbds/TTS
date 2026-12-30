using Microsoft.ML.OnnxRuntime;
using Microsoft.Windows.AI.MachineLearning;

namespace TTS.Core;

public static class Acceleration
{
    // Download drivers' certified user-mode providers only on an explicit Settings action.
    public static async Task InstallProvidersAsync(CancellationToken token)
    {
        await ExecutionProviderCatalog.GetDefault().EnsureAndRegisterCertifiedAsync().AsTask(token);
    }

    internal static async Task<Backend[]> DiscoverAsync(CancellationToken token)
    {
        try
        {
            await ExecutionProviderCatalog.GetDefault().RegisterCertifiedAsync().AsTask(token);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            System.Diagnostics.Trace.WriteLine(e.Message);
        }
        token.ThrowIfCancellationRequested();
        try
        {
            var devices = OrtEnv.Instance().GetEpDevices();
            return Plan(devices.Where(d => d.HardwareDevice.Type == OrtHardwareDeviceType.NPU).ToArray(),
                devices.Where(d => d.HardwareDevice.Type == OrtHardwareDeviceType.GPU).ToArray());
        }
        catch (OnnxRuntimeException)
        {
            return Plan([], []);
        }
    }

    internal static Backend[] Plan(OrtEpDevice[] npus, OrtEpDevice[] gpus)
    {
        List<Backend> plans = [];
        // ORT assigns supported operators in registration order. Include GPU in the
        // first pass so unsupported NPU subgraphs can use it before the default CPU.
        foreach (var npu in npus)
        {
            var gpu = gpus.FirstOrDefault(d => d.EpName != npu.EpName);
            bool useDml = gpu == null && npu.EpName != "DmlExecutionProvider";
            plans.Add(new(npu, gpu, useDml));
            if (gpu != null || useDml) plans.Add(new(npu, null, false));
        }
        foreach (var gpu in gpus) plans.Add(new(null, gpu, false));
        // DirectML is bundled with Windows ML even on drivers without a plug-in EP.
        plans.Add(new(null, null, true));
        plans.Add(Backend.Cpu);
        return [.. plans];
    }
}

internal record Backend(OrtEpDevice? Npu, OrtEpDevice? Gpu, bool DirectML)
{
    public static Backend Cpu { get; } = new(null, null, false);
    public string Label => string.Join(" → ", new[]
    {
        Npu == null ? null : "NPU",
        Gpu != null || DirectML ? "GPU" : null,
        "CPU"
    }.OfType<string>());

    public InferenceSession Open(string path)
    {
        using SessionOptions options = new()
        {
            EnableMemoryPattern = false,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 8),
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        foreach (var device in new[] { Npu, Gpu }.OfType<OrtEpDevice>())
            options.AppendExecutionProvider(OrtEnv.Instance(), new[] { device }, new Dictionary<string, string>());
        if (DirectML) options.AppendExecutionProvider_DML(0);
        return new InferenceSession(path, options);
    }
}

/// <summary>Each graph may need a different execution provider. Retry its current
/// step on failure, keeping the other three graphs and their caches intact.</summary>
internal sealed partial class Graph(string path, Backend[] plans, IProgress<string> progress) : IDisposable
{
    private InferenceSession? _session;
    private int _current;
    public string Priority => plans[_current].Label;

    public IDisposableReadOnlyCollection<OrtValue> Run(Dictionary<string, OrtValue> inputs,
        string[]? outputs, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (_session == null)
                {
                    progress.Report($"加载 {Path.GetFileNameWithoutExtension(path)} · {Priority}");
                    _session = plans[_current].Open(path);
                }
                using RunOptions run = new();
                using var registration = token.Register(() => run.Terminate = true);
                return _session.Run(run, inputs, outputs ?? _session.OutputNames);
            }
            catch (Exception error) when (error is OnnxRuntimeException or NotSupportedException or
                EntryPointNotFoundException or ArgumentException or InvalidOperationException)
            {
                token.ThrowIfCancellationRequested();
                if (_current == plans.Length - 1) throw;
                _session?.Dispose();
                _session = null;
                _current++;
                progress.Report($"当前设备不支持该计算，改用 {Priority}");
            }
        }
    }

    public void Dispose() => _session?.Dispose();
}
