using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Windows.Storage.Pickers;
using TTS.Core;
using TTS.Core.Qwen3;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace TTS;

public sealed partial class MainPage : Page
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(90) };
    private readonly ModelStore _store = new(QwenModel.Info, Path.Combine(AppSettings.Folder,
        "Models", "Qwen3-" + QwenModel.Revision[..12]), Client);
    private readonly ISpeechEngine _engine;
    private CancellationTokenSource? _operation;
    private bool _closed;
    private bool _inSettings;
    private bool _installed;
    private SpeechResult? _result;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private MediaPlayer? _player;
    private MediaSource? _source;
    private IRandomAccessStream? _audioStream;
    private bool _syncing;

    internal ElementTheme Theme { get; private set; } = AppSettings.LoadTheme();
    internal event Action<ElementTheme>? ThemeChanged;

    public MainPage()
    {
        InitializeComponent();
        ThemeOptions.SelectedItem = Theme switch
        {
            ElementTheme.Dark => DarkTheme,
            ElementTheme.Light => LightTheme,
            _ => SystemTheme
        };
        ThemeOptions.SelectionChanged += SelectTheme;
        _engine = new QwenEngine(_store);
        ModelName.Text = _store.Model.Name;
        FolderLabel.Text = $"存储位置  {_store.Folder}";
        SizeLabel.Text = $"下载约 {_store.Model.DownloadBytes / 1e9:F2} GB，建议预留 6 GB 磁盘空间。支持断点续传和 SHA-256 校验。";
        _timer.Tick += (_, _) => SyncPlayer();
        Refresh();
    }

    private void SelectTheme(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeOptions.SelectedItem is not RadioButton selected) return;
        var theme = selected == DarkTheme ? ElementTheme.Dark :
                    selected == LightTheme ? ElementTheme.Light : ElementTheme.Default;
        if (theme == Theme) return;
        Theme = theme;
        ThemeChanged?.Invoke(theme);
        if (!AppSettings.TrySaveTheme(theme))
            Notify("主题已切换，但无法保存。下次启动时可能需要重新选择。", InfoBarSeverity.Warning);
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void Refresh()
    {
        bool busy = _operation != null;
        _installed = _store.Installed;
        bool partial = !_installed && Directory.Exists(_store.Folder) &&
            _store.Model.Files.Any(f => File.Exists(Path.Combine(_store.Folder, f.Name)) ||
                File.Exists(Path.Combine(_store.Folder, f.Name + ".part")));
        Studio.Visibility = Show(!_inSettings);
        Settings.Visibility = Show(_inSettings);
        PlayerBar.Visibility = Show(!_inSettings && _result != null);
        Activity.Visibility = Show(busy);
        SettingsButton.IsEnabled = Back.IsEnabled = Voice.IsEnabled = SpeechLanguage.IsEnabled = !busy;
        Download.IsEnabled = Drivers.IsEnabled = Remove.IsEnabled = !busy;
        Input.IsReadOnly = busy;
        Save.IsEnabled = !busy && _result != null;
        GenerateIcon.Glyph = _installed ? "\uE768" : "\uE896";
        GenerateLabel.Text = _installed ? "生成语音" : "前往设置下载模型";
        AutomationProperties.SetName(GenerateButton, GenerateLabel.Text);
        StudioStatus.Text = !_installed ? partial ? "模型下载未完成" : "未下载模型" : _result == null
            ? "本地合成 · 24 kHz" : $"计算优先级  {_result.Devices}";
        ModelState.Text = _installed ? "已下载" : partial ? "未完成" : "未下载";
        Download.Content = _installed ? "校验并修复" : partial ? "继续下载" : "下载模型";
        Remove.Visibility = Show(_installed || partial);
        UpdateEditor();
    }

    private void UpdateEditor()
    {
        bool empty = string.IsNullOrWhiteSpace(Input.Text);
        Example.IsEnabled = empty && _operation == null;
        GenerateButton.IsEnabled = _operation == null && (!_installed || !empty);
        Counter.Text = $"{Input.Text.Length:N0} / 5,000";
    }

    private void TextChanged(object sender, TextChangedEventArgs e)
    {
        if (GenerateButton != null) UpdateEditor();
    }

    private void FillExample(object sender, RoutedEventArgs e)
    {
        Input.Text = "清晨，窗外传来几声鸟鸣。打开窗，风里带着雨后青草的味道。";
        Input.Focus(FocusState.Programmatic);
        Input.SelectionStart = Input.Text.Length;
    }

    private void OpenSettings(object sender, RoutedEventArgs e)
    {
        _player?.Pause();
        _inSettings = true;
        Notice.IsOpen = false;
        Refresh();
        Back.Focus(FocusState.Programmatic);
    }

    private void CloseSettings(object sender, RoutedEventArgs e)
    {
        _inSettings = false;
        Notice.IsOpen = false;
        Refresh();
        Input.Focus(FocusState.Programmatic);
    }

    private void Notify(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        Notice.Message = message;
        Notice.Severity = severity;
        Notice.IsOpen = true;
    }

    private async Task RunAsync(string start, Func<CancellationToken, Task> work)
    {
        if (_operation != null) return;
        using var cancellation = _operation = new();
        TaskLabel.Text = start;
        Progress.IsIndeterminate = true;
        Cancel.IsEnabled = true;
        Notice.IsOpen = false;
        Refresh();
        try { await work(cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_closed) Notify(_inSettings && !_store.Installed
                ? "操作已取消。已下载的部分会保留。" : "操作已取消。");
        }
        catch (Exception e)
        {
            if (!_closed)
            {
                string message = e is OperationCanceledException ? "连接超时，请检查网络后重试。" : e.Message;
                if (message.Length > 220) message = message[..220] + "…";
                Notify($"操作失败。{message}", InfoBarSeverity.Error);
            }
        }
        finally
        {
            _operation = null;
            if (!_closed) Refresh();
        }
    }

    private void CancelTask(object sender, RoutedEventArgs e)
    {
        _operation?.Cancel();
        Cancel.IsEnabled = false;
        TaskLabel.Text = "正在取消…";
    }

    private async void DownloadModel(object sender, RoutedEventArgs e)
    {
        await RunAsync("准备模型文件…", async token =>
        {
            var status = new Progress<Transfer>(t =>
            {
                if (_operation?.Token != token || token.IsCancellationRequested || _closed) return;
                Progress.IsIndeterminate = false;
                Progress.Value = t.Bytes * 100d / t.Total;
                TaskLabel.Text = $"{(t.Checking ? "校验" : "下载")} {t.File}   ·   {Progress.Value:F1}%";
            });
            await Task.Run(() => _store.InstallAsync(status, token), token);
            await SetupProviders(token, "模型已就绪。");
        });
    }

    private async Task SetupProviders(CancellationToken token, string prefix)
    {
        TaskLabel.Text = "正在检测 Windows ML 加速组件…";
        Progress.IsIndeterminate = true;
        try
        {
            await Task.Run(() => Acceleration.InstallProvidersAsync(token), token);
            if (!_closed) Notify(prefix + "已完成加速组件检测。", InfoBarSeverity.Success);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            if (!_closed) Notify(prefix + "加速组件暂不可用。仍会尝试已有设备和 CPU，可稍后重新检测。", InfoBarSeverity.Warning);
        }
    }

    private async void InstallProviders(object sender, RoutedEventArgs e)
        => await RunAsync("检测硬件…", token => SetupProviders(token, ""));

    private async void DeleteModel(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = Theme, Title = "移除 Qwen3-TTS？",
            Content = "将移除本机的模型和未完成的下载。已保存的 WAV 不受影响。",
            PrimaryButtonText = "移除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await RunAsync("正在移除模型…", token => Task.Run(_store.Remove, token));
    }

    private async void Generate(object sender, RoutedEventArgs e)
    {
        if (!_store.Installed) { OpenSettings(sender, e); return; }
        var request = new SpeechRequest(Input.Text.Trim(), (string)((ComboBoxItem)Voice.SelectedItem).Tag,
            (string)((ComboBoxItem)SpeechLanguage.SelectedItem).Tag);
        _player?.Pause();
        await RunAsync("准备合成…", async token =>
        {
            var status = new Progress<string>(s =>
            {
                if (_operation?.Token == token && !token.IsCancellationRequested && !_closed)
                    TaskLabel.Text = s;
            });
            var result = await _engine.SynthesizeAsync(request, status, token);
            token.ThrowIfCancellationRequested();
            ReleasePlayer();
            _result = result;
            double seconds = (result.Wave.Length - 44) / 48000d;
            _syncing = true;
            Seek.Maximum = seconds;
            Seek.Value = 0;
            _syncing = false;
            PlayIcon.Glyph = "\uE768";
            Duration.Text = $"0:00 / {Clock(seconds)}";
        });
    }

    private static string Clock(double seconds) => $"{(int)seconds / 60}:{(int)seconds % 60:00}";

    private async void TogglePlay(object sender, RoutedEventArgs e)
    {
        if (_result == null) return;
        PlayButton.IsEnabled = false;
        try
        {
            if (_player == null)
            {
                var result = _result;
                using var writer = new DataWriter();
                writer.WriteBytes(result.Wave);
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(writer.DetachBuffer());
                if (_closed || _result != result) return;
                stream.Seek(0);
                _audioStream = stream.CloneStream();
                _source = MediaSource.CreateFromStream(_audioStream, "audio/wav");
                _player = new MediaPlayer();
                _player.MediaEnded += PlaybackEnded;
                _player.MediaFailed += PlaybackFailed;
                _player.Source = _source;
                _player.PlaybackSession.Position = TimeSpan.FromSeconds(Seek.Value);
            }
            if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
                _player.Pause();
            else
            {
                _player.Play();
                _timer.Start();
            }
            SyncPlayer();
        }
        catch (Exception ex)
        {
            ReleasePlayer();
            Notify($"无法试听，仍可保存 WAV。{ex.Message}", InfoBarSeverity.Warning);
        }
        finally { if (!_closed) PlayButton.IsEnabled = true; }
    }

    private void PlaybackEnded(MediaPlayer sender, object args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (sender != _player) return;
        sender.Pause();
        sender.PlaybackSession.Position = TimeSpan.Zero;
        _timer.Stop();
        SyncPlayer();
    });

    private void PlaybackFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (sender != _player) return;
        ReleasePlayer();
        Notify("此设备暂时无法播放音频，仍可保存 WAV。", InfoBarSeverity.Warning);
    });

    private void SyncPlayer()
    {
        if (_player == null) return;
        var session = _player.PlaybackSession;
        PlayIcon.Glyph = session.PlaybackState == MediaPlaybackState.Playing ? "\uE769" : "\uE768";
        _syncing = true;
        Seek.Value = session.Position.TotalSeconds;
        _syncing = false;
        Duration.Text = $"{Clock(Seek.Value)} / {Clock(Seek.Maximum)}";
    }

    private void SeekChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncing || _result == null) return;
        if (_player != null) _player.PlaybackSession.Position = TimeSpan.FromSeconds(e.NewValue);
        Duration.Text = $"{Clock(e.NewValue)} / {Clock(Seek.Maximum)}";
    }

    private async void SaveAudio(object sender, RoutedEventArgs e)
    {
        if (_result == null) return;
        var wave = _result.Wave;
        try
        {
            var picker = new FileSavePicker(App.Window.AppWindow.Id)
            {
                SuggestedFileName = $"语音-{DateTime.Now:yyyyMMdd-HHmmss}",
                DefaultFileExtension = ".wav"
            };
            picker.FileTypeChoices.Add("WAV 音频", new List<string> { ".wav" });
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            await File.WriteAllBytesAsync(file.Path, wave);
            Notify("已保存到 " + file.Path, InfoBarSeverity.Success);
        }
        catch (Exception ex) { Notify("保存失败。" + ex.Message, InfoBarSeverity.Error); }
    }

    private void ReleasePlayer()
    {
        _timer.Stop();
        if (_player != null)
        {
            _player.MediaEnded -= PlaybackEnded;
            _player.MediaFailed -= PlaybackFailed;
            _player.Dispose();
            _player = null;
        }
        _source?.Dispose();
        _source = null;
        _audioStream?.Dispose();
        _audioStream = null;
    }

    internal void Shutdown()
    {
        _closed = true;
        _operation?.Cancel();
        ReleasePlayer();
    }
}
