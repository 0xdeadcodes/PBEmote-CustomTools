using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using PBEmoteStudio.Core;
using PBEmoteStudio.Rendering;
using IOPath = System.IO.Path;

namespace PBEmoteStudio.UI;

public sealed class EmoteListItemView
{
    public string Name { get; set; } = string.Empty;
    public string DisplayName => Name.Replace('_', ' ');
    public float Duration { get; set; }
    public string DurationText => $"{Duration:F2}s";
    public int ItemId { get; set; }
    public string ItemIdText => ItemId > 0 ? $"ID {ItemId}" : "Unlisted";
    public bool HasSound { get; set; }
    public bool HasProp { get; set; }
    public bool IsModified { get; set; }

    public Visibility SoundBadgeVisibility => HasSound ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PropBadgeVisibility => HasProp ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ModifiedBadgeVisibility => IsModified ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class BoneTrackRow
{
    public string BoneName { get; set; } = string.Empty;
    public string FlagsHex { get; set; } = string.Empty;
    public uint KeyCount { get; set; }
    public string ChannelsSummary { get; set; } = string.Empty;
}

public partial class MainWindow : Window
{
    private EmoteViewportController _viewportCtrl = null!;
    private readonly WavAudioPlayer _audioPlayer = new();

    // Loaded PB 3.123 assets
    private string _gameDir = @"D:\PointBlank Lotus";
    private byte[]? _pfn3KeyTable;
    private CharacterRigData? _maleRig;
    private CharacterRigData? _femaleRig;
    private Apf3File? _maleApf;
    private Apf3File? _femaleApf;
    private I3R2File? _maleChr;
    private I3R2File? _femaleChr;
    private I3PackFile? _soundPart0;
    private I3PackFile? _soundPart1;
    private I3PackFile? _soundPack;
    private I3PackFile? _scriptPack;
    private I3PackFile? _effectPack;
    private I3EffectScene? _loadedEffectScene;
    private byte[]? _pendingEffectI3sBytes;
    private string? _pendingEffectRelPath;
    private bool _dirtyEffectPack;
    private List<RscSoundEntry> _emotionRsc = new();
    private byte[]? _emotionPefBytes;
    private List<PefEmoteEntry> _pefEmotes = new();

    private bool _isFemale;
    private readonly HashSet<string> _modifiedEmotes = new(StringComparer.OrdinalIgnoreCase);
    private bool _dirtyMaleApf, _dirtyFemaleApf, _dirtyMaleChr, _dirtyFemaleChr;
    private bool _dirtySoundPart0, _dirtySoundPart1, _dirtySoundPack, _dirtyScriptPack;

    private readonly ObservableCollection<EmoteListItemView> _allEmoteItems = new();
    private readonly ObservableCollection<EmoteListItemView> _filteredEmoteItems = new();

    private EmoteChrEntry? _selectedChrEntry;
    private Apf3Animation? _selectedApfAnim;
    private PefEmoteEntry? _selectedPefEntry;
    private WavClipInfo? _selectedWav;

    // Playback state
    private bool _isPlaying;
    private float _currentTime;
    private float _playbackSpeed = 1.0f;
    private bool _draggingTimeline;
    private bool _suppressSliderEvent;
    private bool _audioTriggeredInCycle;
    private readonly Stopwatch _frameClock = Stopwatch.StartNew();
    private double _lastTickSec;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
        Closed += (_, _) =>
        {
            CompositionTarget.Rendering -= OnRenderFrame;
            _audioPlayer.Dispose();
        };
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _viewportCtrl = new EmoteViewportController(EmoteViewport);
        _viewportCtrl.AttachInputHandlers(ViewportSurface);
        LstEmotes.ItemsSource = _filteredEmoteItems;

        CompositionTarget.Rendering += OnRenderFrame;
        _lastTickSec = _frameClock.Elapsed.TotalSeconds;

        LoadAllAssets();
    }

    private CharacterRigData? ActiveRig => _isFemale ? _femaleRig : _maleRig;
    private Apf3File? ActiveApf => _isFemale ? _femaleApf : _maleApf;
    private I3R2File? ActiveChr => _isFemale ? _femaleChr : _maleChr;
    private string ActiveRigFolder => _isFemale ? "SWAT_Female" : "SWAT_Male";

    private void Log(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        TxtLog.AppendText(line + Environment.NewLine);
        TxtLog.ScrollToEnd();
        LblStatus.Text = message;
    }

    private void UpdateDirtyBadge()
    {
        bool any = _dirtyMaleApf || _dirtyFemaleApf || _dirtyMaleChr || _dirtyFemaleChr ||
                   _dirtySoundPart0 || _dirtySoundPart1 || _dirtySoundPack || _dirtyScriptPack;
        LblDirtyStatus.Text = any ? "Modified (Unsaved to Custom\\)" : "Clean";
        LblDirtyStatus.Foreground = (Brush)FindResource(any ? "AccentAmber" : "AccentEmerald");
    }

    private void LoadAllAssets()
    {
        try
        {
            _audioPlayer.Stop();
            _isPlaying = false;
            BtnPlayPause.Content = "▶ Play";

            _gameDir = TxtGameDir.Text.Trim();
            if (!Directory.Exists(_gameDir))
            {
                MessageBox.Show($"Game directory not found:\n{_gameDir}", "PB Emote Studio", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            Log($"Loading PB 3.123 Emote assets from {_gameDir}...");
            string keyCache = IOPath.Combine(_gameDir, "_work", "emote_phase2", "pfn3_keytable.bin");
            _pfn3KeyTable = I3PackCodec.LoadKeyTable(_gameDir, keyCache);

            string ResolveAssetPath(params string[] relParts)
            {
                string customPath = IOPath.Combine(new[] { _gameDir, "Custom" }.Concat(relParts).ToArray());
                if (File.Exists(customPath)) return customPath;
                return IOPath.Combine(new[] { _gameDir }.Concat(relParts).ToArray());
            }

            _maleRig = I3SkeletonAndMeshLoader.LoadFromCharaPack(ResolveAssetPath("Pack", "Chara_SWAT_Male.i3Pack"), "SWAT_Male");
            _femaleRig = I3SkeletonAndMeshLoader.LoadFromCharaPack(ResolveAssetPath("Pack", "Chara_SWAT_Female.i3Pack"), "SWAT_Female");

            string maleApfPath = ResolveAssetPath("Chara", "SWAT_Male", "Chara_SWAT_Male_Emote.i3AnimPack");
            string femaleApfPath = ResolveAssetPath("Chara", "SWAT_Female", "Chara_SWAT_Female_Emote.i3AnimPack");
            string maleChrPath = ResolveAssetPath("Chara", "SWAT_Male", "SWAT_Male_Emote.I3CHR");
            string femaleChrPath = ResolveAssetPath("Chara", "SWAT_Female", "SWAT_Female_Emote.I3CHR");

            _maleApf = Apf3Codec.Read(maleApfPath);
            _femaleApf = Apf3Codec.Read(femaleApfPath);

            _maleChr = I3ChrCodec.Read(maleChrPath);
            _femaleChr = I3ChrCodec.Read(femaleChrPath);

            _soundPart0 = I3PackCodec.ReadPack(ResolveAssetPath("Pack", "Sound_Emotion_part0.i3Pack"), _pfn3KeyTable);
            _soundPart1 = I3PackCodec.ReadPack(ResolveAssetPath("Pack", "Sound_Emotion_part1.i3Pack"), _pfn3KeyTable);
            _soundPack = I3PackCodec.ReadPack(ResolveAssetPath("Pack", "Sound.i3Pack"), _pfn3KeyTable);
            _scriptPack = I3PackCodec.ReadPack(ResolveAssetPath("Pack", "Script.i3Pack"), _pfn3KeyTable);

            byte[] rscBytes = I3PackCodec.ExtractFileBytes(_soundPack, "Emotion.RSC", _pfn3KeyTable);
            _emotionRsc = I3PackCodec.ReadRscBytes(rscBytes);

            _emotionPefBytes = I3PackCodec.ExtractFileBytes(_scriptPack, "Emotion.Pef", _pfn3KeyTable);
            _pefEmotes = I3PackCodec.ParsePefEmotes(_emotionPefBytes);

            _dirtyMaleApf = _dirtyFemaleApf = _dirtyMaleChr = _dirtyFemaleChr = false;
            _dirtySoundPart0 = _dirtySoundPart1 = _dirtySoundPack = _dirtyScriptPack = false;
            _modifiedEmotes.Clear();

            string vanillaMaleChrPath = IOPath.Combine(_gameDir, "Chara", "SWAT_Male", "SWAT_Male_Emote.I3CHR");
            if (!string.Equals(maleChrPath, vanillaMaleChrPath, StringComparison.OrdinalIgnoreCase) && File.Exists(vanillaMaleChrPath))
            {
                var vanillaNames = new HashSet<string>(
                    I3ChrCodec.ListEmotes(I3ChrCodec.Read(vanillaMaleChrPath)).Select(e => e.Name),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var e in I3ChrCodec.ListEmotes(_maleChr))
                {
                    if (!vanillaNames.Contains(e.Name))
                        _modifiedEmotes.Add(e.Name);
                }
            }

            UpdateDirtyBadge();

            if (ActiveRig != null) _viewportCtrl.SetRig(ActiveRig);
            RefreshEmoteList();
            RefreshApfStats();
            if (CmbPackSelector.SelectedIndex < 0) CmbPackSelector.SelectedIndex = 0;
            else RefreshPackGrid();

            Log($"Loaded successfully: Male ({_maleRig.SubMeshes.Count} meshes, {_maleRig.Bones.Count} bones), Female ({_femaleRig.SubMeshes.Count} meshes), {_maleApf.Animations.Count} emotes, {_emotionRsc.Count} WAVs, {_pefEmotes.Count} PEF entries.");
        }
        catch (Exception ex)
        {
            Log($"ERROR loading assets: {ex.Message}");
            MessageBox.Show($"Failed to load assets:\n{ex.Message}", "PB Emote Studio", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RefreshEmoteList(string? reselectName = null)
    {
        if (ActiveChr == null) return;
        string? prev = reselectName ?? (LstEmotes.SelectedItem as EmoteListItemView)?.Name;

        _allEmoteItems.Clear();
        foreach (var e in I3ChrCodec.ListEmotes(ActiveChr))
        {
            var pef = FindPefForEmote(e.Name);
            _allEmoteItems.Add(new EmoteListItemView
            {
                Name = e.Name,
                Duration = e.StateDuration,
                ItemId = pef?.ItemId ?? 0,
                HasSound = e.SoundEvent != null,
                HasProp = e.PropEvent != null,
                IsModified = _modifiedEmotes.Contains(e.Name)
            });
        }

        ApplyEmoteFilter(prev);
    }

    private void ApplyEmoteFilter(string? selectName = null)
    {
        string q = TxtSearchEmote?.Text?.Trim() ?? "";
        _filteredEmoteItems.Clear();
        foreach (var item in _allEmoteItems)
        {
            if (string.IsNullOrEmpty(q) ||
                item.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                item.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                item.ItemIdText.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                _filteredEmoteItems.Add(item);
            }
        }
        LblEmoteCount.Text = $"{_filteredEmoteItems.Count} emotes";

        if (_filteredEmoteItems.Count > 0)
        {
            var match = selectName != null
                ? _filteredEmoteItems.FirstOrDefault(x => x.Name.Equals(selectName, StringComparison.OrdinalIgnoreCase))
                : _filteredEmoteItems.FirstOrDefault(x => x.Name.Equals("Salsa_Dance", StringComparison.OrdinalIgnoreCase)) ?? _filteredEmoteItems[0];
            LstEmotes.SelectedItem = match ?? _filteredEmoteItems[0];
        }
    }

    private PefEmoteEntry? FindPefForEmote(string chrName)
    {
        string norm = chrName.Replace("_", "").ToLowerInvariant();
        return _pefEmotes.FirstOrDefault(p =>
            p.LinkedToCharaAI.Replace("_", "").ToLowerInvariant() == norm ||
            p.KeyName.Replace("_", "").ToLowerInvariant() == norm);
    }

    private WavClipInfo? LoadWavForPath(string soundPath)
    {
        if (string.IsNullOrWhiteSpace(soundPath) || _pfn3KeyTable == null) return null;
        string fileName = soundPath.Replace('\\', '/');
        if (fileName.Contains('/')) fileName = fileName[(fileName.LastIndexOf('/') + 1)..];

        foreach (var pack in new[] { _soundPart0, _soundPart1 })
        {
            if (pack?.FindFile(fileName) != null)
            {
                byte[] wav = I3PackCodec.ExtractFileBytes(pack, fileName, _pfn3KeyTable);
                return WavAudioPlayer.ParseWav(wav, fileName);
            }
        }

        // Also check loose Sound\Emotion\<file>
        string loose = IOPath.Combine(_gameDir, soundPath.Replace('/', '\\'));
        if (File.Exists(loose))
            return WavAudioPlayer.ParseWav(File.ReadAllBytes(loose), fileName);

        return null;
    }

    private void SelectEmote(string emoteName)
    {
        if (ActiveChr == null || ActiveApf == null) return;

        _audioPlayer.Stop();
        _isPlaying = false;
        BtnPlayPause.Content = "▶ Play";
        _audioTriggeredInCycle = false;

        _selectedChrEntry = I3ChrCodec.FindEmote(ActiveChr, emoteName);
        if (_selectedChrEntry == null) return;

        _selectedApfAnim = ActiveApf.FindAnimation(_selectedChrEntry.AnimPath) ?? ActiveApf.FindAnimation(emoteName);
        _selectedPefEntry = FindPefForEmote(emoteName);

        float dur = Math.Max(0.1f, Math.Max(_selectedChrEntry.StateDuration, _selectedApfAnim?.Duration ?? 0f));
        _currentTime = 0f;
        _suppressSliderEvent = true;
        SldTimeline.Minimum = 0;
        SldTimeline.Maximum = dur;
        SldTimeline.Value = 0;
        _suppressSliderEvent = false;

        // Populate Inspector
        TxtEmoteName.Text = _selectedChrEntry.Name;
        TxtAnimPath.Text = _selectedChrEntry.AnimPath;
        TxtStateDuration.Text = _selectedChrEntry.StateDuration.ToString("0.####", CultureInfo.InvariantCulture);
        TxtPefPlayTime.Text = _selectedPefEntry != null ? _selectedPefEntry.PlayTime.ToString("0.####", CultureInfo.InvariantCulture) : "N/A";
        TxtItemId.Text = _selectedPefEntry != null ? _selectedPefEntry.ItemId.ToString() : "Not in Emotion.pef";

        var sev = _selectedChrEntry.SoundEvent;
        if (sev != null)
        {
            TxtSoundPath.Text = sev.Path;
            TxtSoundStart.Text = sev.StartTime.ToString("0.####", CultureInfo.InvariantCulture);
            TxtSoundDuration.Text = sev.Duration.ToString("0.####", CultureInfo.InvariantCulture);
            _selectedWav = LoadWavForPath(sev.Path);
            _audioPlayer.LoadClip(_selectedWav);
            LblWavDetails.Text = _selectedWav != null ? $"WAV: {_selectedWav.Name} ({_selectedWav.FormatSummary})" : $"WAV not found in Sound_Emotion packs: {sev.Path}";
            LblAudioBadge.Text = _selectedWav != null ? $"🎵 {_selectedWav.Name} ({_selectedWav.DurationSeconds:F2}s)" : "⚠ Missing WAV";
            LblAudioBadge.Foreground = (Brush)FindResource(_selectedWav != null ? "AccentEmerald" : "AccentAmber");
        }
        else
        {
            TxtSoundPath.Text = "";
            TxtSoundStart.Text = "0.0";
            TxtSoundDuration.Text = dur.ToString("0.##", CultureInfo.InvariantCulture);
            _selectedWav = null;
            _audioPlayer.LoadClip(null);
            LblWavDetails.Text = "No sound attached (use 'Load Custom WAV...' to add audio to this emote).";
            LblAudioBadge.Text = "No Audio";
            LblAudioBadge.Foreground = (Brush)FindResource("TextMuted");
        }

        var propEvents = _selectedChrEntry.Events.Where(e => e.Kind == "prop").ToList();
        LblPropDetails.Text = propEvents.Count > 0
            ? string.Join("\n", propEvents.Select(pev => $"• {pev.Path}  ({pev.StartTime:F2}s .. {pev.Duration:F2}s)"))
            : "None";

        _viewportCtrl.SetActiveEmote(_selectedChrEntry.Name, _gameDir, _isFemale);
        TryBindEffectForEmote(_selectedChrEntry.Name);

        LblViewportTitle.Text = $"{ActiveRigFolder}  •  {_selectedChrEntry.Name.Replace('_', ' ')}";
        LblViewportSubtitle.Text = $"APF3: {_selectedApfAnim?.ShortName ?? "missing"} ({_selectedApfAnim?.Tracks.Count ?? 0} bones)  •  LMB: Orbit  •  RMB: Pan  •  Wheel: Zoom";

        // Populate Bones table
        DgBones.ItemsSource = _selectedApfAnim?.Tracks.Select(t => new BoneTrackRow
        {
            BoneName = t.BoneName,
            FlagsHex = $"0x{t.Flags:X2}",
            KeyCount = t.KeyCount,
            ChannelsSummary = t.ChannelsSummary
        }).ToList();

        UpdatePoseAndTelemetry(0f);
        RedrawWaveform();
    }

    private void OnRenderFrame(object? sender, EventArgs e)
    {
        double now = _frameClock.Elapsed.TotalSeconds;
        double dt = Math.Min(0.05, Math.Max(0.0, now - _lastTickSec));
        _lastTickSec = now;

        if (!_isPlaying || _draggingTimeline || _selectedApfAnim == null) return;

        float maxDur = (float)Math.Max(0.1, SldTimeline.Maximum);
        _currentTime += (float)(dt * _playbackSpeed);

        if (_currentTime >= maxDur)
        {
            if (TglLoop.IsChecked == true)
            {
                _currentTime %= maxDur;
                _audioTriggeredInCycle = false;
                _audioPlayer.Stop();
            }
            else
            {
                _currentTime = maxDur;
                _isPlaying = false;
                BtnPlayPause.Content = "▶ Play";
                _audioPlayer.Stop();
            }
        }

        // Trigger synchronized WAV audio when playhead reaches sound start_time
        if (_isPlaying && _selectedWav != null && !_audioTriggeredInCycle)
        {
            float soundStart = _selectedChrEntry?.SoundEvent?.StartTime ?? 0f;
            if (_currentTime >= soundStart)
            {
                _audioTriggeredInCycle = true;
                _audioPlayer.PlayFrom(Math.Max(0f, _currentTime - soundStart));
            }
        }

        _suppressSliderEvent = true;
        SldTimeline.Value = _currentTime;
        _suppressSliderEvent = false;

        UpdatePoseAndTelemetry(_currentTime);
        UpdateWaveformPlayhead();
    }

    private void UpdatePoseAndTelemetry(float timeSec)
    {
        _viewportCtrl.UpdatePose(ActiveApf, _selectedApfAnim, timeSec);
        float maxDur = (float)Math.Max(0.01, SldTimeline.Maximum);
        int curFrame = (int)MathF.Round(timeSec * 30f);
        int totalFrames = (int)MathF.Round(maxDur * 30f);
        LblFrameTelemetry.Text = $"Frame {curFrame,3} / {totalFrames,-3}  |  {timeSec:0.000}s / {maxDur:0.000}s  |  30 FPS  |  {(_isFemale ? "Female" : "Male")}";
    }

    private Line? _playheadLine;

    private void RedrawWaveform()
    {
        WaveformCanvas.Children.Clear();
        _playheadLine = null;

        double w = WaveformCanvas.ActualWidth;
        double h = WaveformCanvas.ActualHeight;
        if (w < 10 || h < 10) return;

        double maxDur = Math.Max(0.1, SldTimeline.Maximum);

        // Background center baseline
        WaveformCanvas.Children.Add(new Line
        {
            X1 = 0, X2 = w, Y1 = h * 0.5, Y2 = h * 0.5,
            Stroke = new SolidColorBrush(Color.FromArgb(60, 148, 163, 184)),
            StrokeThickness = 1
        });

        // Second tick markers
        for (int s = 0; s <= (int)Math.Ceiling(maxDur); s++)
        {
            double x = (s / maxDur) * w;
            WaveformCanvas.Children.Add(new Line
            {
                X1 = x, X2 = x, Y1 = 0, Y2 = h,
                Stroke = new SolidColorBrush(Color.FromArgb(35, 148, 163, 184)),
                StrokeThickness = 1
            });
            var tb = new TextBlock { Text = $"{s}s", FontSize = 9.5, Foreground = new SolidColorBrush(Color.FromArgb(140, 148, 163, 184)) };
            Canvas.SetLeft(tb, x + 3);
            Canvas.SetTop(tb, h - 15);
            WaveformCanvas.Children.Add(tb);
        }

        // Draw WAV waveform bars positioned at soundStart .. soundStart + wavDur
        if (_selectedWav != null && _selectedWav.WaveformPeaks.Length > 0)
        {
            double sStart = _selectedChrEntry?.SoundEvent?.StartTime ?? 0.0;
            double sDur = _selectedWav.DurationSeconds;
            double x0 = (sStart / maxDur) * w;
            double sw = Math.Max(4, (sDur / maxDur) * w);

            // Highlight span
            var spanRect = new Rectangle
            {
                Width = Math.Min(w - x0, sw),
                Height = h,
                Fill = new SolidColorBrush(Color.FromArgb(24, 52, 211, 153))
            };
            Canvas.SetLeft(spanRect, Math.Max(0, x0));
            WaveformCanvas.Children.Add(spanRect);

            var peaks = _selectedWav.WaveformPeaks;
            double barW = sw / peaks.Length;
            var barBrush = new SolidColorBrush(Color.FromArgb(205, 52, 211, 153));
            for (int i = 0; i < peaks.Length; i++)
            {
                double bx = x0 + i * barW;
                if (bx < 0 || bx > w) continue;
                double bh = Math.Max(2, peaks[i] * (h * 0.78));
                WaveformCanvas.Children.Add(new Line
                {
                    X1 = bx, X2 = bx,
                    Y1 = (h - bh) * 0.5, Y2 = (h + bh) * 0.5,
                    Stroke = barBrush,
                    StrokeThickness = Math.Max(1.2, barW * 0.65)
                });
            }
            LblWaveformHint.Text = $"🎵 {_selectedWav.Name}  •  Start {sStart:F2}s  •  {_selectedWav.FormatSummary}";
        }
        else
        {
            LblWaveformHint.Text = "No audio track attached (motion only) — click timeline to scrub";
        }

        _playheadLine = new Line
        {
            X1 = 0, X2 = 0, Y1 = 0, Y2 = h,
            Stroke = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
            StrokeThickness = 2
        };
        WaveformCanvas.Children.Add(_playheadLine);
        UpdateWaveformPlayhead();
    }

    private void UpdateWaveformPlayhead()
    {
        if (_playheadLine == null) return;
        double w = WaveformCanvas.ActualWidth;
        double maxDur = Math.Max(0.1, SldTimeline.Maximum);
        double x = Math.Clamp((_currentTime / maxDur) * w, 0, w);
        _playheadLine.X1 = x;
        _playheadLine.X2 = x;
    }

    private void RefreshApfStats()
    {
        if (ActiveApf == null) return;
        LblApfStats.Text =
            $"Rig: {ActiveRigFolder}\n" +
            $"Animations: {ActiveApf.Animations.Count}\n" +
            $"Translation Pool: {ActiveApf.TransPool.Count:N0} Vec3f\n" +
            $"Rotation Pool:    {ActiveApf.RotPool.Count:N0} Quat4f\n" +
            $"Scale Pool:       {ActiveApf.ScalePool.Count:N0} Vec3f\n" +
            $"3D SubMeshes:     {ActiveRig?.SubMeshes.Count ?? 0} ({ActiveRig?.SubMeshes.Sum(m => m.TriangleIndices.Length / 3) ?? 0:N0} tris)";
    }

    // ==================== EVENT HANDLERS ====================

    private void RigRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _isFemale = RbFemale.IsChecked == true;
        if (ActiveRig != null) _viewportCtrl.SetRig(ActiveRig);
        string? cur = (LstEmotes.SelectedItem as EmoteListItemView)?.Name;
        RefreshEmoteList(cur);
        RefreshApfStats();
        Log($"Switched active rig to {ActiveRigFolder}.");
    }

    private void BtnBrowseGameDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Select Point Blank 3.123 Client Folder", InitialDirectory = Directory.Exists(_gameDir) ? _gameDir : @"D:\" };
        if (dlg.ShowDialog() == true)
        {
            TxtGameDir.Text = dlg.FolderName;
            LoadAllAssets();
        }
    }

    private void BtnReloadAll_Click(object sender, RoutedEventArgs e) => LoadAllAssets();

    private void TxtSearchEmote_TextChanged(object sender, TextChangedEventArgs e) => ApplyEmoteFilter();

    private void LstEmotes_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstEmotes.SelectedItem is EmoteListItemView item)
            SelectEmote(item.Name);
    }

    private void ViewportToggle_Click(object sender, RoutedEventArgs e)
    {
        _viewportCtrl.ShowMesh = TglMesh.IsChecked == true;
        _viewportCtrl.ShowSkeleton = TglSkeleton.IsChecked == true;
        _viewportCtrl.ShowAll63Bones = TglAll63.IsChecked == true;
        _viewportCtrl.XRayMesh = TglXRay.IsChecked == true;
        _viewportCtrl.ShowGrid = TglGrid.IsChecked == true;
        _viewportCtrl.ShowPropsFx = TglPropsFx.IsChecked == true;
        _viewportCtrl.ApplyVisibility();
        UpdatePoseAndTelemetry(_currentTime);
    }

    private void BtnResetCam_Click(object sender, RoutedEventArgs e) => _viewportCtrl.ResetCamera();

    private void BtnPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedApfAnim == null) return;
        if (_isPlaying)
        {
            _isPlaying = false;
            BtnPlayPause.Content = "▶ Play";
            _audioPlayer.Stop();
        }
        else
        {
            if (_currentTime >= SldTimeline.Maximum - 0.01) _currentTime = 0f;
            _isPlaying = true;
            _audioTriggeredInCycle = false;
            BtnPlayPause.Content = "⏸ Pause";
            _lastTickSec = _frameClock.Elapsed.TotalSeconds;
        }
    }

    private void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        _isPlaying = false;
        _currentTime = 0f;
        _audioTriggeredInCycle = false;
        BtnPlayPause.Content = "▶ Play";
        _audioPlayer.Stop();
        _suppressSliderEvent = true;
        SldTimeline.Value = 0;
        _suppressSliderEvent = false;
        UpdatePoseAndTelemetry(0f);
        UpdateWaveformPlayhead();
    }

    private void CmbSpeed_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbSpeed.SelectedItem is ComboBoxItem item && item.Tag is string s &&
            float.TryParse(s, CultureInfo.InvariantCulture, out float spd))
            _playbackSpeed = spd;
    }

    private void TglMute_Click(object sender, RoutedEventArgs e)
    {
        _audioPlayer.Muted = TglMute.IsChecked == true;
        TglMute.Content = _audioPlayer.Muted ? "🔇" : "🔊";
    }

    private void SldVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_audioPlayer != null) _audioPlayer.Volume = (float)SldVolume.Value;
    }

    private void SldTimeline_PreviewMouseDown(object sender, MouseButtonEventArgs e) => _draggingTimeline = true;

    private void SldTimeline_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        _draggingTimeline = false;
        if (_isPlaying && _selectedWav != null)
        {
            float soundStart = _selectedChrEntry?.SoundEvent?.StartTime ?? 0f;
            _audioPlayer.Stop();
            if (_currentTime >= soundStart)
            {
                _audioTriggeredInCycle = true;
                _audioPlayer.PlayFrom(_currentTime - soundStart);
            }
            else _audioTriggeredInCycle = false;
        }
    }

    private void SldTimeline_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderEvent) return;
        _currentTime = (float)SldTimeline.Value;
        UpdatePoseAndTelemetry(_currentTime);
        UpdateWaveformPlayhead();
    }

    private void WaveformCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawWaveform();

    private void WaveformCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        double w = WaveformCanvas.ActualWidth;
        if (w <= 0) return;
        double frac = Math.Clamp(e.GetPosition(WaveformCanvas).X / w, 0.0, 1.0);
        _currentTime = (float)(frac * SldTimeline.Maximum);
        _suppressSliderEvent = true;
        SldTimeline.Value = _currentTime;
        _suppressSliderEvent = false;
        UpdatePoseAndTelemetry(_currentTime);
        UpdateWaveformPlayhead();
        if (_isPlaying && _selectedWav != null)
        {
            float soundStart = _selectedChrEntry?.SoundEvent?.StartTime ?? 0f;
            _audioPlayer.Stop();
            if (_currentTime >= soundStart)
            {
                _audioTriggeredInCycle = true;
                _audioPlayer.PlayFrom(_currentTime - soundStart);
            }
            else _audioTriggeredInCycle = false;
        }
    }

    // ==================== INSPECTOR EDITING ====================

    private void BtnLoadCustomWav_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedChrEntry == null || _pfn3KeyTable == null || _soundPart0 == null || _soundPart1 == null || _soundPack == null) return;
        var dlg = new OpenFileDialog { Title = "Select Custom PCM WAV Audio", Filter = "PCM WAV Audio (*.wav)|*.wav" };
        if (dlg.ShowDialog() != true) return;

        try
        {
            byte[] wavBytes = File.ReadAllBytes(dlg.FileName);
            string baseName = IOPath.GetFileName(dlg.FileName);
            var clip = WavAudioPlayer.ParseWav(wavBytes, baseName);

            // Inject into Sound_Emotion_part0 if name already exists there, otherwise Sound_Emotion_part1
            if (_soundPart0.FindFile(baseName) != null)
            {
                I3PackCodec.ReplaceFileBytes(_soundPart0, baseName, wavBytes, _pfn3KeyTable);
                _dirtySoundPart0 = true;
            }
            else
            {
                I3PackCodec.AddFileBytes(_soundPart1, "Emotion", baseName, wavBytes, _pfn3KeyTable, 0);
                _dirtySoundPart1 = true;
            }

            // Ensure registered in Emotion.RSC
            if (!_emotionRsc.Any(r => r.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase)))
            {
                _emotionRsc.Add(new RscSoundEntry
                {
                    RType = 5,
                    Name = baseName,
                    Path = $@"Sound\Emotion\{baseName}",
                    MinDist = 4.1f,
                    MaxDistOrVol = 1.0f,
                    U1 = 50,
                    U2 = 70
                });
                I3PackCodec.ReplaceFileBytes(_soundPack, "Emotion.RSC", I3PackCodec.WriteRscBytes(_emotionRsc), _pfn3KeyTable);
                _dirtySoundPack = true;
            }

            TxtSoundPath.Text = $"Sound/Emotion/{baseName}";
            TxtSoundDuration.Text = clip.DurationSeconds.ToString("0.####", CultureInfo.InvariantCulture);
            _selectedWav = clip;
            _audioPlayer.LoadClip(clip);
            LblWavDetails.Text = $"Loaded custom WAV: {clip.Name} ({clip.FormatSummary}) — click 'Apply to Emote' to bind.";
            LblAudioBadge.Text = $"🎵 {clip.Name} ({clip.DurationSeconds:F2}s)";
            LblAudioBadge.Foreground = (Brush)FindResource("AccentEmerald");
            RedrawWaveform();
            RefreshPackGrid();
            UpdateDirtyBadge();
            Log($"Staged custom WAV '{baseName}' ({clip.FormatSummary}) into Sound_Emotion + Emotion.RSC.");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"WAV load failed:\n{ex.Message}", "Invalid WAV", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnApplyEmoteChanges_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedChrEntry == null || ActiveChr == null || _pfn3KeyTable == null) return;
        try
        {
            float stateDur = float.Parse(TxtStateDuration.Text.Trim(), CultureInfo.InvariantCulture);
            string animPath = TxtAnimPath.Text.Trim();
            string soundPath = TxtSoundPath.Text.Trim();
            float soundStart = float.TryParse(TxtSoundStart.Text.Trim(), CultureInfo.InvariantCulture, out float ss) ? ss : 0f;
            float soundDur = float.TryParse(TxtSoundDuration.Text.Trim(), CultureInfo.InvariantCulture, out float sd) ? sd : stateDur;

            I3ChrCodec.EditEmote(
                ActiveChr,
                _selectedChrEntry.Name,
                stateDuration: stateDur,
                animPath: animPath,
                soundPath: string.IsNullOrWhiteSpace(soundPath) ? null : soundPath,
                soundStart: soundStart,
                soundDuration: soundDur);

            if (_isFemale) _dirtyFemaleChr = true;
            else _dirtyMaleChr = true;

            if (_emotionPefBytes != null && _selectedPefEntry != null && _scriptPack != null &&
                float.TryParse(TxtPefPlayTime.Text.Trim(), CultureInfo.InvariantCulture, out float pefPt))
            {
                _emotionPefBytes = I3PackCodec.SetPefPlayTime(_emotionPefBytes, _selectedChrEntry.Name, pefPt);
                _pefEmotes = I3PackCodec.ParsePefEmotes(_emotionPefBytes);
                I3PackCodec.ReplaceFileBytes(_scriptPack, "Emotion.Pef", _emotionPefBytes, _pfn3KeyTable);
                _dirtyScriptPack = true;
            }

            _modifiedEmotes.Add(_selectedChrEntry.Name);
            UpdateDirtyBadge();
            string keep = _selectedChrEntry.Name;
            RefreshEmoteList(keep);
            Log($"Applied metadata/audio changes to '{keep}' ({ActiveRigFolder}).");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to apply changes:\n{ex.Message}", "PB Emote Studio", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnAddEmoteDialog_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveChr == null || ActiveApf == null || _selectedApfAnim == null) return;
        string newName = $"Custom_Emote_{ActiveApf.Animations.Count + 1:00}";
        try
        {
            string tmpJson = IOPath.Combine(_gameDir, "_work", "PBEmoteStudio", "_tmp_clone.json");
            Apf3Codec.ExportAnimationToJson(ActiveApf, _selectedApfAnim.ShortName, tmpJson);
            string animPath = $"Chara/{ActiveRigFolder}/Emote/{newName}.i3a";

            if (_isFemale)
            {
                _femaleApf = Apf3Codec.InjectFromJson(_femaleApf!, tmpJson, newPath: animPath.ToLowerInvariant(), addNew: true);
                _dirtyFemaleApf = true;
                _dirtyFemaleChr = true;
            }
            else
            {
                _maleApf = Apf3Codec.InjectFromJson(_maleApf!, tmpJson, newPath: animPath.ToLowerInvariant(), addNew: true);
                _dirtyMaleApf = true;
                _dirtyMaleChr = true;
            }

            I3ChrCodec.AddEmote(ActiveChr, newName, animPath, _selectedApfAnim.Duration, _selectedChrEntry?.SoundEvent?.Path);
            _modifiedEmotes.Add(newName);
            UpdateDirtyBadge();
            RefreshApfStats();
            RefreshEmoteList(newName);
            Log($"Added new Jalur B emote '{newName}' (cloned from '{_selectedApfAnim.ShortName}') to APF3 & I3CHR.");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Add emote failed:\n{ex.Message}", "PB Emote Studio", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ==================== BLENDER & APF3 PIPELINE ====================

    private void BtnExportSkeletonJson_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveRig == null) return;
        var dlg = new SaveFileDialog
        {
            Title = "Save Skeleton JSON for Blender",
            Filter = "JSON (*.json)|*.json",
            FileName = $"{ActiveRig.Name}_skeleton.json"
        };
        if (dlg.ShowDialog() != true) return;
        BlenderBridge.ExportSkeletonJson(ActiveRig, dlg.FileName);
        Log($"Exported skeleton JSON -> {dlg.FileName}");
    }

    private void BtnExportAnimJson_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveApf == null || _selectedApfAnim == null) return;
        var dlg = new SaveFileDialog
        {
            Title = "Export Emote Animation to Blender JSON",
            Filter = "JSON (*.json)|*.json",
            FileName = $"{_selectedApfAnim.ShortName}_{(_isFemale ? "female" : "male")}.json"
        };
        if (dlg.ShowDialog() != true) return;
        Apf3Codec.ExportAnimationToJson(ActiveApf, _selectedApfAnim.ShortName, dlg.FileName);
        Log($"Exported '{_selectedApfAnim.ShortName}' JSON -> {dlg.FileName}");
    }

    private void BtnInjectJsonReplace_Click(object sender, RoutedEventArgs e) => InjectJsonCore(addNew: false);
    private void BtnInjectJsonAddNew_Click(object sender, RoutedEventArgs e) => InjectJsonCore(addNew: true);

    private void InjectJsonCore(bool addNew)
    {
        if (ActiveApf == null || _selectedChrEntry == null) return;
        var dlg = new OpenFileDialog { Title = "Select Exported Blender Emote JSON", Filter = "JSON (*.json)|*.json" };
        if (dlg.ShowDialog() != true) return;

        try
        {
            float zScale = (_isFemale && ChkRetargetFemale.IsChecked == true) ? (0.9904f / 0.9447f) : 1.0f;
            if (!addNew)
            {
                string target = _selectedApfAnim?.ShortName ?? _selectedChrEntry.Name;
                if (_isFemale)
                {
                    _femaleApf = Apf3Codec.InjectFromJson(_femaleApf!, dlg.FileName, replaceName: target, addNew: false, normalizeQuats: true, rootZScale: zScale);
                    _dirtyFemaleApf = true;
                }
                else
                {
                    _maleApf = Apf3Codec.InjectFromJson(_maleApf!, dlg.FileName, replaceName: target, addNew: false, normalizeQuats: true, rootZScale: zScale);
                    _dirtyMaleApf = true;
                }
                _modifiedEmotes.Add(_selectedChrEntry.Name);
                UpdateDirtyBadge();
                RefreshApfStats();
                SelectEmote(_selectedChrEntry.Name);
                Log($"Injected JSON into '{target}' ({ActiveRigFolder}, rootZScale={zScale:F4}).");
            }
            else
            {
                string newName = IOPath.GetFileNameWithoutExtension(dlg.FileName).Replace(' ', '_');
                string animPath = $"Chara/{ActiveRigFolder}/Emote/{newName}.i3a";
                if (_isFemale)
                {
                    _femaleApf = Apf3Codec.InjectFromJson(_femaleApf!, dlg.FileName, newPath: animPath.ToLowerInvariant(), addNew: true, normalizeQuats: true, rootZScale: zScale);
                    _dirtyFemaleApf = true;
                    _dirtyFemaleChr = true;
                }
                else
                {
                    _maleApf = Apf3Codec.InjectFromJson(_maleApf!, dlg.FileName, newPath: animPath.ToLowerInvariant(), addNew: true, normalizeQuats: true, rootZScale: zScale);
                    _dirtyMaleApf = true;
                    _dirtyMaleChr = true;
                }
                var addedAnim = ActiveApf.FindAnimation(newName)!;
                I3ChrCodec.AddEmote(ActiveChr!, newName, animPath, addedAnim.Duration);
                _modifiedEmotes.Add(newName);
                UpdateDirtyBadge();
                RefreshApfStats();
                RefreshEmoteList(newName);
                Log($"Added new Jalur B emote '{newName}' from JSON ({addedAnim.Duration:F2}s).");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"JSON inject failed:\n{ex.Message}", "PB Emote Studio", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnPingBlender_Click(object sender, RoutedEventArgs e)
    {
        LblBlenderStatus.Text = "Pinging 127.0.0.1:9876...";
        var (ok, resp) = await BlenderBridge.SendSocketCommandAsync("get_scene_info", new { });
        if (ok)
        {
            LblBlenderStatus.Text = "Connected to Blender (127.0.0.1:9876)";
            LblBlenderStatus.Foreground = (Brush)FindResource("AccentEmerald");
            Log($"Blender socket OK: {resp}");
        }
        else
        {
            LblBlenderStatus.Text = "Blender socket offline (start Blender addon on :9876)";
            LblBlenderStatus.Foreground = (Brush)FindResource("AccentAmber");
            Log($"Blender ping failed: {resp}");
        }
    }

    private async void BtnSendToBlender_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveRig == null || ActiveApf == null || _selectedApfAnim == null) return;
        string workDir = IOPath.Combine(_gameDir, "_work", "emote_phase1");
        string script = IOPath.Combine(workDir, "build_pb_rig_blender.py");
        if (!File.Exists(script))
        {
            MessageBox.Show($"build_pb_rig_blender.py not found at:\n{script}", "PB Emote Studio", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string skelPath = IOPath.Combine(workDir, $"{ActiveRig.Name}_skeleton.json");
        BlenderBridge.ExportSkeletonJson(ActiveRig, skelPath);
        string animPath = IOPath.Combine(workDir, $"{_selectedApfAnim.ShortName}_live_to_blender.json");
        Apf3Codec.ExportAnimationToJson(ActiveApf, _selectedApfAnim.ShortName, animPath);

        string rigName = $"PB_{ActiveRig.Name}_Rig";
        Log($"Sending '{_selectedApfAnim.ShortName}' + {rigName} to live Blender...");
        var (ok, msg) = await BlenderBridge.SendEmoteToLiveBlenderAsync(script, skelPath, animPath, rigName);
        Log(ok ? $"Blender import response: {msg}" : $"Blender import failed: {msg}");
    }

    private async void BtnPullFromBlender_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveRig == null || ActiveApf == null || _selectedApfAnim == null) return;
        string workDir = IOPath.Combine(_gameDir, "_work", "emote_phase1");
        string script = IOPath.Combine(workDir, "build_pb_rig_blender.py");
        string skelPath = IOPath.Combine(workDir, $"{ActiveRig.Name}_skeleton.json");
        string outJson = IOPath.Combine(workDir, $"{_selectedApfAnim.ShortName}_from_blender.json");
        string rigName = $"PB_{ActiveRig.Name}_Rig";

        Log($"Pulling Action from live Blender '{rigName}'...");
        var (ok, msg) = await BlenderBridge.PullEmoteFromLiveBlenderAsync(script, skelPath, outJson, rigName, _selectedApfAnim.ShortName);
        if (!ok || !File.Exists(outJson))
        {
            Log($"Blender pull failed: {msg}");
            return;
        }

        float zScale = (_isFemale && ChkRetargetFemale.IsChecked == true) ? (0.9904f / 0.9447f) : 1.0f;
        if (_isFemale)
        {
            _femaleApf = Apf3Codec.InjectFromJson(_femaleApf!, outJson, replaceName: _selectedApfAnim.ShortName, normalizeQuats: true, rootZScale: zScale);
            _dirtyFemaleApf = true;
        }
        else
        {
            _maleApf = Apf3Codec.InjectFromJson(_maleApf!, outJson, replaceName: _selectedApfAnim.ShortName, normalizeQuats: true, rootZScale: zScale);
            _dirtyMaleApf = true;
        }
        _modifiedEmotes.Add(_selectedChrEntry!.Name);
        UpdateDirtyBadge();
        RefreshApfStats();
        SelectEmote(_selectedChrEntry.Name);
        Log($"Pulled edited animation from Blender and updated '{_selectedChrEntry.Name}' live in 3D viewport!");
    }

    private void BtnBrowseUpgradeGlb_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Optional DWPose / Mixamo Mocap GLB (for Ring & Little Fingers)",
            Filter = "glTF Binary (*.glb;*.gltf)|*.glb;*.gltf|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
            TxtUpgradeGlbPath.Text = dlg.FileName;
    }

    private void BtnClearUpgradeGlb_Click(object sender, RoutedEventArgs e)
    {
        TxtUpgradeGlbPath.Text = string.Empty;
    }

    private string? ResolveUpgrade63ScriptPath()
    {
        var candidates = new List<string>
        {
            IOPath.Combine(AppContext.BaseDirectory, "Scripts", "upgrade_63track_pb.py")
        };

        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 5 && !string.IsNullOrEmpty(dir); i++)
        {
            candidates.Add(IOPath.Combine(dir, "Scripts", "upgrade_63track_pb.py"));
            dir = Directory.GetParent(dir)?.FullName;
        }

        candidates.Add(IOPath.Combine(_gameDir, "_work", "PBEmoteStudio", "Scripts", "upgrade_63track_pb.py"));
        return candidates.FirstOrDefault(File.Exists);
    }

    private string? ResolveBlenderExePath()
    {
        var directCandidates = new List<string>
        {
            @"D:\Program Files\Blender Foundation\Blender 5.3\blender.exe",
            @"C:\Program Files\Blender Foundation\Blender 5.3\blender.exe"
        };
        foreach (string c in directCandidates)
            if (File.Exists(c)) return c;

        foreach (string root in new[] { @"D:\Program Files\Blender Foundation", @"C:\Program Files\Blender Foundation" })
        {
            if (!Directory.Exists(root)) continue;
            var found = Directory.GetDirectories(root, "Blender*")
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .Select(d => IOPath.Combine(d, "blender.exe"))
                .FirstOrDefault(File.Exists);
            if (!string.IsNullOrEmpty(found)) return found;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string seg in pathEnv.Split(IOPath.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string p = IOPath.Combine(seg.Trim(), "blender.exe");
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
        }

        var dlg = new OpenFileDialog
        {
            Title = "Locate blender.exe (Blender 4.x / 5.x)",
            Filter = "Blender Executable (blender.exe)|blender.exe|All Executables (*.exe)|*.exe"
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunExternalProcessAsync(string fileName, IEnumerable<string> arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in arguments)
            psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        var stdOutTask = proc.StandardOutput.ReadToEndAsync();
        var stdErrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await stdOutTask, await stdErrTask);
    }

    private async void BtnUpgrade63Track_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedChrEntry == null || ActiveApf == null || _selectedApfAnim == null || _maleRig == null)
        {
            MessageBox.Show("Select an emote first before upgrading to 63-track.", "Upgrade 43 → 63-Track", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string? scriptPath = ResolveUpgrade63ScriptPath();
        if (string.IsNullOrEmpty(scriptPath))
        {
            MessageBox.Show("Scripts\\upgrade_63track_pb.py not found next to PBEmoteStudio or in the repository Scripts folder.", "Script Missing", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string? blenderExe = ResolveBlenderExePath();
        if (string.IsNullOrEmpty(blenderExe))
        {
            Log("Upgrade 43 -> 63-Track cancelled: blender.exe not selected.");
            return;
        }

        string glbPath = TxtUpgradeGlbPath.Text.Trim();
        if (!string.IsNullOrEmpty(glbPath) && !File.Exists(glbPath))
        {
            MessageBox.Show($"Selected DWPose .glb file does not exist:\n{glbPath}", "Invalid GLB Path", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        bool upgradeBoth = ChkUpgradeBothRigs.IsChecked == true;
        bool needFemale = (upgradeBoth || _isFemale) && _femaleRig != null && _femaleApf != null;
        string emoteName = _selectedChrEntry.Name;
        string targetShortName = _selectedApfAnim.ShortName;
        int tracksBefore = _selectedApfAnim.Tracks.Count;

        BtnUpgrade63Track.IsEnabled = false;
        LblUpgrade63Status.Text = $"Running Blender 63-track upgrade on '{targetShortName}'...";
        LblUpgrade63Status.Foreground = (Brush)FindResource("AccentAmber");
        Log($"[63-Track Upgrade] Starting '{targetShortName}' (before={tracksBefore} tracks, bothRigs={upgradeBoth}, glb={(string.IsNullOrEmpty(glbPath) ? "none/Middle-curl" : IOPath.GetFileName(glbPath))})...");

        try
        {
            string tempRoot = IOPath.Combine(IOPath.GetTempPath(), "PBEmoteStudio_63Track", $"{targetShortName}_{DateTime.Now:yyyyMMdd_HHmmss}");
            Directory.CreateDirectory(tempRoot);

            string inJsonPath = IOPath.Combine(tempRoot, $"{targetShortName}_in.json");
            string maleSkelPath = IOPath.Combine(tempRoot, "SWAT_Male_skeleton.json");
            string femaleSkelPath = IOPath.Combine(tempRoot, "SWAT_Female_skeleton.json");

            // Prefer Male APF3 as canonical base source when upgrading both rigs
            var sourceApf = (_maleApf != null && _maleApf.FindAnimation(targetShortName) != null) ? _maleApf : ActiveApf;
            Apf3Codec.ExportAnimationToJson(sourceApf, targetShortName, inJsonPath);
            BlenderBridge.ExportSkeletonJson(_maleRig, maleSkelPath);
            if (needFemale)
                BlenderBridge.ExportSkeletonJson(_femaleRig!, femaleSkelPath);

            var procArgs = new List<string>
            {
                "--background", "--factory-startup",
                "--python", scriptPath, "--",
                "--input-json", inJsonPath,
                "--male-skeleton", maleSkelPath,
                "--out-dir", tempRoot,
                "--action-name", targetShortName,
                "--fps", "30",
                "--female-root-z-scale", "1.0484"
            };
            if (needFemale)
            {
                procArgs.Add("--female-skeleton");
                procArgs.Add(femaleSkelPath);
            }
            if (!string.IsNullOrEmpty(glbPath))
            {
                procArgs.Add("--glb");
                procArgs.Add(glbPath);
            }

            var (exitCode, stdOut, stdErr) = await RunExternalProcessAsync(blenderExe, procArgs);
            if (exitCode != 0)
            {
                string errTail = string.IsNullOrWhiteSpace(stdErr) ? stdOut : stdErr;
                if (errTail.Length > 1200) errTail = errTail[^1200..];
                Log($"[63-Track Upgrade] FAILED (exit {exitCode}): {errTail}");
                LblUpgrade63Status.Text = $"Upgrade failed (Blender exit {exitCode}). Check Bones / Log.";
                LblUpgrade63Status.Foreground = (Brush)FindResource("AccentRose");
                MessageBox.Show($"upgrade_63track_pb.py failed (exit {exitCode}):\n\n{errTail}", "63-Track Upgrade Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            string outMaleJson = IOPath.Combine(tempRoot, $"{targetShortName}_63_male.json");
            string outFemaleJson = IOPath.Combine(tempRoot, $"{targetShortName}_63_female.json");
            string outQaJson = IOPath.Combine(tempRoot, $"{targetShortName}_63_qa.json");

            int updatedRigs = 0;
            if ((upgradeBoth || !_isFemale) && _maleApf != null && File.Exists(outMaleJson) && _maleApf.FindAnimation(targetShortName) != null)
            {
                _maleApf = Apf3Codec.InjectFromJson(_maleApf, outMaleJson, replaceName: targetShortName, addNew: false, normalizeQuats: true, rootZScale: 1.0f);
                _dirtyMaleApf = true;
                updatedRigs++;
            }
            if (needFemale && _femaleApf != null && File.Exists(outFemaleJson) && _femaleApf.FindAnimation(targetShortName) != null)
            {
                // Root Z x1.0484 + FK Floor Safety Guard are already baked into outFemaleJson by upgrade_63track_pb.py
                _femaleApf = Apf3Codec.InjectFromJson(_femaleApf, outFemaleJson, replaceName: targetShortName, addNew: false, normalizeQuats: true, rootZScale: 1.0f);
                _dirtyFemaleApf = true;
                updatedRigs++;
            }

            string qaSummary = $"Upgraded '{targetShortName}' ({tracksBefore} -> 63 tracks, {updatedRigs} rig(s)).";
            if (File.Exists(outQaJson))
            {
                try
                {
                    using var qaDoc = JsonDocument.Parse(File.ReadAllText(outQaJson));
                    var root = qaDoc.RootElement;
                    var m = root.GetProperty("male_qa");
                    var sb = new StringBuilder();
                    sb.AppendLine($"Emote: {targetShortName} ({tracksBefore} → {m.GetProperty("track_count").GetInt32()} tracks, {m.GetProperty("key_count").GetInt32()} keys, {m.GetProperty("duration_sec").GetDouble():F4}s)");
                    sb.AppendLine($"Male QA: MIN_TOE_Z={m.GetProperty("min_toe_z_m").GetDouble():F5}m | below0={m.GetProperty("below_zero_count").GetInt32()} | drift={m.GetProperty("root_loop_drift_m").GetDouble():F5}m");
                    sb.AppendLine($"Active Tracks: Spine2={m.GetProperty("spine2_deg").GetDouble():F1}° | Toe L/R={m.GetProperty("l_toe_deg").GetDouble():F1}°/{m.GetProperty("r_toe_deg").GetDouble():F1}° | Clav T={m.GetProperty("l_clavicle_t_mm").GetDouble():F1}/{m.GetProperty("r_clavicle_t_mm").GetDouble():F1}mm");
                    if (root.TryGetProperty("female_qa", out var f))
                        sb.AppendLine($"Female QA: MIN_TOE_Z={f.GetProperty("min_toe_z_m").GetDouble():F5}m | below0={f.GetProperty("below_zero_count").GetInt32()} | floorGuard=+{f.GetProperty("floor_guard_z_offset_m").GetDouble():F5}m");
                    sb.AppendLine($"Staged in memory — click 'Deploy to Custom\\' to write APF3 files.");
                    qaSummary = sb.ToString().Trim();
                }
                catch { }
            }

            _modifiedEmotes.Add(emoteName);
            UpdateDirtyBadge();
            RefreshApfStats();
            SelectEmote(emoteName);

            LblUpgrade63Status.Text = $"Done: '{targetShortName}' upgraded ({tracksBefore} → 63 tracks). Click Deploy to Custom\\ to save.";
            LblUpgrade63Status.Foreground = (Brush)FindResource("AccentEmerald");
            Log($"[63-Track Upgrade] PASS:\n{qaSummary}");
            MessageBox.Show(qaSummary, "63-Track Upgrade Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Log($"[63-Track Upgrade] Exception: {ex.Message}");
            LblUpgrade63Status.Text = $"Error: {ex.Message}";
            LblUpgrade63Status.Foreground = (Brush)FindResource("AccentRose");
            MessageBox.Show($"63-Track upgrade error:\n{ex.Message}", "PB Emote Studio", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            BtnUpgrade63Track.IsEnabled = true;
        }
    }

    // ==================== i3PACK MANAGER ====================

    private I3PackFile? GetSelectedPack() => CmbPackSelector.SelectedIndex switch
    {
        0 => _soundPart0,
        1 => _soundPart1,
        2 => _soundPack,
        3 => _scriptPack,
        _ => null
    };

    private void CmbPackSelector_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshPackGrid();

    private void RefreshPackGrid()
    {
        var pack = GetSelectedPack();
        if (pack == null) return;
        var files = pack.AllFiles.ToList();
        DgPackFiles.ItemsSource = files;
        LblPackSummary.Text = $"{IOPath.GetFileName(pack.SourcePath)} — {files.Count} entries ({files.Sum(f => (long)f.Size) / 1024.0:N1} KB payload)";
    }

    private void BtnPackExtract_Click(object sender, RoutedEventArgs e)
    {
        var pack = GetSelectedPack();
        if (pack == null || _pfn3KeyTable == null || DgPackFiles.SelectedItem is not PackFileEntry fe) return;
        var dlg = new SaveFileDialog { Title = "Extract File from i3Pack", FileName = fe.Name };
        if (dlg.ShowDialog() != true) return;
        byte[] data = I3PackCodec.ExtractFileBytes(pack, fe.Name, _pfn3KeyTable, decrypt: true);
        File.WriteAllBytes(dlg.FileName, data);
        Log($"Extracted '{fe.Name}' ({data.Length:N0} B, decrypted={fe.IsEncrypted}) -> {dlg.FileName}");
    }

    private void BtnPackReplace_Click(object sender, RoutedEventArgs e)
    {
        var pack = GetSelectedPack();
        if (pack == null || _pfn3KeyTable == null || DgPackFiles.SelectedItem is not PackFileEntry fe) return;
        var dlg = new OpenFileDialog { Title = $"Replace '{fe.Name}' inside {IOPath.GetFileName(pack.SourcePath)}" };
        if (dlg.ShowDialog() != true) return;
        byte[] newBytes = File.ReadAllBytes(dlg.FileName);
        I3PackCodec.ReplaceFileBytes(pack, fe.Name, newBytes, _pfn3KeyTable, autoEncrypt: true);
        MarkPackDirty(pack);
        RefreshPackGrid();
        UpdateDirtyBadge();
        Log($"Replaced '{fe.Name}' ({newBytes.Length:N0} B, autoEncrypt={fe.IsEncrypted}) in {IOPath.GetFileName(pack.SourcePath)}.");
    }

    private void BtnPackAdd_Click(object sender, RoutedEventArgs e)
    {
        var pack = GetSelectedPack();
        if (pack == null || _pfn3KeyTable == null) return;
        var leaf = pack.Nodes.FirstOrDefault(n => n.IsPfn3);
        if (leaf == null) return;
        var dlg = new OpenFileDialog { Title = $"Add file into '{leaf.Name}' node", Filter = "WAV / All files (*.*)|*.*" };
        if (dlg.ShowDialog() != true) return;
        string fname = IOPath.GetFileName(dlg.FileName);
        byte[] bytes = File.ReadAllBytes(dlg.FileName);
        I3PackCodec.AddFileBytes(pack, leaf.Name, fname, bytes, _pfn3KeyTable, 0);
        MarkPackDirty(pack);
        RefreshPackGrid();
        UpdateDirtyBadge();
        Log($"Added '{fname}' ({bytes.Length:N0} B) into node '{leaf.Name}' of {IOPath.GetFileName(pack.SourcePath)}.");
    }

    private void MarkPackDirty(I3PackFile pack)
    {
        if (ReferenceEquals(pack, _soundPart0)) _dirtySoundPart0 = true;
        else if (ReferenceEquals(pack, _soundPart1)) _dirtySoundPart1 = true;
        else if (ReferenceEquals(pack, _soundPack)) _dirtySoundPack = true;
        else if (ReferenceEquals(pack, _scriptPack)) _dirtyScriptPack = true;
    }

    private void TryBindEffectForEmote(string emoteName)
    {
        if (_pfn3KeyTable == null) return;
        string customEffectPack = IOPath.Combine(_gameDir, "Custom", "Pack", "Effect_High.i3Pack");
        string baseEffectPack = IOPath.Combine(_gameDir, "Pack", "Effect_High.i3Pack");
        string packPath = File.Exists(customEffectPack) ? customEffectPack : baseEffectPack;
        if (!File.Exists(packPath)) return;

        try
        {
            _effectPack ??= I3PackCodec.ReadPack(packPath, _pfn3KeyTable);
            string? candidate = null;
            if (emoteName.Contains("Cupid", StringComparison.OrdinalIgnoreCase))
                candidate = "H/Emote_Cupid_Dance_FX.i3s";
            else if (emoteName.Contains("Air_Kiss", StringComparison.OrdinalIgnoreCase) || emoteName.Contains("AirKiss", StringComparison.OrdinalIgnoreCase))
                candidate = "H/Emote_Air_Kiss_Heart.i3s";

            if (candidate == null)
            {
                _loadedEffectScene = null;
                _viewportCtrl.SetLoadedEffectScene(null);
                return;
            }

            byte[]? bytes = null;
            if (_pendingEffectI3sBytes != null &&
                string.Equals(_pendingEffectRelPath, candidate, StringComparison.OrdinalIgnoreCase))
            {
                bytes = _pendingEffectI3sBytes;
            }
            else
            {
                try { bytes = I3PackCodec.ExtractFileBytes(_effectPack, candidate, _pfn3KeyTable); }
                catch { bytes = null; }
            }

            if (bytes != null)
            {
                _loadedEffectScene = I3EffectCodec.ParseEffectI3s(bytes, candidate);
                _viewportCtrl.SetLoadedEffectScene(_loadedEffectScene);
                Log($"Bound FX '{candidate}': SGI1={_loadedEffectScene.HasValidSgi1Header}, emitters={_loadedEffectScene.Emitters.Count}");
            }
            else
            {
                _loadedEffectScene = null;
                _viewportCtrl.SetLoadedEffectScene(null);
            }
        }
        catch (Exception ex)
        {
            Log($"Effect bind warning ({emoteName}): {ex.Message}");
        }
    }

    public void ApplyFullCupidLoveEffect(byte[] airKissTemplateBytes)
    {
        byte[] built = I3EffectCodec.BuildFullCupidLoveFxI3s(airKissTemplateBytes);
        var (rt, scene) = I3EffectCodec.VerifyEffectBytes("Emote_Cupid_Dance_FX.i3s", built);
        if (!rt.ExactMatch || !scene.HasValidSgi1Header)
            throw new InvalidDataException($"Full Cupid FX round-trip failed: {rt.Label}");

        _pendingEffectI3sBytes = built;
        _pendingEffectRelPath = "H/Emote_Cupid_Dance_FX.i3s";
        _loadedEffectScene = scene;
        _dirtyEffectPack = true;
        _viewportCtrl.SetLoadedEffectScene(scene);
        Log($"Loaded full Cupid Love FX SGI1 ({scene.Emitters.Count} emitters, {built.Length:N0} B)");
    }

    // ==================== DEPLOY & ROUND-TRIP VERIFICATION ====================

    private void BtnDeployCustom_Click(object sender, RoutedEventArgs e)
    {
        if (_pfn3KeyTable == null) return;
        string customRoot = IOPath.Combine(_gameDir, "Custom");
        var written = new List<string>();
        try
        {
            if (_dirtyMaleApf && _maleApf != null)
            {
                string p = IOPath.Combine(customRoot, "Chara", "SWAT_Male", "Chara_SWAT_Male_Emote.i3AnimPack");
                Apf3Codec.Write(_maleApf, p); written.Add(p); _dirtyMaleApf = false;
            }
            if (_dirtyFemaleApf && _femaleApf != null)
            {
                string p = IOPath.Combine(customRoot, "Chara", "SWAT_Female", "Chara_SWAT_Female_Emote.i3AnimPack");
                Apf3Codec.Write(_femaleApf, p); written.Add(p); _dirtyFemaleApf = false;
            }
            if (_dirtyMaleChr && _maleChr != null)
            {
                string p = IOPath.Combine(customRoot, "Chara", "SWAT_Male", "SWAT_Male_Emote.I3CHR");
                I3ChrCodec.Write(_maleChr, p); written.Add(p); _dirtyMaleChr = false;
            }
            if (_dirtyFemaleChr && _femaleChr != null)
            {
                string p = IOPath.Combine(customRoot, "Chara", "SWAT_Female", "SWAT_Female_Emote.I3CHR");
                I3ChrCodec.Write(_femaleChr, p); written.Add(p); _dirtyFemaleChr = false;
            }
            if (_dirtySoundPart0 && _soundPart0 != null)
            {
                string p = IOPath.Combine(customRoot, "Pack", "Sound_Emotion_part0.i3Pack");
                I3PackCodec.WritePack(_soundPart0, p, _pfn3KeyTable); written.Add(p); _dirtySoundPart0 = false;
            }
            if (_dirtySoundPart1 && _soundPart1 != null)
            {
                string p = IOPath.Combine(customRoot, "Pack", "Sound_Emotion_part1.i3Pack");
                I3PackCodec.WritePack(_soundPart1, p, _pfn3KeyTable); written.Add(p); _dirtySoundPart1 = false;
            }
            if (_dirtySoundPack && _soundPack != null)
            {
                string p = IOPath.Combine(customRoot, "Pack", "Sound.i3Pack");
                I3PackCodec.WritePack(_soundPack, p, _pfn3KeyTable); written.Add(p); _dirtySoundPack = false;
            }
            if (_dirtyScriptPack && _scriptPack != null)
            {
                string p = IOPath.Combine(customRoot, "Pack", "Script.i3Pack");
                I3PackCodec.WritePack(_scriptPack, p, _pfn3KeyTable); written.Add(p); _dirtyScriptPack = false;
            }
            if (_dirtyEffectPack && _pendingEffectI3sBytes != null)
            {
                string effPath = IOPath.Combine(customRoot, "Pack", "Effect_High.i3Pack");
                if (_effectPack == null)
                {
                    string srcEff = File.Exists(effPath) ? effPath : IOPath.Combine(_gameDir, "Pack", "Effect_High.i3Pack");
                    _effectPack = I3PackCodec.ReadPack(srcEff, _pfn3KeyTable);
                }
                string fileName = IOPath.GetFileName(string.IsNullOrWhiteSpace(_pendingEffectRelPath)
                    ? "Emote_Cupid_Dance_FX.i3s"
                    : _pendingEffectRelPath!);
                if (_effectPack.FindFile(fileName) != null)
                    I3PackCodec.ReplaceFileBytes(_effectPack, fileName, _pendingEffectI3sBytes, _pfn3KeyTable, autoEncrypt: false);
                else
                    I3PackCodec.AddFileBytes(_effectPack, "H", fileName, _pendingEffectI3sBytes, _pfn3KeyTable, 0);
                I3PackCodec.WritePack(_effectPack, effPath, _pfn3KeyTable);
                written.Add(effPath);
                _dirtyEffectPack = false;
            }

            UpdateDirtyBadge();
            if (written.Count == 0)
            {
                MessageBox.Show("No modified files pending deployment.\nEdit an emote, inject a Blender JSON, or load a custom WAV first.", "Deploy to Custom\\", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                Log($"Deployed {written.Count} file(s) to {customRoot}:");
                foreach (var w in written) Log($"  -> {w}");
                MessageBox.Show($"Deployed {written.Count} modified file(s) to Custom\\:\n\n" + string.Join("\n", written), "Deploy Complete", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Deploy failed:\n{ex.Message}", "Deploy Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnVerifyRoundTrips_Click(object sender, RoutedEventArgs e)
    {
        if (_pfn3KeyTable == null) return;
        try
        {
            string ResolveRtPath(params string[] relParts)
            {
                string customPath = IOPath.Combine(new[] { _gameDir, "Custom" }.Concat(relParts).ToArray());
                return File.Exists(customPath) ? customPath : IOPath.Combine(new[] { _gameDir }.Concat(relParts).ToArray());
            }

            var results = new List<RoundTripResult>
            {
                Apf3Codec.VerifyRoundTrip(ResolveRtPath("Chara", "SWAT_Male", "Chara_SWAT_Male_Emote.i3AnimPack")),
                Apf3Codec.VerifyRoundTrip(ResolveRtPath("Chara", "SWAT_Female", "Chara_SWAT_Female_Emote.i3AnimPack")),
                I3ChrCodec.VerifyRoundTrip(ResolveRtPath("Chara", "SWAT_Male", "SWAT_Male_Emote.I3CHR")),
                I3ChrCodec.VerifyRoundTrip(ResolveRtPath("Chara", "SWAT_Female", "SWAT_Female_Emote.I3CHR")),
                I3PackCodec.VerifyPackRoundTrip(ResolveRtPath("Pack", "Sound_Emotion_part0.i3Pack"), _pfn3KeyTable),
                I3PackCodec.VerifyPackRoundTrip(ResolveRtPath("Pack", "Sound_Emotion_part1.i3Pack"), _pfn3KeyTable),
                I3PackCodec.VerifyPackRoundTrip(ResolveRtPath("Pack", "Sound.i3Pack"), _pfn3KeyTable),
                I3PackCodec.VerifyPackRoundTrip(ResolveRtPath("Pack", "Script.i3Pack"), _pfn3KeyTable)
            };

            byte[] rscOrig = I3PackCodec.ExtractFileBytes(_soundPack!, "Emotion.RSC", _pfn3KeyTable);
            byte[] rscRebuilt = I3PackCodec.WriteRscBytes(I3PackCodec.ReadRscBytes(rscOrig));
            results.Add(Apf3Codec.CompareBytes("Emotion.RSC", rscOrig, rscRebuilt));

            var lines = new List<string>();
            int passed = 0;
            foreach (var r in results)
            {
                if (r.ExactMatch) passed++;
                string line = $"{(r.ExactMatch ? "PASS" : "FAIL")} | {r.Label,-36} | {r.OriginalSize,10:N0} B | SHA256={r.OriginalSha256[..16]}...";
                lines.Add(line);
                Log(line);
            }
            MessageBox.Show($"SHA-256 Byte-Exact Round-Trip Verification: {passed}/{results.Count} PASSED\n\n" + string.Join("\n", lines),
                "C# Codec Verification", MessageBoxButton.OK, passed == results.Count ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Verification error:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
