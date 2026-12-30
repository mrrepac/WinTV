using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using VlcPlayer = WinTV.PlayerController;

namespace WinTV;

public partial class MainWindow : Window
{
    const string FavGroup = "★ Избранное";
    const string AllGroup = "Все каналы";

    readonly Settings _s = Settings.Load();
    static readonly Playlist NoPlaylist = new();
    /// <summary>Активный плейлист: его адрес, избранное, скрытые группы и история.</summary>
    Playlist Pl => _s.Active ?? NoPlaylist;
    readonly HttpClient _http;
    CancellationTokenSource? _loadCts;
    bool _closing, _loading;
    string? _playlistError, _playlistWarning, _epgMessage;
    string _status = "";
    bool _suppressGroupChange;
    LibVLC? _vlc;
    VlcPlayer? _player;

    List<Channel> _all = new();
    List<Channel> _view = new();
    /// <summary>Каналы без скрытых групп (или все, если скрытые сейчас показаны).</summary>
    List<Channel> _visible = new();
    bool _showHidden, _muted;
    bool _sidebarVisible = true, _updatingVolumeUi, _isLoaded;
    readonly DispatcherTimer _controlsTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    Channel? _current, _previous, _epgChannel;
    ReleaseInfo? _availableUpdate;
    Programme? _archive;
    string _archiveMode = "";
    bool _isFallback;
    readonly StreamRecovery _recovery = new();
    Dictionary<Gesture, string> _keymap;

    readonly DispatcherTimer _minuteTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    readonly DispatcherTimer _osdTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    readonly DispatcherTimer _volumeTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    readonly DispatcherTimer _numberTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    readonly DispatcherTimer _tickTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer _cursorTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
    Point _lastMouse;
    string _numberBuffer = "";

    bool _fullscreen, _fsListShown;
    WindowState _prevState;

    public MainWindow()
    {
        InitializeComponent();
        Title = Settings.IsPreview ? $"WinTV {Updater.CurrentVersion} Preview" : "WinTV";
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        LayoutRoot.SizeChanged += (_, _) => ArrangePanels();
        EpgPanel.IsVisibleChanged += (_, _) => ArrangePanels();
        Overlay.SizeChanged += (_, _) => ArrangeControls();
        PlayPauseBtn.IsEnabled = false;
        _sidebarVisible = _s.SidebarVisible;
        Topmost = _s.AlwaysOnTop;
        DarkTitleBar.Apply(this);
        _keymap = Hotkeys.BuildMap(_s);
        _http = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
        { Timeout = TimeSpan.FromMinutes(3) };
        ApplyUserAgent();

        _minuteTimer.Tick += (_, _) => { UpdateNowAll(); if (Osd.Visibility == Visibility.Visible) FillOsd(); };
        _osdTimer.Tick += (_, _) => { _osdTimer.Stop(); Osd.Visibility = Visibility.Collapsed; };
        _volumeTimer.Tick += (_, _) => { _volumeTimer.Stop(); VolumeBox.Visibility = Visibility.Collapsed; };
        _numberTimer.Tick += (_, _) => { _numberTimer.Stop(); JumpToNumber(); };
        _tickTimer.Tick += (_, _) => { CheckStream(); _player?.Refresh(); if (Osd.Visibility == Visibility.Visible) FillOsd(); };
        _cursorTimer.Tick += (_, _) => { _cursorTimer.Stop(); if (_fullscreen && !_fsListShown) Overlay.Cursor = Cursors.None; };
        _controlsTimer.Tick += (_, _) =>
        {
            if (!PlayerControls.IsMouseOver && !ControlVolumeSlider.IsMouseCaptureWithin && !SideVolumeSlider.IsMouseCaptureWithin)
            {
                _controlsTimer.Stop();
                PlayerControls.Visibility = Visibility.Collapsed;
            }
        };
        _minuteTimer.Start();
        _tickTimer.Start();

        // Overlay живёт в отдельном окне LibVLCSharp, которое не передаёт клавиши главному.
        // После щелчка по кнопкам и ползунку панели управления возвращаем фокус, чтобы работали горячие клавиши.
        Overlay.PreviewMouseLeftButtonUp += (_, _) =>
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (IsVisible) Activate(); });

        Loaded += (_, _) => { _isLoaded = true; UpdateVolumeUi(); UpdatePinBtn(); SetSidebarVisible(_sidebarVisible, initial: true); };
        ContentRendered += OnLoaded;
        Closing += OnClosing;
        Closed += (_, _) => { if (_player != null) _ = _player.CloseAsync(); };
        PreviewKeyDown += OnKey;
    }

    // ---------- Запуск и загрузка ----------

    async void OnLoaded(object? sender, EventArgs e)
    {
        ContentRendered -= OnLoaded;
        SetStatus("Запуск плеера…");
        // Первая инициализация LibVLC (сканирование плагинов) занимает секунды — не держим UI.
        _vlc = await Task.Run(() =>
        {
            Core.Initialize();
            var vlc = new LibVLC("--no-video-title-show");
            vlc.Log += (_, args) =>
            {
                if (args.Level == LogLevel.Error) AppLog.Write("VLC: " + args.Message);
            };
            return vlc;
        });
        if (_closing) { var unused = _vlc; _ = Task.Run(() => unused.Dispose()); _vlc = null; return; }
        _player = await Task.Run(() => new VlcPlayer(_vlc));
        if (_closing) { _ = _player.CloseAsync(); return; }
        _player.Failed += () => Dispatcher.BeginInvoke(() =>
        {
            KeepAwake.Set(false);
            if (!_closing) ShowCenter("Плеер не отвечает. Закройте и откройте WinTV. Подробности в журнале ошибок.");
        });
        _player.Rejected += () => PostPlayerEvent(() => OnStreamFailed("VLC отклонил поток"));
        _player.StateChanged += () => PostPlayerEvent(UpdatePlayPauseBtn);
        _player.Native.Playing += (_, _) => PostPlayerEvent(() => { OnPlaying(); UpdatePlayPauseBtn(); UpdateControlsInfo(); });
        _player.Native.Buffering += (_, a) => PostPlayerEvent(() =>
        {
            if (!_recovery.AcceptEvents || _recovery.IsPaused) return;
            _recovery.Buffering(a.Cache >= 100, Environment.TickCount64);
            if (a.Cache < 100) ShowCenter($"Буферизация {a.Cache:0}%"); else HideCenter();
        });
        _player.Native.Paused += (_, _) => PostPlayerEvent(() => { _recovery.Pause(Environment.TickCount64); KeepAwake.Set(false); UpdatePlayPauseBtn(); });
        _player.Native.Stopped += (_, _) => PostPlayerEvent(() => { KeepAwake.Set(false); UpdatePlayPauseBtn(); });
        _player.Native.EncounteredError += (_, _) => PostPlayerEvent(() => OnStreamFailed("Ошибка потока"));
        _player.Native.EndReached += (_, _) => PostPlayerEvent(OnStreamEnded);
        Video.MediaPlayer = _player.Native;

        if (_s.Active == null && IsEnabled) OpenSettings();
        Topmost = _s.AlwaysOnTop;
        UpdatePinBtn();
        UpdatePlaylistButton();
        if (!Settings.IsPreview) _ = CheckForUpdateAsync();
        UpdateVolumeUi();
        UpdatePlayPauseBtn();
        await LoadAllAsync(autoplay: true);
    }

    // Never call native VLC functions from its callbacks, or dispatch stale events after a switch.
    void PostPlayerEvent(Action action)
    {
        var player = _player;
        if (_closing || player == null || player.IgnoreEvents || Dispatcher.HasShutdownStarted) return;
        int generation = player.ActiveGeneration;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_closing && !player.IgnoreEvents && generation == player.Generation) action();
        });
    }

    void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;
        _loadCts?.Cancel();
        _recovery.Reset();
        KeepAwake.Set(false);
        foreach (var timer in new[] { _minuteTimer, _osdTimer, _volumeTimer, _numberTimer, _tickTimer, _cursorTimer, _controlsTimer }) timer.Stop();
        AppLog.Write("Application closing");
        _s.Save();
    }

    async Task LoadAllAsync(bool autoplay, bool forceRefresh = false)
    {
        if (_closing || _player == null) return;
        if (_s.Active == null)
        {
            SetStatus("Плейлист не добавлен");
            UpdateIdlePanel();
            return;
        }
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;
        var playlist = Pl;
        _loading = true;
        _playlistError = null;
        _playlistWarning = null;
        UpdateIdlePanel();
        SetStatus(forceRefresh ? "Обновление плейлиста…" : "Открываем плейлист…");
        List<Channel> channels;
        string? epgUrl, warning;
        try
        {
            (channels, epgUrl, warning) = await PlaylistLoader.LoadAsync(
                playlist.Url, playlist.CacheFile, _http, ct, forceRefresh, cached =>
                {
                    if (ct.IsCancellationRequested || playlist != Pl || _all.Count != 0) return;
                    ApplyChannels(cached, autoplay);
                    autoplay = false;
                    _epgMessage = "Обновление плейлиста…";
                    SetStatus($"Каналов: {_visible.Count} · обновление плейлиста…");
                });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            AppLog.Error("Playlist/EPG loading", ex);
            if (ct.IsCancellationRequested || playlist != Pl) return;
            _loading = false;
            _playlistError = ex switch
            {
                InvalidDataException => ex.Message,
                OperationCanceledException => "Сервер не ответил за 20 секунд.",
                HttpRequestException { StatusCode: { } code } => $"Сервер вернул ошибку {(int)code}. Проверьте ссылку и доступ.",
                _ => "Проверьте подключение к сети и ссылку в настройках."
            };
            SetStatus("Не удалось обновить плейлист. " + _playlistError);
            UpdateIdlePanel();
            if (_all.Count > 0) ShowToast("Не удалось обновить плейлист");
            return;
        }
        if (ct.IsCancellationRequested || playlist != Pl) return;
        _loading = false;
        _playlistWarning = warning;
        _epgMessage = null;
        if (channels != _all) ApplyChannels(channels, autoplay);
        SetStatus($"Каналов: {_visible.Count}");
        _ = LoadEpgAsync(string.IsNullOrWhiteSpace(playlist.EpgUrl) ? epgUrl : playlist.EpgUrl, channels, ct);
    }

    void ApplyChannels(List<Channel> channels, bool autoplay)
    {
        foreach (var c in channels) c.IsFavorite = Pl.Favorites.Contains(c.Key);
        var oldChannel = _current;
        var oldKey = _current?.Key;
        var hadSearchFocus = SearchBox.IsKeyboardFocusWithin;
        if (_current != null) _current.IsPlaying = false;
        var previousKey = _previous?.Key;
        _all = channels;
        _previous = channels.FirstOrDefault(c => c.Key == previousKey);
        _epgChannel = null;
        EpgList.ItemsSource = null;
        EpgPanel.Visibility = Visibility.Collapsed;
        _current = null;
        RebuildGroups();

        var lastKey = oldKey ?? (_s.NoHistory ? null : Pl.LastChannel);
        var last = lastKey == null ? null : _visible.FirstOrDefault(c => c.Key == lastKey && c.Url == oldChannel?.Url)
            ?? _visible.FirstOrDefault(c => c.Key == lastKey);
        if (last != null)
        {
            if (autoplay && !_view.Contains(last)) SelectGroup(AllGroup);
            if (oldChannel?.Url == last.Url && !_recovery.CanReselect)
            {
                _current = last;
                last.IsPlaying = true;
                UpdateControlsInfo();
            }
            else if (autoplay || oldKey != null) Play(last);
            if (_view.Contains(last))
            {
                ChannelList.SelectedItem = last;
                ChannelList.ScrollIntoView(last);
            }
        }
        else if (oldKey != null) StopPlayback();
        UpdateIdlePanel();
        if (!hadSearchFocus && (autoplay || IsKeyboardFocused) && ChannelsPanel.IsVisible) FocusList(ChannelList);
    }

    async Task LoadEpgAsync(string? url, List<Channel> channels, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            _epgMessage = "Укажите ссылку на XMLTV в настройках плейлиста";
            if (EpgPanel.IsVisible) ShowEpg(_epgChannel);
            return;
        }
        var count = _visible.Count;
        var file = Epg.CacheFile(url);
        bool haveGuide = false;
        try
        {
            if (File.Exists(file))
            {
                _epgMessage = "Чтение программы с диска…";
                SetStatus($"Каналов: {count} · чтение программы с диска…");
                try
                {
                    await ReadGuideAsync(file, channels, ct);
                    haveGuide = true;
                    if (Epg.IsFresh(file)) return;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or System.Xml.XmlException)
                {
                    AppLog.Error("EPG cache", ex);
                }
            }

            ct.ThrowIfCancellationRequested();
            if (!haveGuide) _epgMessage = "Загрузка программы передач…";
            SetStatus($"Каналов: {count} · обновление программы с сервера…");
            await Epg.EnsureFileAsync(url, _http, ct, forceRefresh: true);
            await ReadGuideAsync(file, channels, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || channels != _all) return;
            AppLog.Error("EPG loading", ex);
            if (haveGuide)
            {
                SetStatus($"Каналов: {count} · программа с диска, обновление не удалось");
                return;
            }
            _epgMessage = "Не удалось загрузить программу. Проверьте ссылку на XMLTV в настройках.";
            SetStatus($"Каналов: {count} · программа не загрузилась");
            if (EpgPanel.IsVisible) ShowEpg(_epgChannel);
        }
    }

    async Task ReadGuideAsync(string file, List<Channel> channels, CancellationToken ct)
    {
        var map = await Task.Run(() => Epg.Load(file, channels, ct), ct);
        ct.ThrowIfCancellationRequested();
        if (channels != _all) return;
        foreach (var ch in channels) ch.Programmes = map.GetValueOrDefault(ch);
        _epgMessage = null;
        UpdateNowAll();
        SetStatus($"Каналов: {_visible.Count} · с программой: {_visible.Count(map.ContainsKey)}");
        if (EpgPanel.IsVisible) ShowEpg(_epgChannel);
        if (Osd.Visibility == Visibility.Visible) FillOsd();
    }

    void RebuildGroups()
    {
        var hidden = Pl.HiddenGroups;
        _visible = _showHidden || hidden.Count == 0
            ? _all
            : _all.Where(c => !hidden.Contains(c.Group)).ToList();
        var groups = new List<GroupItem>
        {
            new(FavGroup, _visible.Count(c => c.IsFavorite)),
            new(AllGroup, _visible.Count),
        };
        groups.AddRange(_visible.GroupBy(c => c.Group).Select(g => new GroupItem(g.Key, g.Count())));
        var keepGroup = (GroupList.SelectedItem as GroupItem)?.Name ?? (_s.NoHistory ? null : Pl.LastGroup);
        _suppressGroupChange = true;
        GroupList.ItemsSource = groups;
        GroupList.SelectedItem = groups.FirstOrDefault(g => g.Name == keepGroup) ?? groups[1];
        _suppressGroupChange = false;
        if (_current != null && !_visible.Contains(_current)) StopPlayback();
        if (_previous != null && !_visible.Contains(_previous)) _previous = null;
        if (_epgChannel != null && !_visible.Contains(_epgChannel))
        {
            EpgPanel.Visibility = Visibility.Collapsed;
            _epgChannel = null;
            EpgList.ItemsSource = null;
        }
        ApplyFilter();
        UpdateIdlePanel();
    }

    void ToggleHiddenGroups()
    {
        if (Pl.HiddenGroups.Count == 0) { ShowToast("Скрытых групп нет"); return; }
        if (!_showHidden && !Pin.Ask(this, _s.HiddenPinHash)) return;
        _showHidden = !_showHidden;
        RebuildGroups();
        SetStatus($"Каналов: {_visible.Count}");
        ShowToast(_showHidden ? "Скрытые группы показаны" : "Скрытые группы спрятаны");
    }

    void UpdateNowAll()
    {
        var now = DateTime.Now;
        foreach (var c in _all) c.UpdateNow(now);
        UpdateControlsInfo();
    }

    void SetStatus(string text)
    {
        _status = text;
        UpdateStatus();
    }

    void UpdateStatus()
    {
        string text = _playlistWarning == null ? _status : $"{_playlistWarning} · {_status}";
        StatusText.Text = string.IsNullOrWhiteSpace(SearchBox.Text) ? text : $"Найдено: {_view.Count} · {text}";
    }

    void UpdateIdlePanel()
    {
        IdlePanel.Visibility = _current == null ? Visibility.Visible : Visibility.Collapsed;
        if (_current != null) return;
        var (title, hint, action) = _s.Active == null
            ? ("Добавьте плейлист", "Понадобится ссылка M3U или M3U8 от вашего провайдера.", "Открыть настройки")
            : _loading && _all.Count == 0 ? ("Открываем плейлист…", Pl.Name, "")
            : _playlistError != null && _all.Count == 0 ? ("Плейлист недоступен", _playlistError, "Повторить")
            : _visible.Count == 0 ? ("Все группы скрыты", "Чтобы увидеть каналы, откройте скрытые группы.", "Показать группы")
            : ("Выберите канал", "Нажмите на канал в списке или введите его номер.", "Найти канал");
        IdleTitle.Text = title;
        IdleHint.Text = hint;
        IdleAction.Content = action;
        IdleAction.Visibility = action.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void IdleAction_Click(object sender, RoutedEventArgs e)
    {
        Activate();
        if (_s.Active == null) Settings_Click(sender, e);
        else if (_all.Count == 0) Reload_Click(sender, e);
        else if (_visible.Count == 0) ToggleHiddenGroups();
        else FocusSearch();
    }

    void FocusSearch()
    {
        if (_fullscreen) ToggleFullscreen();
        EpgPanel.Visibility = Visibility.Collapsed;
        if (!_sidebarVisible) SetSidebarVisible(true);
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    void EmptyAction_Click(object sender, RoutedEventArgs e)
    {
        if (SearchBox.Text.Trim().Length > 0) ClearSearch_Click(sender, e);
        else SelectGroup(AllGroup);
    }

    // ---------- Списки ----------

    void GroupList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressGroupChange || GroupList.SelectedItem is not GroupItem g) return;
        Pl.LastGroup = _s.NoHistory ? null : g.Name;
        if (SearchBox.Text.Length > 0) SearchBox.Clear();
        else ApplyFilter();
    }

    void SelectGroup(string name)
    {
        var g = (GroupList.ItemsSource as IEnumerable<GroupItem>)?.FirstOrDefault(x => x.Name == name);
        if (g != null) GroupList.SelectedItem = g;
    }

    void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ClearSearch.Visibility = SearchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyFilter();
    }

    void ApplyFilter()
    {
        var q = SearchBox.Text.Trim();
        var g = (GroupList.SelectedItem as GroupItem)?.Name ?? AllGroup;
        IEnumerable<Channel> src =
            q.Length > 0 ? _visible.Where(c => c.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            : g == FavGroup ? _visible.Where(c => c.IsFavorite)
            : g == AllGroup ? _visible
            : _visible.Where(c => c.Group == g);
        _view = src.ToList();
        UpdateStatus();
        bool empty = _view.Count == 0 && _visible.Count > 0;
        EmptyList.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ChannelList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        EmptyTitle.Text = q.Length > 0 ? "Ничего не найдено" : "В избранном пока пусто";
        EmptyHint.Text = q.Length > 0 ? "Попробуйте другое название канала." : "Нажмите звёздочку рядом с названием канала.";
        EmptyAction.Content = q.Length > 0 ? "Сбросить поиск" : "Все каналы";
        FsEmpty.Text = empty ? EmptyTitle.Text : "";
        ChannelList.ItemsSource = _view;
        FsChannels.ItemsSource = _view;
        FsGroup.Text = q.Length > 0 ? $"Поиск: {q}" : g;
        if (_current != null && _view.Contains(_current))
        {
            ChannelList.SelectedItem = _current;
            ChannelList.ScrollIntoView(_current);
        }
    }

    void ChannelList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(ChannelList, e.OriginalSource as DependencyObject) is not ListBoxItem item
            || item.DataContext is not Channel ch) return;
        if ((e.OriginalSource as FrameworkElement)?.Tag as string == "fav") ToggleFavorite(ch);
        else if (ch != _current || _archive != null || _recovery.CanReselect) Play(ch);
    }

    void FavMenu_Click(object sender, RoutedEventArgs e)
    {
        if (ChannelList.SelectedItem is Channel ch) ToggleFavorite(ch);
    }

    void EpgMenu_Click(object sender, RoutedEventArgs e) => ShowEpg(ChannelList.SelectedItem as Channel);

    void EpgButton_Click(object sender, RoutedEventArgs e) => ToggleEpg();

    void EpgClose_Click(object sender, RoutedEventArgs e) => EpgPanel.Visibility = Visibility.Collapsed;

    void ToggleFavorite(Channel ch)
    {
        ch.IsFavorite = !ch.IsFavorite;
        if (ch.IsFavorite) Pl.Favorites.Add(ch.Key); else Pl.Favorites.Remove(ch.Key);
        _s.Save();
        if (GroupList.ItemsSource is List<GroupItem> groups)
        {
            var sel = GroupList.SelectedItem as GroupItem;
            groups[0] = new GroupItem(FavGroup, _visible.Count(c => c.IsFavorite));
            _suppressGroupChange = true;
            GroupList.Items.Refresh();
            GroupList.SelectedItem = sel?.Name == FavGroup ? groups[0] : sel;
            _suppressGroupChange = false;
        }
        if ((GroupList.SelectedItem as GroupItem)?.Name == FavGroup) ApplyFilter();
    }

    static void FocusList(ListBox lb)
    {
        var item = lb.SelectedItem ?? (lb.Items.Count > 0 ? lb.Items[0] : null);
        if (item == null) { lb.Focus(); return; }
        lb.SelectedItem = item;
        lb.ScrollIntoView(item);
        lb.UpdateLayout();
        if (lb.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem c) c.Focus(); else lb.Focus();
    }

    // ---------- Воспроизведение ----------

    void Play(Channel ch, Programme? archive = null, string? mode = null, bool fallback = false)
    {
        if (_closing || _player == null || _vlc == null) return;
        if (_current != null && _current != ch) { _previous = _current; _current.IsPlaying = false; }
        _current = ch;
        ch.IsPlaying = true;
        UpdateIdlePanel();
        _archive = archive;
        _isFallback = fallback;
        _recovery.Reset();

        var url = ch.Url;
        if (archive != null)
        {
            _archiveMode = mode ?? (_s.CatchupMode == "auto" ? _s.CatchupDetected ?? "flussonic" : _s.CatchupMode);
            url = Catchup.Build(ch, archive, _archiveMode);
        }
        StartMedia(url);

        Pl.LastChannel = _s.NoHistory ? null : ch.Key;
        UpdateControlsInfo();
        // При отключённой истории смена канала не меняет настройки.
        if (!_s.NoHistory) _s.Save();
        ShowOsd();
    }

    void StartMedia(string url)
    {
        if (_closing) return;
        if (_player!.IsFaulted)
        {
            ShowCenter("Плеер не отвечает. Закройте и откройте WinTV. Подробности в журнале ошибок.");
            return;
        }
        _recovery.Begin(Environment.TickCount64);
        _player.PlayUrl(url, _s.NetworkCaching, _s.UserAgent, _muted, _s.Volume);
        ShowCenter("Загрузка…");
    }

    void OnPlaying()
    {
        if (_closing || !_recovery.AcceptEvents) return;
        _recovery.Playing(Environment.TickCount64);
        _player?.Refresh();
        KeepAwake.Set(true);
        if (_player != null) { _player.Mute = _muted; _player.Volume = _s.Volume; }
        HideCenter();
        if (_archive != null && _s.CatchupMode == "auto" && _s.CatchupDetected != _archiveMode)
        {
            _s.CatchupDetected = _archiveMode;
            _s.Save();
        }
    }

    void CheckStream()
    {
        if (_closing || _current == null || _player?.IsFaulted != false) return;
        long now = Environment.TickCount64;
        if (_recovery.LoadExpired(now)) OnStreamFailed("Истекло время загрузки");
        else if (_recovery.RetryDue(now)) StartMedia(_current.Url);
    }

    void OnStreamFailed(string reason)
    {
        KeepAwake.Set(false);
        if (_closing || _current == null || _player?.IsFaulted == true) return;
        if (!_recovery.AcceptEvents) return;
        _recovery.Fail(_archive == null, Environment.TickCount64);
        AppLog.Write($"Stream failure: {reason}; retries={_recovery.Retries}");
        _ = _player!.StopAsync();
        if (_archive != null)
        {
            if (_s.CatchupMode == "auto" && _current.CatchupSource.Length == 0 && !_isFallback)
            {
                Play(_current, _archive, _archiveMode == "flussonic" ? "append" : "flussonic", fallback: true);
                return;
            }
            ShowCenter("Архив недоступен");
            return;
        }
        ShowCenter(_recovery.WaitingToRetry
            ? $"{reason}. Переподключение… ({_recovery.Retries}/{StreamRecovery.MaxRetries})"
            : $"{reason}. Выберите канал ещё раз для повтора.");
    }

    void OnStreamEnded()
    {
        KeepAwake.Set(false);
        if (!_recovery.AcceptEvents) return;
        if (_archive == null) OnStreamFailed("Эфир прервался");
        else { _recovery.Finish(); ShowCenter("Запись закончилась"); }
    }

    void Step(int delta)
    {
        var list = _view;
        if (list.Count == 0) return;
        int i = _current == null ? -1 : list.IndexOf(_current);
        i = i < 0 ? (delta > 0 ? 0 : list.Count - 1) : ((i + delta) % list.Count + list.Count) % list.Count;
        var ch = list[i];
        ChannelList.SelectedItem = ch;
        ChannelList.ScrollIntoView(ch);
        Play(ch);
    }

    void JumpToNumber()
    {
        var n = int.TryParse(_numberBuffer, out var v) ? v : 0;
        _numberBuffer = "";
        HideCenter();
        var ch = _visible.FirstOrDefault(c => c.Number == n);
        if (ch == null) { ShowToast($"Канал {n} не найден"); return; }
        if (!_view.Contains(ch)) { SearchBox.Text = ""; SelectGroup(AllGroup); }
        ChannelList.SelectedItem = ch;
        ChannelList.ScrollIntoView(ch);
        Play(ch);
    }

    void ChangeVolume(int delta)
    {
        if (_player == null) return;
        _s.Volume = Math.Clamp(_s.Volume + delta, 0, 150);
        _muted = false;
        _player.Volume = _s.Volume;
        _player.Mute = false;
        UpdateVolumeUi();
        ShowToast($"🔊 {_s.Volume}%");
    }

    void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isLoaded || _updatingVolumeUi) return;
        if (sender is Slider slider)
        {
            int vol = (int)Math.Round(slider.Value);
            _s.Volume = vol;
            if (_player != null)
            {
                _player.Volume = vol;
                if (_muted && vol > 0)
                {
                    _muted = false;
                    _player.Mute = false;
                }
            }
            UpdateVolumeUi();
        }
    }

    void UpdateVolumeUi()
    {
        if (ControlVolumeSlider == null || SideVolumeSlider == null ||
            ControlVolumeText == null || SideVolumeText == null ||
            ControlMuteBtn == null || SideMuteBtn == null)
            return;

        _updatingVolumeUi = true;
        try
        {
            var vol = _s.Volume;
            ControlVolumeSlider.Value = vol;
            SideVolumeSlider.Value = vol;
            var text = $"{vol}%";
            ControlVolumeText.Text = text;
            SideVolumeText.Text = text;

            var icon = _muted || vol == 0 ? "\uE74F" : (vol < 50 ? "\uE993" : "\uE995");
            SideMuteBtn.ToolTip = ControlMuteBtn.ToolTip = _muted || vol == 0 ? "Включить звук" : "Выключить звук";
            ControlMuteBtn.Content = icon;
            SideMuteBtn.Content = icon;
            ControlVolumeSlider.Opacity = _muted ? 0.5 : 1.0;
            SideVolumeSlider.Opacity = _muted ? 0.5 : 1.0;
        }
        finally
        {
            _updatingVolumeUi = false;
        }
    }

    void MuteBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_player == null) return;
        if (_s.Volume == 0) { ChangeVolume(5); return; }
        _muted = !_muted;
        _player.Mute = _muted;
        UpdateVolumeUi();
        ShowToast(_muted ? "🔇 Без звука" : $"🔊 {_s.Volume}%");
    }

    void SidebarToggle_Click(object sender, RoutedEventArgs e) => ToggleSidebar();

    void ToggleSidebar()
    {
        if (_fullscreen) { ShowFsList(!_fsListShown); return; }
        if (!ChannelsPanel.IsVisible && EpgPanel.IsVisible)
        {
            EpgPanel.Visibility = Visibility.Collapsed;
            if (_sidebarVisible) return;
        }
        SetSidebarVisible(!_sidebarVisible);
    }

    void SetSidebarVisible(bool visible, bool initial = false)
    {
        _sidebarVisible = _s.SidebarVisible = visible;
        if (!initial) _s.Save();
        ArrangePanels();
        if (!visible) Focus();
    }

    void ArrangePanels()
    {
        var width = LayoutRoot.ActualWidth;
        bool guide = EpgPanel.Visibility == Visibility.Visible;
        bool side = _sidebarVisible && !_fullscreen && (!guide || width >= 1120);
        MinWidth = _sidebarVisible && !_fullscreen ? 800 : guide ? 640 : 320;
        MinHeight = (_sidebarVisible && !_fullscreen) || guide ? 400 : 180;
        EpgPanel.Width = Math.Clamp(width * 0.27, 300, 370);
        double available = width - (guide ? EpgPanel.Width : 0);
        GroupsPanel.Width = Math.Clamp(available * 0.18, 172, 210);
        ChannelsPanel.Width = Math.Clamp(available * 0.31, 290, 380);
        GroupsPanel.Visibility = ChannelsPanel.Visibility = side ? Visibility.Visible : Visibility.Collapsed;
        ShowSidebarBtn.Visibility = !_fullscreen && !side ? Visibility.Visible : Visibility.Collapsed;
        ControlSidebarBtn.Content = side ? "\uE76B" : "\uE700";
        ControlSidebarBtn.ToolTip = side ? "Скрыть боковую панель" : "Показать каналы";
        FullscreenBtn.Content = _fullscreen ? "\uE73F" : "\uE740";
        FullscreenBtn.ToolTip = _fullscreen ? "Выйти из полного экрана" : "Полный экран";
    }

    void ArrangeControls()
    {
        var width = Overlay.ActualWidth;
        IdleIcon.Visibility = Overlay.ActualHeight >= 260 ? Visibility.Visible : Visibility.Collapsed;
        IdleHint.Visibility = Overlay.ActualHeight >= 205 ? Visibility.Visible : Visibility.Collapsed;
        if (Overlay.ActualHeight < 220) Osd.Visibility = Visibility.Collapsed;
        ControlVolumeSlider.Visibility = ControlVolumeText.Visibility = width >= 460 ? Visibility.Visible : Visibility.Collapsed;
        PinBtn.Visibility = width >= 350 ? Visibility.Visible : Visibility.Collapsed;
        ControlEpgBtn.Visibility = width >= 295 ? Visibility.Visible : Visibility.Collapsed;
        OsdLogoBox.Visibility = width >= 640 ? Visibility.Visible : Visibility.Collapsed;
        OsdClockBox.Visibility = width >= 510 ? Visibility.Visible : Visibility.Collapsed;
        OsdNext.Visibility = Overlay.ActualHeight >= 260 ? Visibility.Visible : Visibility.Collapsed;
        FsList.Width = Math.Clamp(width - 24, 0, 540);
    }

    void PinBtn_Click(object sender, RoutedEventArgs e) => ToggleAlwaysOnTop();

    void ToggleAlwaysOnTop()
    {
        _s.AlwaysOnTop = !_s.AlwaysOnTop;
        Topmost = _s.AlwaysOnTop;
        _s.Save();
        UpdatePinBtn();
        ShowToast(_s.AlwaysOnTop ? "📌 Поверх остальных окон: вкл" : "Поверх остальных окон: выкл");
    }

    void UpdatePinBtn()
    {
        if (PinBtn == null) return;
        var accent = (System.Windows.Media.Brush)FindResource("Accent");
        var muted = (System.Windows.Media.Brush)FindResource("Muted");
        PinBtn.Foreground = _s.AlwaysOnTop ? accent : muted;
        PinBtn.ToolTip = _s.AlwaysOnTop ? "Не закреплять поверх окон (Ctrl+T)" : "Поверх остальных окон (Ctrl+T)";
    }

    void ShowControls()
    {
        if (_fsListShown || _current == null) return;
        if (PlayerControls.Visibility != Visibility.Visible)
        {
            PlayerControls.Visibility = Visibility.Visible;
            UpdateControlsInfo();
        }
        _controlsTimer.Stop();
        _controlsTimer.Start();
    }

    void PlayerControls_MouseEnter(object sender, MouseEventArgs e) => _controlsTimer.Stop();

    void PlayerControls_MouseLeave(object sender, MouseEventArgs e)
    {
        _controlsTimer.Stop();
        _controlsTimer.Start();
    }

    void Overlay_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!PlayerControls.IsMouseOver)
        {
            _controlsTimer.Stop();
            _controlsTimer.Start();
        }
    }

    void UpdateControlsInfo()
    {
        if (ControlChannelText == null || ControlProgrammeText == null) return;
        if (_current == null)
        {
            ControlChannelText.Text = "";
            ControlProgrammeText.Text = "";
            return;
        }
        ControlChannelText.Text = $"{_current.Number}. {_current.Name}";
        ControlProgrammeText.Text = _archive != null ? $"[Архив] {_archive.Title}" : (_current.Now?.Title ?? "");
        UpdatePlayPauseBtn();
    }

    void PlayPauseBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_player == null || _current == null) return;
        if (_recovery.CanReselect) Play(_current, _archive);
        else _player.Pause();
        UpdatePlayPauseBtn();
    }

    void UpdatePlayPauseBtn()
    {
        if (PlayPauseBtn == null) return;
        bool playing = _player?.IsPlaying ?? false;
        PlayPauseBtn.IsEnabled = _current != null;
        PlayPauseBtn.Content = playing ? "\uE769" : "\uE768";
        PlayPauseBtn.ToolTip = playing ? "Пауза (Пробел)" : "Воспроизведение (Пробел)";
    }

    void FullscreenBtn_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    /// <summary>Короткая подсказка в правом верхнем углу (громкость, дорожки и т. п.).</summary>
    void ShowToast(string text)
    {
        VolumeText.Text = text;
        VolumeBox.Visibility = Visibility.Visible;
        _volumeTimer.Stop();
        _volumeTimer.Start();
    }

    void Seek(int seconds)
    {
        if (_player == null || _archive == null || !_player.IsSeekable) return;
        _player.Time = Math.Max(0, _player.Time + seconds * 1000L);
        ShowOsd();
    }

    // ---------- Дорожки ----------

    /// <summary>Звуковые дорожки или субтитры текущего потока; у субтитров первым идёт «Выкл» (id −1).</summary>
    List<(int Id, string Name)> Tracks(bool subtitles)
    {
        if (_player == null) return new();
        var list = (subtitles ? _player.SpuDescription : _player.AudioTrackDescription)
            .Where(t => subtitles || t.Id >= 0)
            .Select(t => (t.Id, Name: t.Id < 0 ? "Выкл" : t.Name ?? $"Дорожка {t.Id}"))
            .ToList();
        if (subtitles && list.Count > 0 && list[0].Id != -1) list.Insert(0, (-1, "Выкл"));
        return list;
    }

    void CycleTrack(bool subtitles)
    {
        if (_player == null) return;
        var tracks = Tracks(subtitles);
        var label = subtitles ? "Субтитры" : "Звук";
        if (tracks.Count <= (subtitles ? 1 : 0)) { ShowToast($"{label}: нет"); return; }
        int cur = subtitles ? _player.Spu : _player.AudioTrack;
        int i = tracks.FindIndex(t => t.Id == cur);
        SelectTrack(subtitles, tracks[(i + 1) % tracks.Count]);
    }

    void SelectTrack(bool subtitles, (int Id, string Name) t)
    {
        if (_player == null) return;
        if (subtitles) _player.SetSpu(t.Id); else _player.SetAudioTrack(t.Id);
        ShowToast($"{(subtitles ? "Субтитры" : "Звук")}: {t.Name}");
    }

    void VideoMenu_Opened(object sender, RoutedEventArgs e)
    {
        VideoMenu.Items.Clear();
        AddTrackItems(subtitles: false);
        AddTrackItems(subtitles: true);
        if (VideoMenu.Items.Count > 0) VideoMenu.Items.Add(new Separator());
        AddMenuItem(ChannelsPanel.IsVisible ? "Скрыть боковую панель" : "Показать боковую панель", ToggleSidebar);
        AddMenuItem((_s.AlwaysOnTop ? "✓  " : "     ") + "Поверх остальных окон", ToggleAlwaysOnTop);
        VideoMenu.Items.Add(new Separator());
        AddMenuItem("Программа передач", () => ShowEpg(_current));
        AddMenuItem(_fullscreen ? "Выйти из полного экрана" : "Полный экран", ToggleFullscreen);
    }

    void AddTrackItems(bool subtitles)
    {
        var tracks = Tracks(subtitles);
        if (tracks.Count <= (subtitles ? 1 : 0)) return;
        if (VideoMenu.Items.Count > 0) VideoMenu.Items.Add(new Separator());
        VideoMenu.Items.Add(new MenuItem { Header = subtitles ? "Субтитры" : "Звуковая дорожка", IsEnabled = false });
        int cur = subtitles ? _player!.Spu : _player!.AudioTrack;
        foreach (var t in tracks)
            AddMenuItem((t.Id == cur ? "✓  " : "     ") + t.Name, () => SelectTrack(subtitles, t));
    }

    void AddMenuItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        VideoMenu.Items.Add(item);
    }

    // ---------- Экранные подсказки ----------

    void ShowCenter(string text) { CenterText.Text = text; CenterBox.Visibility = Visibility.Visible; }
    void HideCenter() => CenterBox.Visibility = Visibility.Collapsed;

    void ShowOsd()
    {
        if (_current == null || Overlay.ActualHeight < 220) return;
        FillOsd();
        Osd.Visibility = Visibility.Visible;
        _osdTimer.Stop();
        _osdTimer.Start();
    }

    void FillOsd()
    {
        var ch = _current;
        if (ch == null) return;
        OsdNumber.Text = ch.Number.ToString();
        OsdName.Text = ch.Name;
        OsdLogo.Source = ch.LogoImage;
        OsdArchive.Visibility = _archive != null ? Visibility.Visible : Visibility.Collapsed;
        OsdClock.Text = DateTime.Now.ToString("HH:mm");

        if (_archive != null)
        {
            var p = _archive;
            OsdTitle.Text = p.Title;
            var pos = TimeSpan.FromMilliseconds(Math.Max(0, _player?.Time ?? 0));
            var dur = p.Stop - p.Start;
            OsdProgress.Value = dur.TotalSeconds > 0 ? Math.Clamp(pos.TotalSeconds / dur.TotalSeconds * 100, 0, 100) : 0;
            OsdTime.Text = $"{p.Start:dd.MM HH:mm} · {Fmt(pos)} / {Fmt(dur)}";
            var next = ch.At(p.Stop.AddSeconds(1));
            OsdNext.Text = "←/→ перемотка 30 с · Shift — 5 мин · Esc — в прямой эфир"
                           + (next != null ? $"   ·   далее: {next.Title}" : "");
        }
        else
        {
            var now = ch.Now;
            OsdTitle.Text = now?.Title ?? "Нет программы";
            OsdProgress.Value = ch.NowProgress;
            OsdProgress.Visibility = now != null ? Visibility.Visible : Visibility.Collapsed;
            OsdTime.Text = now != null ? $"{now.Start:HH:mm} – {now.Stop:HH:mm}" : "";
            OsdNext.Text = ch.Next != null ? $"Далее {ch.Next.Start:HH:mm}  {ch.Next.Title}" : "";
        }
        if (_archive != null) OsdProgress.Visibility = Visibility.Visible;
    }

    static string Fmt(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    // ---------- Программа передач ----------

    void ToggleEpg()
    {
        if (EpgPanel.Visibility == Visibility.Visible) EpgPanel.Visibility = Visibility.Collapsed;
        else ShowEpg(ChannelList.SelectedItem as Channel ?? _current);
    }

    void ShowEpg(Channel? ch)
    {
        if (ch == null || !_visible.Contains(ch))
        {
            ShowToast("Сначала выберите канал");
            return;
        }
        ShowFsList(false);
        _epgChannel = ch;
        EpgTitle.Text = ch.Name;
        EpgSub.Text = ch.HasArchive ? $"Архив: {ch.ArchiveDays} дн. · двойной щелчок или Enter — смотреть" : "Без архива";
        EpgPanel.Visibility = Visibility.Visible;

        var now = DateTime.Now;
        var from = ch.HasArchive ? now.AddDays(-ch.ArchiveDays) : now.AddHours(-3);
        var items = (ch.Programmes ?? new List<Programme>())
            .Where(p => p.Stop > from)
            .Select(p => new EpgItem(ch, p, now))
            .ToList();
        if (items.Count == 0)
        {
            EpgList.ItemsSource = null;
            EpgSub.Text = _epgMessage ?? "Нет программы для этого канала";
            return;
        }
        var view = new ListCollectionView(items);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(EpgItem.DayText)));
        EpgList.ItemsSource = view;

        var cur = items.FirstOrDefault(i => i.IsNow) ?? items[0];
        EpgList.SelectedItem = cur;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_closing || EpgList.ItemsSource != view) return;
            EpgList.ScrollIntoView(items[^1]);
            EpgList.ScrollIntoView(cur);
        });
    }

    void EpgList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => PlayEpgItem(EpgList.SelectedItem as EpgItem);

    void PlayEpgItem(EpgItem? item)
    {
        if (item == null || !_visible.Contains(item.Channel)) return;
        var entry = new EpgItem(item.Channel, item.Programme, DateTime.Now);
        if (entry.IsNow) Play(entry.Channel);
        else if (entry.CanPlay) Play(entry.Channel, entry.Programme);
        else { ShowToast(entry.IsPast ? "Запись недоступна в архиве" : "Эта передача ещё не вышла"); return; }
        if (!ChannelsPanel.IsVisible) EpgPanel.Visibility = Visibility.Collapsed;
        if (_view.Contains(entry.Channel)) ChannelList.SelectedItem = entry.Channel;
        Focus();
    }

    // ---------- Полноэкранный режим ----------

    void ToggleFullscreen()
    {
        _fullscreen = !_fullscreen;
        ShowFsList(false);
        if (_fullscreen)
        {
            EpgPanel.Visibility = Visibility.Collapsed;
            _prevState = WindowState;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = _prevState;
            Topmost = _s.AlwaysOnTop;
        }
        ArrangePanels();
        ShowCursor();
        Activate();
    }

    /// <summary>Список каналов поверх видео. Фокус остаётся в главном окне — клавиши разбирает OnFsListKey.</summary>
    void ShowFsList(bool show)
    {
        if (show)
        {
            EpgPanel.Visibility = Visibility.Collapsed;
            PlayerControls.Visibility = Osd.Visibility = Visibility.Collapsed;
        }
        _fsListShown = show;
        FsList.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        ShowCursor();
        FsSelect(_current != null && _view.Contains(_current) ? _current : _view.FirstOrDefault());
    }

    void FsSelect(Channel? ch)
    {
        FsChannels.SelectedItem = ch;
        if (ch != null) FsChannels.ScrollIntoView(ch);
    }

    void FsMove(int delta)
    {
        if (_view.Count == 0) return;
        int i = FsChannels.SelectedItem is Channel ch ? _view.IndexOf(ch) : -1;
        i = i < 0 ? 0 : Math.Clamp(i + delta, 0, _view.Count - 1);
        FsSelect(_view[i]);
    }

    void FsGroupStep(int delta)
    {
        if (GroupList.ItemsSource is not List<GroupItem> groups || groups.Count == 0) return;
        SearchBox.Text = "";
        int i = groups.IndexOf(GroupList.SelectedItem as GroupItem ?? groups[1]);
        GroupList.SelectedItem = groups[((i + delta) % groups.Count + groups.Count) % groups.Count];
        FsSelect(_current != null && _view.Contains(_current) ? _current : _view.FirstOrDefault());
    }

    void FsPlaySelected()
    {
        if (FsChannels.SelectedItem is not Channel ch) return;
        if (ch != _current || _archive != null || _recovery.CanReselect) Play(ch);
        ChannelList.SelectedItem = ch;
        ShowFsList(false);
    }

    bool OnFsListKey(Key key)
    {
        switch (key)
        {
            case Key.Up: FsMove(-1); break;
            case Key.Down: FsMove(1); break;
            case Key.PageUp: FsMove(-10); break;
            case Key.PageDown: FsMove(10); break;
            case Key.Home: FsMove(-_view.Count); break;
            case Key.End: FsMove(_view.Count); break;
            case Key.Left: FsGroupStep(-1); break;
            case Key.Right: FsGroupStep(1); break;
            case Key.Enter: FsPlaySelected(); break;
            case Key.Escape: ShowFsList(false); break;
            default: return false;
        }
        return true;
    }

    void FsChannels_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        Activate();
        if (ItemsControl.ContainerFromElement(FsChannels, e.OriginalSource as DependencyObject) is not ListBoxItem item) return;
        FsChannels.SelectedItem = item.DataContext;
        FsPlaySelected();
        e.Handled = true;
    }

    void Overlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Activate();
        if (e.OriginalSource != Overlay && e.OriginalSource is DependencyObject d)
        {
            if (PlayerControls.IsAncestorOf(d) || ShowSidebarBtn.IsAncestorOf(d) || IdleAction.IsAncestorOf(d) || FsList.IsAncestorOf(d)) return;
        }
        if (SearchBox.IsKeyboardFocusWithin) Focus();
        if (e.ClickCount == 2) ToggleFullscreen();
        else if (_fsListShown) ShowFsList(false);
        else ShowOsd();
    }

    // Мышь над видео ловит Overlay (он в отдельном окне LibVLCSharp), поэтому курсор прячем именно на нём.
    void Overlay_MouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(Overlay);
        // Смена курсора порождает MouseMove без реального движения — такие события пропускаем.
        if (Math.Abs(pos.X - _lastMouse.X) < 2 && Math.Abs(pos.Y - _lastMouse.Y) < 2) return;
        _lastMouse = pos;
        ShowControls();
        ShowCursor();
    }

    void ShowCursor()
    {
        Overlay.Cursor = null;
        _cursorTimer.Stop();
        if (_fullscreen && !_fsListShown && !PlayerControls.IsMouseOver) _cursorTimer.Start();
    }

    void Overlay_MouseWheel(object sender, MouseWheelEventArgs e) => ChangeVolume(e.Delta > 0 ? 5 : -5);

    // ---------- Клавиатура ----------

    void OnKey(object sender, KeyEventArgs e)
    {
        if (SearchBox.IsKeyboardFocusWithin)
        {
            if (e.Key == Key.Escape) { SearchBox.Text = ""; FocusList(ChannelList); e.Handled = true; }
            else if (e.Key is Key.Down or Key.Enter)
            {
                if (_view.Count > 0)
                {
                    FocusList(ChannelList);
                    if (e.Key == Key.Enter && ChannelList.SelectedItem is Channel ch &&
                        (ch != _current || _archive != null || _recovery.CanReselect)) Play(ch);
                }
                e.Handled = true;
            }
            return;
        }

        if (_fsListShown && Keyboard.Modifiers == ModifierKeys.None && OnFsListKey(e.Key))
        {
            e.Handled = true;
            return;
        }

        bool inChannels = ChannelList.IsKeyboardFocusWithin;
        bool inGroups = GroupList.IsKeyboardFocusWithin;
        bool inEpg = EpgList.IsKeyboardFocusWithin;
        bool listsHidden = !ChannelsPanel.IsVisible && !_fsListShown && !inEpg;
        bool plain = Keyboard.Modifiers == ModifierKeys.None;
        e.Handled = true;

        // Навигация (не настраивается) — только без модификаторов; остальное идёт через карту горячих клавиш.
        switch (e.Key)
        {
            case Key.Escape when plain:
                if (EpgPanel.IsVisible)
                {
                    EpgPanel.Visibility = Visibility.Collapsed;
                    if (ChannelsPanel.IsVisible) FocusList(ChannelList);
                    else Focus();
                }
                else if (_archive != null && _current != null) Play(_current);
                else if (_fullscreen) ToggleFullscreen();
                else if (!_sidebarVisible) SetSidebarVisible(true);
                break;
            case Key.Up when plain && listsHidden:
                Step(-1);
                break;
            case Key.Down when plain && listsHidden:
                Step(1);
                break;
            case Key.Up or Key.Down when plain && !inChannels && !inGroups && !inEpg:
                FocusList(ChannelList);
                break;
            case Key.Enter when plain:
                if (listsHidden) ShowFsList(true);
                else if (inEpg) PlayEpgItem(EpgList.SelectedItem as EpgItem);
                else if (inGroups) FocusList(ChannelList);
                else if (ChannelList.SelectedItem is Channel sel)
                {
                    if (sel != _current || _archive != null || _recovery.CanReselect) Play(sel);
                }
                break;
            case Key.Left when plain && inChannels && !_fullscreen:
                FocusList(GroupList);
                break;
            case Key.Right when plain && inGroups:
                FocusList(ChannelList);
                break;
            case Key.Right when plain && inChannels && !_fullscreen:
                ShowEpg(ChannelList.SelectedItem as Channel);
                if (EpgList.Items.Count > 0) FocusList(EpgList);
                break;
            case Key.Left when plain && inEpg:
                FocusList(ChannelList);
                break;
            case (>= Key.D0 and <= Key.D9 or >= Key.NumPad0 and <= Key.NumPad9) when plain:
                var digit = e.Key >= Key.NumPad0 ? e.Key - Key.NumPad0 : e.Key - Key.D0;
                if (_numberBuffer.Length < 4) _numberBuffer += digit;
                ShowCenter(_numberBuffer);
                _numberTimer.Stop();
                _numberTimer.Start();
                break;
            default:
                e.Handled = Gesture.FromEvent(e) is { } g && _keymap.TryGetValue(g, out var action) && RunAction(action, inChannels);
                break;
        }
    }

    bool RunAction(string id, bool inChannels)
    {
        switch (id)
        {
            case "fullscreen": ToggleFullscreen(); break;
            case "sidebar": ToggleSidebar(); break;
            case "alwaysOnTop": ToggleAlwaysOnTop(); break;
            case "search":
                FocusSearch();
                break;
            case "favorite":
                if ((inChannels ? ChannelList.SelectedItem as Channel : _current) is { } ch) ToggleFavorite(ch);
                break;
            case "epg": ToggleEpg(); break;
            case "info": ShowOsd(); break;
            case "prevInList": Step(-1); break;
            case "nextInList": Step(1); break;
            case "lastChannel":
                if (_previous != null && _visible.Contains(_previous))
                {
                    var p = _previous;
                    if (!_view.Contains(p)) { SearchBox.Text = ""; SelectGroup(AllGroup); }
                    ChannelList.SelectedItem = p;
                    ChannelList.ScrollIntoView(p);
                    Play(p);
                }
                break;
            case "pause": PlayPauseBtn_Click(this, new RoutedEventArgs()); break;
            case "mute": MuteBtn_Click(this, new RoutedEventArgs()); break;
            case "audioTrack": CycleTrack(subtitles: false); break;
            case "subtitles": CycleTrack(subtitles: true); break;
            case "volumeUp": ChangeVolume(5); break;
            case "volumeDown": ChangeVolume(-5); break;
            case "seekBack": Seek(-30); break;
            case "seekForward": Seek(30); break;
            case "seekBackLong": Seek(-300); break;
            case "seekForwardLong": Seek(300); break;
            case "hiddenGroups": ToggleHiddenGroups(); break;
            case "reload": Reload_Click(this, new RoutedEventArgs()); break;
            case "settings": Settings_Click(this, new RoutedEventArgs()); break;
            default: return false;
        }
        return true;
    }

    // ---------- Настройки ----------

    async void Reload_Click(object sender, RoutedEventArgs e) => await LoadAllAsync(autoplay: false, forceRefresh: true);

    void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate != null) Updater.ShowUpdateDialog(this, _http, _availableUpdate);
    }

    async Task CheckForUpdateAsync()
    {
        var res = await Updater.CheckAsync(_http);
        if (!_closing && res.Available is { } rel)
        {
            _availableUpdate = rel;
            UpdateButton.Content = $"⬆  Обновить до {rel.Version}";
            UpdateButton.Visibility = Visibility.Visible;
        }
    }

    async void Settings_Click(object sender, RoutedEventArgs e)
    {
        var before = _s.Active;
        var url = before?.Url;
        var epg = before?.EpgUrl;
        var agent = _s.UserAgent;
        var hidden = before?.HiddenGroups;
        if (!OpenSettings()) return;
        Topmost = _s.AlwaysOnTop;
        UpdatePinBtn();
        UpdatePlaylistButton();
        if (_player == null) return; // Инициализация сама загрузит активный источник.
        if (_s.Active != before || Pl.Url != url) { await OpenActivePlaylistAsync(); return; }
        if (hidden != null && !hidden.SetEquals(Pl.HiddenGroups))
        {
            _showHidden = false;
            RebuildGroups();
            SetStatus($"Каналов: {_visible.Count}");
        }
        if (epg != Pl.EpgUrl || agent != _s.UserAgent || _all.Count == 0)
            await LoadAllAsync(autoplay: false, forceRefresh: agent != _s.UserAgent);
    }

    // ---------- Плейлисты ----------

    void UpdatePlaylistButton()
    {
        PlaylistName.Text = Pl.Name;
        PlaylistButton.Visibility = _s.Playlists.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    void PlaylistButton_Click(object sender, RoutedEventArgs e)
    {
        PlaylistMenu.Items.Clear();
        foreach (var p in _s.Playlists)
        {
            var item = new MenuItem { Header = (p == _s.Active ? "✓  " : "     ") + p.Name };
            item.Click += async (_, _) =>
            {
                if (p == _s.Active) return;
                _s.ActivePlaylist = p.Id;
                _s.Save();
                UpdatePlaylistButton();
                await OpenActivePlaylistAsync();
            };
            PlaylistMenu.Items.Add(item);
        }
        PlaylistMenu.PlacementTarget = PlaylistButton;
        PlaylistMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        PlaylistMenu.IsOpen = true;
    }

    void StopPlayback()
    {
        if (_current != null) _current.IsPlaying = false;
        _current = null;
        _archive = null;
        _recovery.Reset();
        KeepAwake.Set(false);
        if (_player != null) _ = _player.StopAsync();
        HideCenter();
        Osd.Visibility = PlayerControls.Visibility = Visibility.Collapsed;
        UpdateControlsInfo();
        UpdatePlayPauseBtn();
        UpdateIdlePanel();
    }

    // Очищаем оба списка до любого await. Остановка VLC и следующий запуск идут через одну очередь.
    Task OpenActivePlaylistAsync()
    {
        _loadCts?.Cancel();
        _numberTimer.Stop();
        _numberBuffer = "";
        _previous = _epgChannel = null;
        _showHidden = false;
        StopPlayback();
        ShowFsList(false);
        EpgPanel.Visibility = Visibility.Collapsed;
        EpgList.ItemsSource = null;
        GroupList.ItemsSource = null;
        _all = _visible = new();
        SearchBox.Clear();
        ApplyFilter();
        return LoadAllAsync(autoplay: true);
    }

    bool OpenSettings()
    {
        var w = new SettingsWindow(_s, _all.Select(c => c.Group).Distinct()) { Owner = this };
        if (w.ShowDialog() != true) return false;
        _s.Save();
        ApplyUserAgent();
        _keymap = Hotkeys.BuildMap(_s);
        return true;
    }

    void ApplyUserAgent()
    {
        LogoCache.SetUserAgent(string.IsNullOrWhiteSpace(_s.UserAgent) ? "WinTV/1.0" : _s.UserAgent);
        _http.DefaultRequestHeaders.UserAgent.Clear();
        _http.DefaultRequestHeaders.UserAgent.TryParseAdd(
            string.IsNullOrWhiteSpace(_s.UserAgent) ? "WinTV/1.0" : _s.UserAgent);
    }
}
