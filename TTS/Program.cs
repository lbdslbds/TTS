using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace TTS;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // Creation and election are atomic, including simultaneous launches from two folders.
        // An early second click stays signaled until the first window has registered its wait.
        using var activation = new EventWaitHandle(false, EventResetMode.AutoReset,
            @"Local\lbdslbds.TTS.Activate.9481E3F9", out bool primary);
        if (!primary)
        {
            activation.Set();
            return;
        }

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            var queue = DispatcherQueue.GetForCurrentThread();
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(queue));
            new App(activation);
        });
    }
}
