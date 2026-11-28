using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using Microsoft.Win32;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace TvPlayer;

public partial class MainWindow : Window
{
    private static readonly string[] VideoExtensions = [".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".ts", ".m2ts", ".webm", ".mpg", ".mpeg", ".flv"];

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly LibVLC _vlc;
    private readonly MediaPlayer _mp;
    private readonly ObservableCollection<DeviceItem> _devices = [];
    private readonly DispatcherTimer _uiTimer, _hideTimer, _toastTimer, _castSeekTimer, _tvVolumeTimer;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "TvPlayer", "local-" + Environment.ProcessId);

    // filme atual (só mexidos na thread da UI)
    private string? _path;
    private MediaInfo? _media;
    private List<SubtitleOption> _subOptions = [];
    private SubtitleOption _sub = SubtitleOption.Off;
    private AudioTrack? _audio;
    private int _openGen;
    private bool _tracksApplied;
    private long _lengthMs;
    private bool _ended;

    // transmissão
    private readonly SemaphoreSlim _castLock = new(1, 1);
    private CancellationTokenSource? _castCts;
    private TvSession? _tv;
    private DeviceItem? _castItem;
    private TvStatus? _tvStatus;
    private DateTime _tvStatusAt;
    private TimeSpan? _castTarget;     // posição pedida (avançar/recuar), enquanto a TV ainda não chegou lá
    private DateTime _castTargetAt;
    private int? _tvVolume;
    private bool _searching;

    // interface
    private bool _dragging, _showRemaining, _fullscreen, _closing, _closeReady, _suppressVolume;
    private Rect _restoreBounds;
    private WindowState _restoreState;
    private Point _lastMouse;
    private DateTime _lastResumeSave;

    public MainWindow(string? startFile)
    {
        InitializeComponent();
        Directory.CreateDirectory(_tempDir);

        _vlc = new LibVLC(["--no-sub-autodetect-file", "--no-video-title-show", "--no-osd",
            // DXVA2: com o D3D11VA, o HEVC 10-bit saía com as cores invertidas nesta máquina (RTX 4060)
            .. (Environment.GetEnvironmentVariable("TVPLAYER_VLC") ?? "--avcodec-hw=dxva2").Split(' ', StringSplitOptions.RemoveEmptyEntries)]);
        _mp = new MediaPlayer(_vlc) { EnableHardwareDecoding = true, EnableMouseInput = false, EnableKeyInput = false };
        Video.MediaPlayer = _mp;
        // Eventos do VLC chegam em threads do VLC: nunca chamar o VLC lá dentro — passa para a UI.
        _mp.Playing += (_, _) => Ui(OnVlcPlaying);
        _mp.Paused += (_, _) => Ui(UpdatePlayButton);
        _mp.Stopped += (_, _) => Ui(UpdatePlayButton);
        _mp.EndReached += (_, _) => Ui(OnVlcEnded);
        _mp.EncounteredError += (_, _) => Ui(() => ShowToast("Não foi possível reproduzir este ficheiro no PC."));
        _mp.LengthChanged += (_, e) => { Interlocked.Exchange(ref _lengthMs, e.Length); };

        // (os menus vivem dentro da janela do vídeo: ligação feita aqui, por código)
        SubsPopup.PlacementTarget = SubsButton;
        AudioPopup.PlacementTarget = AudioButton;
        AspectPopup.PlacementTarget = AspectButton;
        BuildAspectSegments();
        // Preencher / Esticar dependem do tamanho da janela do vídeo
        Video.SizeChanged += (_, _) => { if (_aspect is AspectMode.Fill or AspectMode.Stretch) ApplyLocalAspect(); };
        DeviceList.ItemsSource = _devices;
        _devices.CollectionChanged += (_, _) => DevicesEmpty.Visibility = _devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) => OnUiTick(), Dispatcher);
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _hideTimer.Tick += (_, _) => { _hideTimer.Stop(); AutoHideControls(); };
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };
        _castSeekTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        _castSeekTimer.Tick += async (_, _) => { _castSeekTimer.Stop(); if (_castTarget is TimeSpan t) await RestartCastAsync(t); };
        _tvVolumeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _tvVolumeTimer.Tick += async (_, _) => { _tvVolumeTimer.Stop(); await PushTvVolumeAsync(); };

        _suppressVolume = true;
        VolumeSlider.Value = _settings.Volume;
        _suppressVolume = false;
        _mp.Volume = _settings.Volume;
        VolumeText.Text = _settings.Volume.ToString();
        (_settings.CastMode == VideoMode.Compatible ? ModeCompatible : ModeOriginal).IsChecked = true;
        BurnToggle.IsChecked = _settings.BurnSubtitles;
        UpdateModeHint();
        BuildRecentList();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int dark = 1, round = 2;
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, 4);
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, 4);
        };
        StateChanged += (_, _) => OnWindowStateChanged();
        Loaded += async (_, _) =>
        {
            _uiTimer.Start();
            if (startFile != null && File.Exists(startFile)) await OpenAsync(startFile);
            await SearchAsync(); // as TVs ficam prontas para quando abrir o painel
        };
        Closing += OnClosing;
    }

    private void Ui(Action a) => Dispatcher.BeginInvoke(a);

    // =====================================================================
    // Abrir filme
    // =====================================================================

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Abrir filme",
            Filter = "Vídeos|" + string.Join(";", VideoExtensions.Select(x => "*" + x)) + "|Todos os ficheiros|*.*",
            InitialDirectory = _settings.LastFolder != null && Directory.Exists(_settings.LastFolder) ? _settings.LastFolder : null,
        };
        if (dlg.ShowDialog(this) == true) await OpenAsync(dlg.FileName);
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
        e.Handled = true;
        var srt = files.FirstOrDefault(f => f.EndsWith(".srt", StringComparison.OrdinalIgnoreCase));
        var video = files.FirstOrDefault(f => VideoExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()));
        if (video != null) await OpenAsync(video);
        if (srt != null) AddExternalSubtitle(srt);
    }

    private async Task OpenAsync(string path)
    {
        int gen = ++_openGen;
        SaveResume();

        _path = path;
        _media = null;
        _subOptions = [];
        _sub = SubtitleOption.Off;
        _audio = null;
        _aspect = AspectMode.Original; // cada filme começa no seu rácio
        ApplyLocalAspect();
        SyncAspectSegments();
        AspectButton.Foreground = (Brush)FindResource("TextBrush");
        _settings.LastFolder = Path.GetDirectoryName(path);
        _settings.Recent.RemoveAll(r => r.Equals(path, StringComparison.OrdinalIgnoreCase));
        _settings.Recent.Insert(0, path);
        if (_settings.Recent.Count > 6) _settings.Recent.RemoveRange(6, _settings.Recent.Count - 6);
        _settings.Save();

        var name = Path.GetFileNameWithoutExtension(path);
        WindowFileText.Text = name;
        TitleText.Text = CleanTitle(name);
        SubTitleText.Text = "A analisar…";
        EmptyState.Visibility = Visibility.Collapsed;
        ControlBar.Visibility = Visibility.Visible;
        ShowControls();

        MediaInfo info;
        List<SubtitleOption> external;
        try
        {
            info = await MediaProbe.ProbeAsync(path, CancellationToken.None);
            external = await Task.Run(() => SubtitleFinder.Find(path));
        }
        catch (Exception ex)
        {
            if (gen == _openGen) ShowToast("Não foi possível ler o ficheiro: " + ex.Message);
            return;
        }
        if (gen != _openGen) return; // entretanto abriu-se outro

        _media = info;
        _subOptions = external.Concat(info.Subtitles.Select(SubtitleFinder.FromEmbedded)).ToList();
        _sub = ChooseDefaultSubtitle();
        _audio = ChooseDefaultAudio();
        UpdateTrackInfo();

        var start = TimeSpan.Zero;
        if (_settings.Resume.TryGetValue(path, out var secs) && secs > 30 && secs < info.Duration.TotalSeconds - 60)
        {
            start = TimeSpan.FromSeconds(secs);
            ShowToast($"A continuar em {Fmt(start)}  ·  ⌂ (Home) volta ao início");
        }
        int matched = external.Count(o => o.IsMatch);
        if (matched > 0 && start == TimeSpan.Zero)
            ShowToast(matched == 1 ? $"Legendas encontradas: {external[0].Title}" : $"{matched} legendas encontradas — escolhe em  ⧉ Legendas");

        StartLocal(start, play: _tv == null);
        if (_tv != null) await RestartCastAsync(start); // já a transmitir: o filme novo vai logo para a TV
    }

    private static string CleanTitle(string name)
    {
        var s = name.Replace('.', ' ').Replace('_', ' ');
        var m = System.Text.RegularExpressions.Regex.Match(s, @"^(.*?\b(19|20)\d{2}\b|.*?\bS\d{2}E\d{2}\b)");
        return (m.Success ? m.Value : s).Replace("(", "").Trim();
    }

    private void StartLocal(TimeSpan start, bool play)
    {
        if (_path == null) return;
        _tracksApplied = false;
        _ended = false;
        Interlocked.Exchange(ref _lengthMs, 0);
        var media = new Media(_vlc, new Uri(_path));
        if (start > TimeSpan.Zero) media.AddOption($":start-time={start.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        if (!play) media.AddOption(":start-paused");
        _mp.Play(media);
        media.Dispose(); // o player mantém a sua referência
    }

    private void OnVlcPlaying()
    {
        if (!_tracksApplied)
        {
            _tracksApplied = true;
            ApplyLocalAudio();
            ApplyLocalSubtitle();
        }
        if (_tv != null && _mp.IsPlaying) _mp.SetPause(true); // a transmitir: o PC fica em pausa
        UpdatePlayButton();
    }

    private void OnVlcEnded()
    {
        _ended = true;
        if (_path != null) _settings.Resume.Remove(_path);
        UpdatePlayButton();
        ShowControls();
    }

    // =====================================================================
    // Legendas e áudio
    // =====================================================================

    private SubtitleOption ChooseDefaultSubtitle()
    {
        var pref = _settings.SubtitleLanguage;
        if (pref == null) return SubtitleOption.Off;
        static string Base(string? l) => l == null ? "" : Languages.Normalize(l)[..Math.Min(2, Languages.Normalize(l).Length)];
        // pontuação: língua igual (10/20) + .srt externo do filme (15) — os .srt ao lado do filme ganham às faixas embutidas
        return _subOptions
            .Where(o => o.IsMatch && o.Language != null && (o.Source == SubtitleSource.External || !o.Embedded!.Forced))
            .Select(o => (o, score:
                (Languages.Normalize(o.Language!) == Languages.Normalize(pref) ? 20 : Base(o.Language) == Base(pref) ? 10 : 0)
                + (o.Source == SubtitleSource.External ? 15 : 0)))
            .Where(x => x.score >= 10 + (x.o.Source == SubtitleSource.External ? 15 : 0))
            .OrderByDescending(x => x.score)
            .Select(x => x.o)
            .FirstOrDefault() ?? SubtitleOption.Off;
    }
    private AudioTrack? ChooseDefaultAudio()
    {
        var a = _media?.Audio;
        if (a == null || a.Count == 0) return null;
        var pref = _settings.AudioLanguage;
        return (pref != null ? a.FirstOrDefault(t => t.Language != null && Languages.Normalize(t.Language).StartsWith(Languages.Normalize(pref))) : null)
               ?? a.FirstOrDefault(t => t.IsDefault) ?? a[0];
    }

    private void ApplyLocalSubtitle()
    {
        try
        {
            switch (_sub.Source)
            {
                case SubtitleSource.None:
                    _mp.SetSpu(-1);
                    break;
                case SubtitleSource.External:
                    // cópia em UTF-8 (resolve acentos de .srt em Windows-1252 e as faixas separadas de .srt com várias línguas)
                    if (_sub.Utf8Path == null || !File.Exists(_sub.Utf8Path))
                    {
                        _sub.Utf8Path = Path.Combine(_tempDir, $"sub{Guid.NewGuid():N}.srt");
                        File.WriteAllText(_sub.Utf8Path, SrtParser.Write(_sub.Cues!), new UTF8Encoding(true));
                    }
                    _mp.AddSlave(MediaSlaveType.Subtitle, new Uri(_sub.Utf8Path).AbsoluteUri, true);
                    break;
                case SubtitleSource.Embedded:
                    var spus = _mp.SpuDescription.Where(d => d.Id != -1).ToList();
                    if (_sub.Embedded!.Order < spus.Count) _mp.SetSpu(spus[_sub.Embedded.Order].Id);
                    break;
            }
        }
        catch (Exception ex) { Log.Write("legendas locais: " + ex.Message); }
    }

    private void ApplyLocalAudio()
    {
        if (_audio == null) return;
        var tracks = _mp.AudioTrackDescription.Where(d => d.Id != -1).ToList();
        if (_audio.Order < tracks.Count) _mp.SetAudioTrack(tracks[_audio.Order].Id);
    }

    private void UpdateTrackInfo()
    {
        if (_media == null) return;
        var parts = new List<string> { _media.VideoSummary };
        if (_audio != null) parts.Add("Áudio: " + (Languages.Name(_audio.Language) is { Length: > 0 } n ? n : _audio.Codec.ToUpperInvariant()));
        parts.Add(_sub.Source == SubtitleSource.None ? "Sem legendas" : "Legendas: " + _sub.Title);
        SubTitleText.Text = string.Join("   ·   ", parts);
        SubsButton.Foreground = _sub.Source == SubtitleSource.None ? (Brush)FindResource("TextBrush") : new SolidColorBrush(Color.FromRgb(0x00, 0xC2, 0xFF));
        UpdateCastInfo();
    }

    private void Subs_Click(object sender, RoutedEventArgs e)
    {
        BuildSubsMenu();
        SubsPopup.IsOpen = true;
    }

    private void BuildSubsMenu()
    {
        SubsList.Children.Clear();
        SubsList.Children.Add(MenuOption(SubtitleOption.Off.Title, null, _sub == SubtitleOption.Off, () => SelectSubtitle(SubtitleOption.Off)));

        void Group(string title, IEnumerable<SubtitleOption> items)
        {
            var list = items.ToList();
            if (list.Count == 0) return;
            SubsList.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("Label"), Margin = new Thickness(12, 14, 0, 6), FontSize = 11 });
            foreach (var o in list)
                SubsList.Children.Add(MenuOption(o.Title, o.Detail, o == _sub, () => SelectSubtitle(o)));
        }
        Group("ENCONTRADAS PARA ESTE FILME", _subOptions.Where(o => o.Source == SubtitleSource.External && o.IsMatch));
        Group("DENTRO DO FICHEIRO", _subOptions.Where(o => o.Source == SubtitleSource.Embedded));
        Group("OUTROS .SRT NA PASTA", _subOptions.Where(o => o.Source == SubtitleSource.External && !o.IsMatch));
    }

    private RadioButton MenuOption(string title, string? detail, bool selected, Action onSelect)
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        if (!string.IsNullOrEmpty(detail))
            sp.Children.Add(new TextBlock
            {
                Text = detail, FontSize = 11.5, Foreground = (Brush)FindResource("MutedBrush"), TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0), LineHeight = 16,
            });
        var rb = new RadioButton { Style = (Style)FindResource("MenuOption"), Content = sp, IsChecked = selected, Margin = new Thickness(0, 0, 0, 2) };
        rb.Click += (_, _) => { SubsPopup.IsOpen = false; AudioPopup.IsOpen = false; AspectPopup.IsOpen = false; onSelect(); };
        return rb;
    }

    private void SelectSubtitle(SubtitleOption o)
    {
        if (o == _sub) return;
        _sub = o;
        _settings.SubtitleLanguage = o.Source == SubtitleSource.None ? null : o.Language ?? _settings.SubtitleLanguage;
        ApplyLocalSubtitle();
        UpdateTrackInfo();
        if (o.Source == SubtitleSource.Embedded && !o.CanCast && _tv != null)
            ShowToast("Estas legendas são imagens (PGS/VobSub): aparecem no PC, mas não na TV.");
        if (_tv != null) RestartCastAtCurrent();
    }

    private void LoadSrt_Click(object sender, RoutedEventArgs e)
    {
        SubsPopup.IsOpen = false;
        var dlg = new OpenFileDialog
        {
            Title = "Carregar legendas",
            Filter = "Legendas (*.srt)|*.srt",
            InitialDirectory = _path != null ? Path.GetDirectoryName(_path) : _settings.LastFolder,
        };
        if (dlg.ShowDialog(this) == true) AddExternalSubtitle(dlg.FileName);
    }

    private void AddExternalSubtitle(string file)
    {
        if (_path == null) { ShowToast("Abre primeiro um filme."); return; }
        var opts = SubtitleFinder.Analyze(file);
        if (opts.Count == 0) { ShowToast("Este ficheiro .srt não tem legendas válidas."); return; }
        _subOptions.RemoveAll(o => o.FilePath != null && o.FilePath.Equals(file, StringComparison.OrdinalIgnoreCase));
        _subOptions.InsertRange(0, opts);
        SelectSubtitle(opts[0]);
        ShowToast(opts.Count > 1
            ? $"{opts.Count} línguas neste ficheiro: {string.Join(", ", opts.Select(o => o.Title))} — muda em Legendas"
            : $"Legendas: {opts[0].Title}");
    }

    // ---------- rácio ----------

    private AspectMode _aspect = AspectMode.Original;

    private void Aspect_Click(object sender, RoutedEventArgs e)
    {
        AspectList.Children.Clear();
        foreach (var a in Aspects.All)
            AspectList.Children.Add(MenuOption(Aspects.Title(a), Aspects.Detail(a), a == _aspect, () => SelectAspect(a)));
        AspectPopup.IsOpen = true;
    }

    private void CycleAspect()
    {
        int i = Array.IndexOf(Aspects.All, _aspect);
        SelectAspect(Aspects.All[(i + 1) % Aspects.All.Length]);
        ShowToast("Rácio: " + Aspects.Title(_aspect));
    }

    private void SelectAspect(AspectMode a)
    {
        if (a == _aspect) return;
        var before = _aspect;
        _aspect = a;
        ApplyLocalAspect();
        SyncAspectSegments();
        AspectButton.Foreground = a == AspectMode.Original
            ? (Brush)FindResource("TextBrush")
            : new SolidColorBrush(Color.FromRgb(0x00, 0xC2, 0xFF));
        if (_tv != null)
        {
            // Na TV o rácio só se consegue convertendo a imagem (modo Compatível); voltar a Original repõe o modo escolhido.
            if (a != AspectMode.Original && before == AspectMode.Original && ModeCompatible.IsChecked != true)
                ShowToast($"Rácio {Aspects.Title(a)}: na TV a imagem passa a ser convertida (modo Compatível).");
            RestartCastAtCurrent();
        }
        UpdateCastInfo();
    }

    // Os mesmos rácios no painel "Transmitir" (botões segmentados), sempre em sintonia com o menu do leitor.
    private bool _syncingAspect;

    private void BuildAspectSegments()
    {
        foreach (var a in Aspects.All)
        {
            var rb = new RadioButton
            {
                Style = (Style)FindResource("Segment"), GroupName = "AspectPanel", Tag = a,
                Content = Aspects.Title(a), ToolTip = Aspects.Detail(a), IsChecked = a == _aspect,
            };
            rb.Checked += (_, _) => { if (!_syncingAspect) SelectAspect(a); };
            AspectSegments.Children.Add(rb);
        }
    }

    private void SyncAspectSegments()
    {
        _syncingAspect = true;
        foreach (var rb in AspectSegments.Children.OfType<RadioButton>())
            rb.IsChecked = (AspectMode)rb.Tag == _aspect;
        _syncingAspect = false;
    }

    private void ApplyLocalAspect()
    {
        try
        {
            var (ar, crop) = Aspects.ForVlc(_aspect, Video.ActualWidth, Video.ActualHeight);
            _mp.CropGeometry = crop;
            _mp.AspectRatio = ar;
        }
        catch (Exception ex) { Log.Write("rácio local: " + ex.Message); }
    }

    private void Audio_Click(object sender, RoutedEventArgs e)
    {
        AudioList.Children.Clear();
        if (_media == null || _media.Audio.Count == 0)
            AudioList.Children.Add(new TextBlock { Text = "Sem faixas de áudio", Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(12, 4, 0, 8) });
        else
            foreach (var a in _media.Audio)
            {
                var name = Languages.Name(a.Language);
                var title = string.IsNullOrEmpty(name) ? $"Faixa {a.Order + 1}" : name;
                var detail = string.Join(" · ", new[] { a.Title, a.Codec.ToUpperInvariant(), a.Channels }.Where(s => !string.IsNullOrWhiteSpace(s)));
                AudioList.Children.Add(MenuOption(title, detail, a == _audio, () => SelectAudio(a)));
            }
        AudioPopup.IsOpen = true;
    }

    private void SelectAudio(AudioTrack a)
    {
        if (a == _audio) return;
        _audio = a;
        _settings.AudioLanguage = a.Language;
        ApplyLocalAudio();
        UpdateTrackInfo();
        if (_tv != null) RestartCastAtCurrent();
    }

    // =====================================================================
    // Controlos
    // =====================================================================

    private TimeSpan Duration =>
        _media?.Duration is { TotalSeconds: > 0 } d ? d : TimeSpan.FromMilliseconds(Math.Max(0, Interlocked.Read(ref _lengthMs)));

    /// <summary>Posição atual: da TV (estimada entre consultas) ou do PC.</summary>
    private TimeSpan CurrentPosition
    {
        get
        {
            if (_tv != null)
            {
                if (_castTarget is TimeSpan t) return t;
                if (_tvStatus is { } s)
                {
                    var p = s.Position;
                    if (s.State == "PLAYING" && s.PositionKnown) p += DateTime.UtcNow - _tvStatusAt;
                    return p;
                }
                return TimeSpan.Zero;
            }
            if (_ended) return Duration;
            long ms = _mp.Time;
            return ms > 0 ? TimeSpan.FromMilliseconds(ms) : TimeSpan.Zero;
        }
    }

    private bool IsPlaying => _tv != null ? _tvStatus?.State is "PLAYING" or "TRANSITIONING" && !_tv.IsPaused : _mp.IsPlaying;

    private async void PlayPause_Click(object sender, RoutedEventArgs e) => await TogglePlayAsync();

    private async Task TogglePlayAsync()
    {
        if (_path == null) { Open_Click(this, new RoutedEventArgs()); return; }
        if (_tv != null)
        {
            var tv = _tv;
            try
            {
                if (_tvStatus?.State is "STOPPED" or "NO_MEDIA_PRESENT") { await RestartCastAsync(CurrentPosition); return; }
                if (tv.IsPaused) { await tv.ResumeAsync(CancellationToken.None); Flash(""); }
                else { await tv.PauseAsync(CancellationToken.None); Flash(""); }
            }
            catch (Exception ex) { ShowToast("A TV não respondeu: " + ex.Message); }
            UpdatePlayButton();
            return;
        }
        if (_ended || _mp.State is VLCState.Stopped or VLCState.Ended or VLCState.NothingSpecial)
        {
            StartLocal(_ended ? TimeSpan.Zero : CurrentPosition, play: true);
            Flash("");
            return;
        }
        bool willPause = _mp.IsPlaying;
        _mp.SetPause(willPause);
        Flash(willPause ? "" : "");
        if (willPause) ShowControls();
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_tv != null) { _ = StopCastAsync(resumeLocal: false); return; }
        if (_path == null) return;
        SaveResume();
        StartLocal(TimeSpan.Zero, play: false);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => SeekRelative(-10);
    private void Forward_Click(object sender, RoutedEventArgs e) => SeekRelative(10);

    private void SeekRelative(double seconds)
    {
        if (_path == null) return;
        var t = CurrentPosition + TimeSpan.FromSeconds(seconds);
        SeekTo(t);
        Flash(seconds < 0 ? "" : "");
    }

    private void SeekTo(TimeSpan t)
    {
        if (_path == null) return;
        var d = Duration;
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (d > TimeSpan.Zero && t > d - TimeSpan.FromSeconds(2)) t = d - TimeSpan.FromSeconds(2);

        if (_tv != null)
        {
            // TV: junta cliques seguidos (→ → →) num só pedido
            _castTarget = t;
            _castTargetAt = DateTime.UtcNow;
            _castSeekTimer.Stop();
            _castSeekTimer.Start();
            UpdateTimeline();
            return;
        }
        if (_ended || _mp.State is VLCState.Ended or VLCState.Stopped or VLCState.NothingSpecial) { StartLocal(t, play: true); return; }
        _mp.Time = (long)t.TotalMilliseconds;
        UpdateTimeline();
    }

    // A linha temporal é tratada à mão (clicar/arrastar): o comportamento do Slider (IsMoveToPoint + Thumb)
    // não é fiável dentro da janela do vídeo do VLC.
    private double TimelineValueAt(MouseEventArgs e)
    {
        const double half = 7; // metade do "thumb": o valor 0 / máximo fica no seu centro
        double w = Math.Max(1, Timeline.ActualWidth - half * 2);
        double ratio = Math.Clamp((e.GetPosition(Timeline).X - half) / w, 0, 1);
        return Timeline.Minimum + ratio * (Timeline.Maximum - Timeline.Minimum);
    }

    // Nota: dentro da janela do vídeo (VideoView) o WPF não gera os eventos "LeftButton" — usa-se o genérico.
    private void Timeline_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        e.Handled = true; // não deixa o Slider/Thumb fazer a sua própria lógica
        if (_path == null || Duration <= TimeSpan.Zero) return;
        _dragging = true;
        Timeline.CaptureMouse();
        Timeline.Value = TimelineValueAt(e);
    }

    private void Timeline_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        e.Handled = true;
        if (!_dragging)
        {
            // A janela do vídeo (VideoView) por vezes "come" o botão-premido quando não está ativa:
            // nesse caso chega só o largar — trata-o como um clique simples.
            if (_path == null || Duration <= TimeSpan.Zero) return;
            Timeline.Value = TimelineValueAt(e);
            SeekTo(TimeSpan.FromSeconds(Timeline.Value));
            return;
        }
        Timeline.Value = TimelineValueAt(e);
        FinishTimelineDrag();
    }

    private void Timeline_LostMouseCapture(object sender, MouseEventArgs e) => FinishTimelineDrag();

    private void FinishTimelineDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        if (Timeline.IsMouseCaptured) Timeline.ReleaseMouseCapture();
        SeekTo(TimeSpan.FromSeconds(Timeline.Value));
    }

    private void Timeline_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_dragging) TimeText.Text = Fmt(TimeSpan.FromSeconds(e.NewValue));
    }

    private void Timeline_MouseMove(object sender, MouseEventArgs e)
    {
        var d = Duration;
        if (d <= TimeSpan.Zero || Timeline.ActualWidth <= 0) return;
        if (_dragging) Timeline.Value = TimelineValueAt(e);
        double x = Math.Clamp(e.GetPosition(Timeline).X, 0, Timeline.ActualWidth);
        HoverText.Text = Fmt(TimeSpan.FromSeconds(d.TotalSeconds * x / Timeline.ActualWidth));
        HoverBubble.Visibility = Visibility.Visible;
        HoverBubble.UpdateLayout();
        Canvas.SetLeft(HoverBubble, x - HoverBubble.ActualWidth / 2);
    }

    private void Timeline_MouseLeave(object sender, MouseEventArgs e) => HoverBubble.Visibility = Visibility.Collapsed;

    private void Duration_Click(object sender, MouseButtonEventArgs e) { _showRemaining = !_showRemaining; UpdateTimeline(); }

    private void Volume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressVolume || _mp == null) return;
        int v = (int)Math.Round(e.NewValue);
        VolumeText.Text = v.ToString();
        if (_tv != null)
        {
            _tvVolume = v;
            _tvVolumeTimer.Stop();
            _tvVolumeTimer.Start();
        }
        else
        {
            _mp.Volume = v;
            if (_mp.Mute && v > 0) _mp.Mute = false;
            _settings.Volume = v;
        }
        UpdateMuteIcon(v);
    }

    private int _volumeBeforeMute = 50;
    private void Mute_Click(object sender, RoutedEventArgs e) => ToggleMute();

    private void ToggleMute()
    {
        if (VolumeSlider.Value > 0) { _volumeBeforeMute = (int)VolumeSlider.Value; VolumeSlider.Value = 0; }
        else VolumeSlider.Value = Math.Max(5, _volumeBeforeMute);
    }

    private void UpdateMuteIcon(int v) => MuteButton.Content = v == 0 ? "" : v < 35 ? "" : v < 70 ? "" : "";

    private void ChangeVolume(int delta)
    {
        VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + delta, 0, 100);
        ShowToast($"Volume {(int)VolumeSlider.Value}{(_tv != null ? " (TV)" : "")}");
    }

    // =====================================================================
    // Ciclo da UI
    // =====================================================================

    private void OnUiTick()
    {
        UpdateTimeline();

        // impede o PC de suspender / desligar o ecrã enquanto há filme a correr
        bool active = _tv != null || _mp.IsPlaying;
        Native.SetThreadExecutionState(active
            ? Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED | (_tv == null ? Native.ES_DISPLAY_REQUIRED : 0)
            : Native.ES_CONTINUOUS);

        if (DateTime.UtcNow - _lastResumeSave > TimeSpan.FromSeconds(15)) SaveResume();
    }

    private void UpdateTimeline()
    {
        var d = Duration;
        var p = CurrentPosition;
        if (d > TimeSpan.Zero && Math.Abs(Timeline.Maximum - d.TotalSeconds) > 0.5) Timeline.Maximum = d.TotalSeconds;
        if (!_dragging)
        {
            Timeline.Value = Math.Min(p.TotalSeconds, Timeline.Maximum);
            TimeText.Text = Fmt(p);
        }
        DurationText.Text = _showRemaining ? "−" + Fmt(d - p < TimeSpan.Zero ? TimeSpan.Zero : d - p) : Fmt(d);
        UpdatePlayButton();
    }

    private void UpdatePlayButton()
    {
        var icon = IsPlaying ? "" : "";
        if (!Equals(PlayButton.Content, icon)) PlayButton.Content = icon;
    }

    private static string Fmt(TimeSpan t) => $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";

    private void SaveResume()
    {
        _lastResumeSave = DateTime.UtcNow;
        if (_path == null || _media == null) return;
        var p = CurrentPosition;
        if (p.TotalSeconds > 60 && p < _media.Duration - TimeSpan.FromMinutes(2)) _settings.Resume[_path] = p.TotalSeconds;
        else if (_ended || p >= _media.Duration - TimeSpan.FromMinutes(2)) _settings.Resume.Remove(_path);
        _settings.Save();
    }

    // ---------- esconder controlos ----------

    private void Overlay_MouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(Overlay);
        if ((pos - _lastMouse).Length < 2) return; // o WPF manda MouseMove também quando o layout muda
        _lastMouse = pos;
        ShowControls();
    }

    private void ShowControls()
    {
        if (_path != null) ControlBar.Visibility = Visibility.Visible;
        Overlay.Cursor = null;
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void AutoHideControls()
    {
        if (_tv != null || !_mp.IsPlaying || SubsPopup.IsOpen || AudioPopup.IsOpen || AspectPopup.IsOpen || ControlBar.IsMouseOver || _dragging)
        {
            _hideTimer.Start();
            return;
        }
        ControlBar.Visibility = Visibility.Collapsed;
        HoverBubble.Visibility = Visibility.Collapsed;
        Overlay.Cursor = Cursors.None;
    }

    private async void Overlay_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource != Overlay || _path == null) return;
        Overlay.Focus();
        if (e.ClickCount == 2) { ToggleFullscreen(); if (_tv == null) await TogglePlayAsync(); } // o 1.º clique já alternou
        else if (_tv == null) await TogglePlayAsync();
    }

    private void Flash(string icon)
    {
        FlashText.Text = icon;
        var a = new DoubleAnimationUsingKeyFrames();
        a.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(60))));
        a.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(350))));
        a.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(650))));
        FlashBadge.BeginAnimation(OpacityProperty, a);
    }

    private void ShowToast(string text)
    {
        ToastText.Text = text;
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ---------- teclado ----------

    private async void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || Keyboard.FocusedElement is TextBox) return;
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control), shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        switch (e.Key)
        {
            case Key.Space or Key.K or Key.MediaPlayPause: await TogglePlayAsync(); break;
            case Key.Left or Key.J: SeekRelative(shift ? -60 : -10); break;
            case Key.Right or Key.L: SeekRelative(shift ? 60 : 10); break;
            case Key.Home: SeekTo(TimeSpan.Zero); break;
            case Key.Up: ChangeVolume(5); break;
            case Key.Down: ChangeVolume(-5); break;
            case Key.M: ToggleMute(); break;
            case Key.F or Key.F11: ToggleFullscreen(); break;
            case Key.Escape when SubsPopup.IsOpen || AudioPopup.IsOpen || AspectPopup.IsOpen: SubsPopup.IsOpen = AudioPopup.IsOpen = AspectPopup.IsOpen = false; break;
            case Key.Escape when _fullscreen: ToggleFullscreen(); break;
            case Key.S when !ctrl: CycleSubtitle(); break;
            case Key.A when !ctrl: CycleAspect(); break;
            case Key.O when ctrl: Open_Click(this, new RoutedEventArgs()); break;
            case Key.T when !ctrl: TogglePanel_Click(this, new RoutedEventArgs()); break;
            default: return;
        }
        e.Handled = true;
        ShowControls();
    }

    private void CycleSubtitle()
    {
        var list = new List<SubtitleOption> { SubtitleOption.Off };
        list.AddRange(_subOptions.Where(o => o.IsMatch || o.Source == SubtitleSource.Embedded));
        int i = list.IndexOf(_sub);
        SelectSubtitle(list[(i + 1) % list.Count]);
        ShowToast(_sub.Source == SubtitleSource.None ? "Legendas desligadas" : "Legendas: " + _sub.Title);
    }

    // =====================================================================
    // Janela / ecrã inteiro
    // =====================================================================

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void OnWindowStateChanged()
    {
        // com WindowChrome a janela maximizada sai uns pixéis do ecrã
        Root.Margin = WindowState == WindowState.Maximized && !_fullscreen ? new Thickness(7) : new Thickness(0);
        MaxButton.Content = WindowState == WindowState.Maximized ? "" : "";
    }

    private void ToggleFullscreen()
    {
        var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
        if (!_fullscreen)
        {
            _fullscreen = true;
            _restoreState = WindowState;
            _restoreBounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            TitleRow.Height = new GridLength(0);
            SidePanel.Visibility = Visibility.Collapsed;
            chrome.ResizeBorderThickness = new Thickness(0);
            chrome.CaptionHeight = 0;
            WindowState = WindowState.Normal;

            var hwnd = new WindowInteropHelper(this).Handle;
            var mi = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
            Native.GetMonitorInfo(Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST), ref mi);
            var m = PresentationSource.FromVisual(this)!.CompositionTarget!.TransformFromDevice;
            var tl = m.Transform(new Point(mi.rcMonitor.Left, mi.rcMonitor.Top));
            var br = m.Transform(new Point(mi.rcMonitor.Right, mi.rcMonitor.Bottom));
            Left = tl.X; Top = tl.Y; Width = br.X - tl.X; Height = br.Y - tl.Y;
            Root.Margin = new Thickness(0);
            FullButton.Content = "";
        }
        else
        {
            _fullscreen = false;
            TitleRow.Height = new GridLength(44);
            chrome.ResizeBorderThickness = new Thickness(6);
            chrome.CaptionHeight = 44;
            Left = _restoreBounds.Left; Top = _restoreBounds.Top; Width = _restoreBounds.Width; Height = _restoreBounds.Height;
            WindowState = _restoreState;
            OnWindowStateChanged();
            FullButton.Content = "";
        }
        ShowControls();
    }

    private void BuildRecentList()
    {
        var recent = _settings.Recent.Where(File.Exists).Take(4).ToList();
        RecentList.Items.Clear();
        if (recent.Count == 0) { RecentList.Visibility = Visibility.Collapsed; return; }
        RecentList.Visibility = Visibility.Visible;
        var panel = new StackPanel();

        // cabeçalho: "RECENTES" + botão discreto para limpar
        var header = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        header.Children.Add(new TextBlock { Text = "RECENTES", Style = (Style)FindResource("Label"), Margin = new Thickness(0), VerticalAlignment = VerticalAlignment.Center });
        var clear = new Button
        {
            Style = (Style)FindResource("IconButton"), Width = 28, Height = 28, FontSize = 12,
            Content = "", Foreground = (Brush)FindResource("MutedBrush"),
            HorizontalAlignment = HorizontalAlignment.Right, ToolTip = "Limpar recentes",
        };
        clear.Click += (_, _) =>
        {
            _settings.Recent.Clear();
            _settings.Save();
            BuildRecentList();
        };
        header.Children.Add(clear);
        panel.Children.Add(header);
        foreach (var r in recent)
        {
            var b = new Button
            {
                Style = (Style)FindResource("GhostButton"), Height = 36, Margin = new Thickness(0, 0, 0, 6), Focusable = false,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Content = new TextBlock { Text = CleanTitle(Path.GetFileNameWithoutExtension(r)), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 340 },
                ToolTip = r,
            };
            b.Click += async (_, _) => await OpenAsync(r);
            panel.Children.Add(b);
        }
        RecentList.Items.Add(panel);
    }

    // =====================================================================
    // Transmitir para a TV
    // =====================================================================

    private async void TogglePanel_Click(object sender, RoutedEventArgs e)
    {
        bool show = SidePanel.Visibility != Visibility.Visible;
        if (_fullscreen && show) ToggleFullscreen();
        SidePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show && _devices.Count == 0 && !_searching) await SearchAsync();
    }

    private async void Search_Click(object sender, RoutedEventArgs e) => await SearchAsync();

    private async Task SearchAsync()
    {
        if (_searching) return;
        _searching = true;
        var spin = (Storyboard)FindResource("SpinStoryboard");
        spin.Begin(this, true);
        DevicesEmptyText.Text = "A procurar TVs…";
        try
        {
            await DlnaDiscovery.SearchAsync(TimeSpan.FromSeconds(4), d => Ui(() =>
            {
                if (_devices.Any(x => x.Device.Udn == d.Udn)) return;
                var item = new DeviceItem(d);
                if (_tv != null && _tv.Device.Udn == d.Udn) { item.State = DeviceState.Casting; _castItem = item; }
                // a última TV usada fica em primeiro
                if (d.Udn == _settings.LastDeviceUdn) _devices.Insert(0, item); else _devices.Add(item);
            }), CancellationToken.None);
        }
        catch (Exception ex) { Log.Write("pesquisa: " + ex.Message); }
        finally
        {
            spin.Stop(this);
            _searching = false;
            if (_devices.Count == 0) DevicesEmptyText.Text = "Nenhuma TV encontrada.\nConfirma que está ligada na mesma rede.";
        }
    }

    private async void Device_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DeviceItem item) return;
        if (item.State == DeviceState.Connecting) return; // duplo clique: já está a ligar
        if (_castItem == item && _tv != null) { ShowToast($"Já está a transmitir para {item.Name}."); return; }
        if (_media == null) { ShowToast("Abre primeiro um filme e depois escolhe a TV."); return; }
        await CastToAsync(item);
    }

    private async Task CastToAsync(DeviceItem item)
    {
        _castCts?.Cancel();
        var cts = _castCts = new CancellationTokenSource();
        await _castLock.WaitAsync();
        try
        {
            if (cts.IsCancellationRequested || _media == null) return;
            var start = CurrentPosition;

            // outra TV ativa → parar essa primeiro
            if (_tv != null) await StopCastCoreAsync();

            item.State = DeviceState.Connecting;
            _mp.SetPause(true);
            var tv = new TvSession(item.Device);
            tv.StatusChanged += s => Ui(() => OnTvStatus(tv, s));
            tv.Ended += msg => Ui(() => OnTvEnded(tv, msg));
            try
            {
                tv.Start();
                var req = await BuildRequestAsync(start);
                cts.Token.ThrowIfCancellationRequested();
                await tv.PlayAsync(req, cts.Token);
            }
            catch (Exception ex)
            {
                await tv.StopAsync(stopTv: false);
                item.State = DeviceState.Idle;
                if (ex is not OperationCanceledException) ShowToast($"Não foi possível transmitir para {item.Name}: {ex.Message}");
                return;
            }

            _tv = tv;
            _castItem = item;
            _tvStatus = new TvStatus("TRANSITIONING", start, false);
            _tvStatusAt = DateTime.UtcNow;
            _castTarget = null;
            item.State = DeviceState.Casting;
            _settings.LastDeviceUdn = item.Device.Udn;
            _settings.Save();
            EnterCastUi();
            _ = LoadTvVolumeAsync(tv);
        }
        finally { _castLock.Release(); }
    }

    private async Task<CastRequest> BuildRequestAsync(TimeSpan start)
    {
        IReadOnlyList<SubtitleCue>? cues = null;
        if (_sub.Source == SubtitleSource.External) cues = _sub.Cues;
        else if (_sub.Source == SubtitleSource.Embedded && _sub.CanCast)
        {
            ShowToast("A preparar as legendas para a TV…");
            try { cues = await SubtitleExtractor.ExtractAsync(_media!.Path, _sub.Embedded!); }
            catch (Exception ex) { ShowToast(ex.Message); }
        }
        var mode = ModeCompatible.IsChecked == true ? VideoMode.Compatible : VideoMode.Original;
        return new CastRequest(_media!, start, _audio, cues, mode, BurnToggle.IsChecked == true, Aspect: _aspect);
    }

    /// <summary>Recomeça o stream na TV a partir de <paramref name="start"/> (avançar/recuar, outra faixa, outro modo).</summary>
    private async Task RestartCastAsync(TimeSpan start)
    {
        await _castLock.WaitAsync();
        try
        {
            var tv = _tv;
            if (tv == null || _media == null) return;
            _castTarget = start;
            _castTargetAt = DateTime.UtcNow;
            try
            {
                var req = await BuildRequestAsync(start);
                if (_tv != tv) return;
                await tv.PlayAsync(req, CancellationToken.None);
                _tvStatus = new TvStatus("TRANSITIONING", start, false);
                _tvStatusAt = DateTime.UtcNow;
                UpdateCastInfo();
            }
            catch (Exception ex)
            {
                _castTarget = null;
                ShowToast("A TV não aceitou o pedido: " + ex.Message);
            }
        }
        finally { _castLock.Release(); }
    }

    private void RestartCastAtCurrent() => _ = RestartCastAsync(CurrentPosition);

    private void OnTvStatus(TvSession tv, TvStatus s)
    {
        if (tv != _tv) return;
        // depois de um salto, ignora estados antigos até a TV reportar a posição nova
        if (_castTarget is TimeSpan target)
        {
            bool arrived = s.PositionKnown && s.State == "PLAYING" && Math.Abs((s.Position - target).TotalSeconds) < 15;
            if (!arrived && DateTime.UtcNow - _castTargetAt < TimeSpan.FromSeconds(20)) { CastStateText.Text = "A saltar…"; return; }
            _castTarget = null;
        }
        _tvStatus = s;
        _tvStatusAt = DateTime.UtcNow;
        CastStateText.Text = s.State switch
        {
            "PLAYING" => "A reproduzir",
            "PAUSED_PLAYBACK" => "Em pausa",
            "TRANSITIONING" => "A carregar…",
            "STOPPED" or "NO_MEDIA_PRESENT" => "Parado",
            _ => s.State,
        };
        CastStateDot.Visibility = s.State == "PLAYING" ? Visibility.Visible : Visibility.Collapsed;
        UpdatePlayButton();
    }

    private async void OnTvEnded(TvSession tv, string message)
    {
        if (tv != _tv) return;
        bool finished = message.Contains("terminou");
        await StopCastAsync(resumeLocal: !finished);
        ShowToast(message);
        if (finished && _path != null) { _settings.Resume.Remove(_path); _ended = true; }
    }

    private async void StopCast_Click(object sender, RoutedEventArgs e) => await StopCastAsync(resumeLocal: true);

    /// <param name="resumeLocal">true: o PC fica na posição onde a TV estava (em pausa, pronto a continuar).</param>
    private async Task StopCastAsync(bool resumeLocal)
    {
        _castCts?.Cancel();
        await _castLock.WaitAsync();
        try
        {
            if (_tv == null) return;
            var pos = CurrentPosition;
            await StopCastCoreAsync();
            if (_path != null && resumeLocal)
            {
                if (_mp.State is VLCState.Paused or VLCState.Playing) _mp.Time = (long)pos.TotalMilliseconds;
                else StartLocal(pos, play: false);
                _settings.Resume[_path] = pos.TotalSeconds;
            }
            ShowToast("Transmissão terminada — o filme continua aqui no PC.");
        }
        finally { _castLock.Release(); }
    }

    private async Task StopCastCoreAsync()
    {
        var tv = _tv;
        _tv = null;
        _tvStatus = null;
        _castTarget = null;
        _castSeekTimer.Stop();
        if (_castItem != null) _castItem.State = DeviceState.Idle;
        _castItem = null;
        ExitCastUi();
        if (tv != null) await tv.StopAsync(stopTv: true);
    }

    private void EnterCastUi()
    {
        CastOverlay.Visibility = Visibility.Visible;
        CastDeviceText.Text = _castItem?.Name ?? "TV";
        CastStateText.Text = "A carregar…";
        TitleLiveDot.Visibility = Visibility.Visible;
        CastButtonDot.Visibility = Visibility.Visible;
        CastTitleText.Text = _castItem?.Name ?? "A transmitir";
        StopCastButton.Visibility = Visibility.Visible;
        UpdateCastInfo();
        ShowControls();
    }

    private void ExitCastUi()
    {
        CastOverlay.Visibility = Visibility.Collapsed;
        TitleLiveDot.Visibility = Visibility.Collapsed;
        CastButtonDot.Visibility = Visibility.Collapsed;
        CastTitleText.Text = "Transmitir";
        StopCastButton.Visibility = Visibility.Collapsed;
        // volume volta a ser o do PC
        _suppressVolume = true;
        VolumeSlider.Value = _settings.Volume;
        _suppressVolume = false;
        VolumeText.Text = _settings.Volume.ToString();
        UpdateMuteIcon(_settings.Volume);
    }

    private void UpdateCastInfo()
    {
        if (_tv == null || _media == null) return;
        var req = _tv.Current;
        var mode = req != null ? TvSession.EffectiveMode(req) : (ModeCompatible.IsChecked == true ? VideoMode.Compatible : VideoMode.Original);
        var parts = new List<string> { mode == VideoMode.Original ? $"Original · {_media.VideoSummary}" : "Compatível · H.264 1080p" };
        if (_aspect != AspectMode.Original) parts.Add("rácio " + Aspects.Title(_aspect));
        if (_sub.Source != SubtitleSource.None)
            parts.Add(!_sub.CanCast ? "legendas só no PC"
                : $"legendas {_sub.Title}{(BurnToggle.IsChecked == true && mode == VideoMode.Compatible ? " (na imagem)" : "")}");
        CastInfoText.Text = string.Join("   ·   ", parts);
    }

    private async Task LoadTvVolumeAsync(TvSession tv)
    {
        try
        {
            var v = await tv.GetVolumeAsync(CancellationToken.None);
            if (v is int vol && tv == _tv)
            {
                _suppressVolume = true;
                VolumeSlider.Value = vol;
                _suppressVolume = false;
                VolumeText.Text = vol.ToString();
                UpdateMuteIcon(vol);
            }
        }
        catch { }
    }

    private async Task PushTvVolumeAsync()
    {
        var tv = _tv;
        if (tv == null || _tvVolume is not int v) return;
        try { await tv.SetVolumeAsync(v, CancellationToken.None); }
        catch (Exception ex) { Log.Write("volume TV: " + ex.Message); }
    }

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        var mode = ModeCompatible.IsChecked == true ? VideoMode.Compatible : VideoMode.Original;
        _settings.CastMode = mode;
        if (mode == VideoMode.Original && BurnToggle.IsChecked == true) BurnToggle.IsChecked = false; // gravar exige converter
        UpdateModeHint();
        if (_tv != null) RestartCastAtCurrent();
    }

    private void Burn_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _settings.BurnSubtitles = BurnToggle.IsChecked == true;
        if (_settings.BurnSubtitles && ModeCompatible.IsChecked != true) { ModeCompatible.IsChecked = true; return; } // Mode_Changed reinicia
        UpdateModeHint();
        if (_tv != null && _sub.Source != SubtitleSource.None) RestartCastAtCurrent();
    }

    private void UpdateModeHint()
    {
        ModeHint.Text = ModeCompatible.IsChecked == true
            ? "Converte para H.264 1080p na placa gráfica (HDR → SDR). Usa se a TV não mostrar imagem ou som."
            : "Envia o vídeo tal como está: 4K / HDR sem perda, sem esforço para o PC. As legendas são mostradas pela TV.";
        UpdateCastInfo();
    }

    // =====================================================================
    // Fechar
    // =====================================================================

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closeReady) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        SaveResume();
        _uiTimer.Stop();
        try { if (_tv != null) await StopCastCoreAsync().WaitAsync(TimeSpan.FromSeconds(4)); } catch { }
        Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
        // parar o VLC pode demorar: fora da thread da UI
        await Task.Run(() => { try { _mp.Stop(); } catch { } });
        _settings.Save();
        try { Directory.Delete(_tempDir, true); } catch { }
        _closeReady = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _mp.Dispose();
        _vlc.Dispose();
    }
}
