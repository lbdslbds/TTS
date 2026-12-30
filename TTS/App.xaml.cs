using Microsoft.UI.Xaml;

namespace TTS;

public partial class App : Application
{
    private readonly EventWaitHandle _activation;
    private RegisteredWaitHandle? _listener;
    internal static MainWindow Window { get; private set; } = null!;

    internal App(EventWaitHandle activation)
    {
        _activation = activation;
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Window = new MainWindow();
        var queue = Window.DispatcherQueue;
        _listener = ThreadPool.RegisterWaitForSingleObject(_activation,
            (_, _) => queue.TryEnqueue(Window.NotifyAlreadyRunning), null, Timeout.Infinite, false);
        Window.Closed += (_, _) => _listener?.Unregister(null);
        Window.Activate();
    }
}
