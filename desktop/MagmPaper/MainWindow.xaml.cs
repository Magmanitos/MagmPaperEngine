using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using MagmPaper.Graphics;
using MagmPaper.Services;
using MagmPaper.Windows;

namespace MagmPaper;

public partial class MainWindow : Window
{
    private readonly Library library;
    private readonly WallpaperService wallpapers;
    private readonly AppearanceService appearance;
    private readonly SystemSettings? system;
    private readonly string uiFile;
    private string initialRoute = "overview";
    private string? savedUi;
    private readonly Views.WindowFrameBlur windowFrames = new();
    private Views.WindowBlurOptions windowBlur = new();
    private bool fillingWindowBlur;
    private readonly DispatcherTimer windowBlurSaveTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly bool allowStartupChangelog;
    private bool showUpdateNotesOnStartup = true;
    private bool lightTheme;
    private Views.UpdateNotes? updateNotes;
    private string route = "overview";
    private string? editingId;
    private bool editing, dirty, filling, busy, ready;
    private bool fillingBehavior, fillingAppearance;
    private AppearanceSettings? pendingAppearance, failedAppearance;
    private (AppearanceSettings Settings, bool Automatic, bool Matched)? taskbarPreview;
    private (Size Size, double Radius)? taskbarClip;
    private Border? taskbarSampleHover;
    private string taskbarColor = "#171923", glassColor = "#715CD4";
    private Task appearanceUpdates = Task.CompletedTask;
    private Task behaviorUpdate = Task.CompletedTask, behaviorRefresh = Task.CompletedTask;
    private Wallpaper? selected;
    private RenderSurface? loadedPreview;
    private string? loadedPreviewCode;
    private Wallpaper? loadedMediaPreview;
    internal bool Quitting { get; set; }
    internal bool Busy => busy || updatingWindowsTheme;
    internal Library Library => library;
    internal RenderSurface? PreviewSurface => Preview.Surface;
    private bool DetailsOpen => WallpaperScroll.Visibility == Visibility.Visible;
    internal string CurrentRoute => route;
    private const string Sample = "precision mediump float;\nuniform float time;\nuniform vec2 resolution;\nuniform vec2 mouse;\n\nvoid main() {\n    vec2 uv = gl_FragCoord.xy / resolution;\n    gl_FragColor = vec4(uv, 0.5 + 0.5 * sin(time), 1.0);\n}\n";

    internal MainWindow(Library library, WallpaperService wallpapers, AppearanceService appearance,
        WindowsAppearanceLifetime windowsAppearance, bool legacyPalette, bool allowStartupChangelog)
    {
        this.library = library; this.wallpapers = wallpapers; this.appearance = appearance;
        this.allowStartupChangelog = allowStartupChangelog;
        uiFile = Path.Combine(library.DirectoryPath, "ui.json");
        this.windowsAppearance = windowsAppearance;
        customWindowsPalette = legacyPalette;
        LoadWindowPreferences();
        InitializeComponent();
        SystemEvents.UserPreferenceChanged += WindowSystemPreferenceChanged;
        TrackWindowFrame(this);
        windowBlurSaveTimer.Tick += (_, _) => SaveWindowPreferences();
        CursorsPage.Initialize(library.DirectoryPath);
        Gallery.Initialize(library);
        Gallery.OpenRequested += OpenWallpaperAsync;
        Gallery.ApplyRequested += ApplyWallpaperAsync;
        Gallery.StopRequested += item => StopWallpaperAsync(item.Id);
        Gallery.DeleteRequested += DeleteWallpaperAsync;
        foreach (Border button in TaskbarSampleIcons.Children)
        {
            button.MouseEnter += (_, _) => SetTaskbarSampleHover(button);
            button.MouseLeave += (_, _) => { if (ReferenceEquals(taskbarSampleHover, button)) SetTaskbarSampleHover(null); };
        }
        Closed += (_, _) => { Gallery.Dispose(); MediaPreview.Dispose(); };
        Closed += (_, _) => SystemEvents.UserPreferenceChanged -= WindowSystemPreferenceChanged;
        MediaPreview.Error += message => Status(message, true);
        AppVersionLabel.Text = Views.UpdateNotes.VersionLabel;
        try { system = new SystemSettings(library.DirectoryPath); } catch (Exception error) { Status(error.Message, true); }
        Preview.Ready += () =>
        {
            Preview.Surface!.Error += message => Dispatcher.BeginInvoke(() => Status(message, true));
            SyncPreview();
        };
        Loaded += async (_, _) =>
        {
            if (ready) return; ready = true;
            Height = Math.Min(Height, SystemParameters.WorkArea.Height - 24); Width = Math.Min(Width, SystemParameters.WorkArea.Width - 24);
            FillPreferences(); FillAppearance();
            ShowUpdateNotesInput.IsChecked = showUpdateNotesOnStartup;
            ThemeInput.IsChecked = !lightTheme;
            if (lightTheme) ApplyTheme();
            FillWindowBlur();
            Navigate(initialRoute, refreshWallpapers: false);
            await RunAsync(RefreshLibraryAsync);
        };
        ContentRendered += ShowStartupNotes;
        StateChanged += (_, _) => { SyncPreview(); updateNotes?.PlaceNextToOwner(); };
        IsVisibleChanged += (_, _) => { SyncPreview(); if (!IsVisible && !Quitting && updateNotes is { IsDocked: true } notes) notes.Close(); };
        LocationChanged += (_, _) => updateNotes?.PlaceNextToOwner();
        SizeChanged += (_, _) => updateNotes?.PlaceNextToOwner();
        Activated += async (_, _) =>
        {
            SyncPreview();
            if (ready && !busy && route == "windowTheme") RefreshWindowsTheme();
            if (ready && !busy && !editing && route == "wallpapers") await RunAsync(RefreshLibraryAsync);
        };
        Deactivated += (_, _) => Gallery.ClearHover();
        Closing += OnClosing;
        wallpapers.Status += (message, error) => Status(message, error);
        wallpapers.Changed += () => { ShowPlayback(); RenderGallery(); };
        wallpapers.PaletteSourceChanged += () =>
        {
            if (Quitting) return;
            var current = ready ? ReadAppearance() : appearance.Settings;
            if (current.UsesWallpaperColors()) QueueAppearance(current);
            if (matchWindowsAccentToWallpaper) _ = RefreshWindowsWallpaperAccentAsync();
        };
        appearance.Changed += () => Dispatcher.BeginInvoke(UpdateAppearanceStatus);
    }
    internal void Status(string message, bool error = false)
    {
        StatusText.Text = message; StatusText.SetResourceReference(TextBlock.ForegroundProperty, error ? "ErrorBrush" : "MutedBrush");
    }
    private async Task RunAsync(Func<Task> task)
    {
        if (busy) return; busy = true; BusyIndicator.IsIndeterminate = true; BusyIndicator.Visibility = Visibility.Visible; PageContainer.IsEnabled = false;
        try { await task(); }
        catch (Exception error) { Status(error.Message, true); }
        finally { busy = false; BusyIndicator.IsIndeterminate = false; PageContainer.IsEnabled = true; BusyIndicator.Visibility = Visibility.Collapsed; Buttons(); }
    }
    private void Buttons()
    {
        bool canUse = selected is not null && !editing;
        bool media = selected is { Format: not WallpaperFormat.Glsl };
        ApplyWallpaperButton.IsEnabled = DeleteWallpaperButton.IsEnabled = canUse;
        EditWallpaperButton.IsEnabled = ViewCodeButton.IsEnabled = canUse && !media;
        EditWallpaperButton.Visibility = ViewCodeButton.Visibility = media ? Visibility.Collapsed : Visibility.Visible;
        RenameWallpaperButton.Visibility = media ? Visibility.Visible : Visibility.Collapsed;
        RenameWallpaperButton.IsEnabled = canUse && media;
        StopWallpaperButton.IsEnabled = canUse && selected!.Id == wallpapers.RunningId;
    }
    internal void Navigate(string destination, bool refreshWallpapers = true)
    {
        if (destination is not ("overview" or "wallpapers" or "taskbar" or "windowTheme" or "cursors" or "settings")) destination = "overview";
        route = destination;
        OverviewPage.Visibility = route == "overview" ? Visibility.Visible : Visibility.Collapsed;
        WallpapersPage.Visibility = route == "wallpapers" ? Visibility.Visible : Visibility.Collapsed;
        TaskbarPage.Visibility = route == "taskbar" ? Visibility.Visible : Visibility.Collapsed;
        WindowThemePage.Visibility = route == "windowTheme" ? Visibility.Visible : Visibility.Collapsed;
        NavWindowTheme.IsChecked = route == "windowTheme";
        CursorsPage.Visibility = route == "cursors" ? Visibility.Visible : Visibility.Collapsed;
        NavCursors.IsChecked = route == "cursors";
        SettingsPage.Visibility = route == "settings" ? Visibility.Visible : Visibility.Collapsed;
        NavOverview.IsChecked = route == "overview"; NavWallpapers.IsChecked = route == "wallpapers"; NavTaskbar.IsChecked = route == "taskbar"; NavSettings.IsChecked = route == "settings";
        SyncPreview();
        SaveWindowPreferences();
        if (route == "taskbar")
        {
            if (TaskbarBehaviorTab.IsChecked == true) RefreshBehavior();
            UpdateAppearanceStatus();
        }
        if (route == "windowTheme") RefreshWindowsTheme();
        if (route == "settings") FillPreferences();
        if (route == "cursors") CursorsPage.Refresh();
        if (refreshWallpapers && route == "wallpapers" && !editing && !busy) _ = RunAsync(RefreshLibraryAsync);
    }
    private void SaveWindowPreferences()
    {
        windowBlurSaveTimer.Stop();
        try
        {
            var next = JsonSerializer.Serialize(new { route = ready ? route : initialRoute, showUpdateNotesOnStartup,
                windowBlur, matchWindowsAccentToWallpaper, themeBackground, themeAccent, themeTaskbarMode,
                customWindowsPalette, applyWindowsAccent, windowsThemeOptions, lightTheme }, DataFiles.Json);
            if (next == savedUi) return;
            DataFiles.Replace(uiFile, next);
            savedUi = next;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Status(error.Message, true); }
    }

    private void LoadWindowPreferences()
    {
        try
        {
            if (!File.Exists(uiFile)) return;
            savedUi = File.ReadAllText(uiFile, DataFiles.Utf8);
            var preferences = JsonNode.Parse(savedUi);
            initialRoute = preferences?["route"]?.GetValue<string>() ?? initialRoute;
            showUpdateNotesOnStartup = preferences?["showUpdateNotesOnStartup"]?.GetValue<bool>() ?? true;
            lightTheme = preferences?["lightTheme"]?.GetValue<bool>() ?? false;
            windowBlur = preferences?["windowBlur"]?.Deserialize<Views.WindowBlurOptions>(DataFiles.Json)?.Normalize() ?? new();
            matchWindowsAccentToWallpaper = preferences?["matchWindowsAccentToWallpaper"]?.GetValue<bool>() ?? false;
            themeBackground = ThemeHex(preferences?["themeBackground"]?.GetValue<string>()) ?? themeBackground;
            themeAccent = ThemeHex(preferences?["themeAccent"]?.GetValue<string>());
            themeTaskbarMode = Math.Clamp(preferences?["themeTaskbarMode"]?.GetValue<int>() ?? 0, 0, 2);
            customWindowsPalette = preferences?["customWindowsPalette"]?.GetValue<bool>() ?? customWindowsPalette;
            applyWindowsAccent = preferences?["applyWindowsAccent"]?.GetValue<bool>() ?? false;
            var options = preferences?["windowsThemeOptions"]?.Deserialize<Dictionary<WindowsThemeSettings.Option, bool>>(DataFiles.Json);
            if (options is not null)
                windowsThemeOptions = options.Where(option => Enum.IsDefined(option.Key)).ToDictionary();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
    }
    private void ThemeChanged(object sender, RoutedEventArgs e)
    {
        lightTheme = ThemeInput.IsChecked != true;
        ApplyTheme();
        SaveWindowPreferences();
    }

    private void ApplyTheme()
    {
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        var palette = lightTheme ? "Light" : "Dark";
        dictionaries[0] = new ResourceDictionary { Source = new Uri($"/MagmPaper;component/Views/Palette.{palette}.xaml", UriKind.Relative) };
    }
    internal void TrackWindowFrame(Window window, double cornerRadius = 0) => windowFrames.Track(window, cornerRadius);
    private void FillWindowBlur()
    {
        fillingWindowBlur = true;
        WindowBlurInput.IsChecked = windowBlur.Enabled;
        WindowBlurColorValue.Text = windowBlur.Color;
        WindowBlurRadius.Value = windowBlur.Radius;
        WindowBlurIntensity.Value = windowBlur.Intensity;
        fillingWindowBlur = false;
        UpdateWindowBlur();
    }
    private void UpdateWindowBlur()
    {
        WindowBlurControls.Visibility = windowBlur.Enabled ? Visibility.Visible : Visibility.Collapsed;
        WindowBlurSwatch.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(windowBlur.Color));
        windowFrames.Configure(windowBlur);
    }
    private void WindowBlurChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || fillingWindowBlur) return;
        windowBlur = new(WindowBlurInput.IsChecked == true, WindowBlurColorValue.Text,
            Number(WindowBlurRadius), Number(WindowBlurIntensity));
        UpdateWindowBlur();
        if (sender is Slider)
        {
            windowBlurSaveTimer.Stop();
            windowBlurSaveTimer.Start();
        }
        else SaveWindowPreferences();
    }
    private void WindowBlurColorClick(object sender, RoutedEventArgs e)
    {
        var picker = new Views.ColorPicker(windowBlur.Color, "Цвет контура") { Owner = this };
        TrackWindowFrame(picker);
        if (picker.ShowDialog() != true) return;
        WindowBlurColorValue.Text = picker.SelectedColor;
        WindowBlurChanged(sender, e);
    }
    private void ShowUpdateNotesChanged(object sender, RoutedEventArgs e)
    {
        showUpdateNotesOnStartup = ShowUpdateNotesInput.IsChecked == true;
        SaveWindowPreferences();
        if (!showUpdateNotesOnStartup) updateNotes?.Close();
    }
    private void ShowStartupNotes(object? sender, EventArgs e)
    {
        ContentRendered -= ShowStartupNotes;
        if (!allowStartupChangelog) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (showUpdateNotesOnStartup) OpenUpdateNotes();
        }, DispatcherPriority.ContextIdle);
    }
    private void OpenUpdateNotesClick(object sender, RoutedEventArgs e) => OpenUpdateNotes();
    private void OpenUpdateNotes()
    {
        if (Quitting || !IsVisible) return;
        if (updateNotes is { } existing)
        {
            existing.Activate();
            return;
        }
        try
        {
            updateNotes = new Views.UpdateNotes { Owner = this };
            updateNotes.Closed += (_, _) => updateNotes = null;
            updateNotes.ShowNextToOwner();
        }
        catch (Exception error)
        {
            updateNotes?.Close();
            updateNotes = null;
            Status(error.Message, true);
        }
    }
    private void NavigateClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is string page) Navigate(page); }
    private void SyncPreview()
    {
        bool visible = route == "wallpapers" && IsVisible && WindowState != WindowState.Minimized;
        bool media = selected is { Format: not WallpaperFormat.Glsl };
        Preview.Visibility = media ? Visibility.Collapsed : Visibility.Visible;
        MediaPreview.Visibility = media ? Visibility.Visible : Visibility.Collapsed;
        Preview.SetActive(visible && DetailsOpen && !media);
        MediaPreview.Configure(new(Paused: !visible || !DetailsOpen || !media || !MediaPreviewInViewport(), Fps: 0));
        Gallery.SetActive(visible && !DetailsOpen);
    }

    private bool MediaPreviewInViewport()
    {
        if (!MediaPreview.IsVisible || MediaPreview.ActualHeight <= 0) return false;
        var bounds = MediaPreview.TransformToAncestor(WallpaperScroll).TransformBounds(new Rect(MediaPreview.RenderSize));
        return bounds.Bottom > 0 && bounds.Top < WallpaperScroll.ViewportHeight;
    }

    private void WallpaperViewportChanged(object sender, ScrollChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, WallpaperScroll) && selected is { Format: not WallpaperFormat.Glsl }) SyncPreview();
    }

    private void MediaPreviewResized(object sender, SizeChangedEventArgs e) => SyncPreview();

    private void ShowPlayback() => PauseText.Text = wallpapers.PauseReason is { } reason ? "Обои на паузе: " + reason : "";

    private void RenderGallery()
    {
        Gallery.UpdateItems(library.State.Items, wallpapers.RunningId);
        CollectionCount.Text = $"{library.State.Items.Count} в коллекции";
        if (selected is { } previous && !editing)
        {
            selected = library.State.Items.FirstOrDefault(item => item.Id == previous.Id);
            if (selected is null) ShowGallery();
            else
            {
                WallpaperTitle.Text = selected.Name;
                if (EditorPanel.Visibility == Visibility.Visible && CodeInput.IsReadOnly) CodeInput.Text = selected.Code;
            }
        }
        Buttons();
    }

    private async Task RefreshLibraryAsync()
    {
        library.Refresh();
        wallpapers.Refresh();
        RenderGallery();
        ShowPlayback();
        if (route == "wallpapers" && DetailsOpen && selected is not null && !editing)
            await LoadItemPreviewAsync(selected);
    }

    private async Task LoadItemPreviewAsync(Wallpaper item)
    {
        if (item.Format == WallpaperFormat.Glsl) { await LoadPreviewAsync(item.Code); return; }
        if (loadedMediaPreview is not { } loaded || loaded.Id != item.Id || loaded.File != item.File || loaded.MediaStamp != item.MediaStamp)
        {
            await MediaPreview.LoadAsync(library.MediaPath(item));
            loadedMediaPreview = item;
        }
        SyncPreview();
    }

    private async Task LoadPreviewAsync(string code, bool force = false)
    {
        if (Preview.Surface is null)
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Loaded);
        var surface = Preview.Surface ?? throw new IOException("Предпросмотр ещё не готов.");
        if (force || !ReferenceEquals(loadedPreview, surface) || loadedPreviewCode != code)
        {
            await surface.LoadAsync(code);
            loadedPreview = surface;
            loadedPreviewCode = code;
        }
        SyncPreview();
    }

    internal Task OpenWallpaperAsync(Wallpaper item)
    {
        if (busy || !LeaveEditor()) return Task.CompletedTask;
        selected = item;
        ShowDetails(item.Name);
        return RunAsync(() => LoadItemPreviewAsync(item));
    }

    private void ShowDetails(string title)
    {
        WallpaperTitle.Text = title;
        GalleryPage.Visibility = Visibility.Collapsed;
        WallpaperScroll.Visibility = Visibility.Visible;
        WallpaperScroll.ScrollToTop();
        Buttons();
        SyncPreview();
    }

    private void ShowGallery()
    {
        selected = null;
        loadedMediaPreview = null;
        MediaPreview.Clear();
        WallpaperScroll.Visibility = Visibility.Collapsed;
        GalleryPage.Visibility = Visibility.Visible;
        EditorPanel.Visibility = Visibility.Collapsed;
        SyncPreview();
    }

    private void BackWallpaperClick(object sender, RoutedEventArgs e)
    {
        if (LeaveEditor()) ShowGallery();
    }

    private bool LeaveEditor()
    {
        if (dirty && MessageBox.Show(this, "Отменить несохранённые изменения?", "Редактор обоев", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return false;
        editing = dirty = false;
        editingId = null;
        EditorPanel.Visibility = Visibility.Collapsed;
        Buttons();
        return true;
    }

    private void OpenEditor(Wallpaper? item)
    {
        filling = editing = true;
        editingId = item?.Id;
        NameInput.Text = item?.Name ?? "";
        CodeInput.Text = item?.Code ?? Sample;
        CodeInput.IsReadOnly = false;
        EditorTitle.Text = "Редактор GLSL";
        NameInput.Visibility = EditorActions.Visibility = EditorPanel.Visibility = Visibility.Visible;
        filling = dirty = false;
        Buttons();
        NameInput.BringIntoView();
        NameInput.Focus();
    }

    private async void AddWallpaperClick(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var choice = new Views.WallpaperDialog();
        if (!ShowWallpaperDialog(choice)) return;
        if (choice.Format == WallpaperFormat.Glsl) { await AddShaderAsync(); return; }
        if (choice.MediaFile is { } path) await ImportMediaAsync(path, choice.Format, choice.WallpaperName);
    }

    private bool ShowWallpaperDialog(Views.WallpaperDialog dialog)
    {
        dialog.Owner = this;
        TrackWindowFrame(dialog, dialog.FrameRadius);
        return dialog.ShowDialog() == true;
    }

    internal async Task AddShaderAsync()
    {
        if (busy || !LeaveEditor()) return;
        selected = null;
        ShowDetails("Новые обои");
        OpenEditor(null);
        await RunAsync(() => LoadPreviewAsync(Sample));
    }

    private Task ImportMediaAsync(string path, WallpaperFormat format, string name) => RunAsync(async () =>
    {
        if (format is not (WallpaperFormat.Gif or WallpaperFormat.Mp4) || Library.FormatOf(path) != format)
            throw new InvalidDataException("Выберите файл нужного формата.");
        if (format == WallpaperFormat.Gif) _ = await GifClip.ReadAsync(path, GalleryRenderer.Width, animate: false);
        else
        {
            using var probe = new MediaWallpaperView();
            await probe.LoadAsync(path);
        }
        selected = await library.ImportMediaAsync(path, format, name);
        ShowDetails(selected.Name);
        await RefreshLibraryAsync();
        Status("Обои добавлены в коллекцию.");
    });

    private async void RenameWallpaperClick(object sender, RoutedEventArgs e)
    {
        if (busy || selected is not { Format: not WallpaperFormat.Glsl } item) return;
        var dialog = new Views.WallpaperDialog(item.Name);
        if (!ShowWallpaperDialog(dialog)) return;
        await RunAsync(() =>
        {
            selected = library.RenameMedia(item.Id, dialog.WallpaperName);
            RenderGallery();
            Status("Название обоев сохранено.");
            return Task.CompletedTask;
        });
    }

    private void ViewCodeClick(object sender, RoutedEventArgs e)
    {
        if (selected is not { Format: WallpaperFormat.Glsl } item || editing) return;
        EditorTitle.Text = "Код GLSL";
        NameInput.Visibility = EditorActions.Visibility = Visibility.Collapsed;
        CodeInput.IsReadOnly = true;
        CodeInput.Text = item.Code;
        EditorPanel.Visibility = Visibility.Visible;
        EditorTitle.BringIntoView();
        CodeInput.Focus();
    }

    private void EditWallpaperClick(object sender, RoutedEventArgs e)
    {
        if (selected is { Format: WallpaperFormat.Glsl } item && LeaveEditor()) OpenEditor(item);
    }
    private void EditorChanged(object sender, TextChangedEventArgs e) { if (!filling && editing) dirty = true; }
    private async void CancelEditorClick(object sender, RoutedEventArgs e)
    {
        if (!LeaveEditor()) return;
        if (selected is { } item) await RunAsync(() => LoadPreviewAsync(item.Code));
        else ShowGallery();
    }
    private async void PreviewCodeClick(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        await LoadPreviewAsync(CodeInput.Text, force: true);
        WallpaperScroll.ScrollToTop();
        Status("Шейдер скомпилирован. Проверьте изображение в предпросмотре.");
    });
    private async void SaveWallpaperClick(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        Library.Validate(NameInput.Text, CodeInput.Text);
        await LoadPreviewAsync(CodeInput.Text);
        selected = library.Save(editingId, NameInput.Text, CodeInput.Text);
        dirty = false;
        LeaveEditor();
        await RefreshLibraryAsync();
        WallpaperScroll.ScrollToTop();
        Status("Обои сохранены. Для применения изменений нажмите «На рабочий стол».");
    });

    private Task ApplyWallpaperAsync(Wallpaper item) => RunAsync(async () =>
    {
        Gallery.ClearHover();
        await wallpapers.ApplyAsync(item.Id);
    });
    private async void ApplyWallpaperClick(object sender, RoutedEventArgs e)
    {
        if (selected is { } item) await ApplyWallpaperAsync(item);
    }
    private Task StopWallpaperAsync(string id) => RunAsync(() =>
    {
        if (library.State.ActiveId == id || wallpapers.RunningId == id) wallpapers.Stop();
        return Task.CompletedTask;
    });
    private async void StopWallpaperClick(object sender, RoutedEventArgs e)
    {
        if (selected is { } item) await StopWallpaperAsync(item.Id);
    }
    private async Task DeleteWallpaperAsync(Wallpaper item)
    {
        Gallery.ClearHover();
        if (busy || MessageBox.Show(this, $"Удалить обои «{item.Name}» и их файл из коллекции?", "Удаление обоев", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await RunAsync(async () =>
        {
            if (library.State.ActiveId == item.Id) wallpapers.Stop();
            if (selected?.Id == item.Id && item.Format != WallpaperFormat.Glsl) ShowGallery();
            library.Remove(item.Id);
            await RefreshLibraryAsync();
            Status("Обои удалены.");
        });
    }
    private async void DeleteWallpaperClick(object sender, RoutedEventArgs e)
    {
        if (selected is { } item) await DeleteWallpaperAsync(item);
    }
    private void OpenTarget(string target) { try { SystemSettings.Open(target); } catch (Exception error) { Status(error.Message, true); } }
    internal void OpenCollectionFolder() => OpenTarget(library.ShaderDirectory);
    private void OpenFolderClick(object sender, RoutedEventArgs e) => OpenCollectionFolder();
    private async void RefreshClick(object sender, RoutedEventArgs e)
    {
        if (editing) { Status("Сначала сохраните или отмените изменения в редакторе."); return; }
        await RunAsync(async () => { await RefreshLibraryAsync(); Status("Коллекция обновлена из папки обоев."); });
    }
    private void FillPreferences()
    {
        filling = true; var settings = library.State.Settings;
        MonitorFpsOption.Content = $"По частоте монитора · {Win32.RefreshRate()} Гц";
        MouseInput.IsChecked = settings.MouseEnabled; CoveredInput.IsChecked = settings.PauseWhenCovered; BatteryInput.IsChecked = settings.PauseOnBattery;
        FpsInput.SelectedIndex = Array.IndexOf(new[] { 15, 30, 60, 120, 144, 165, 240, 0 }, settings.Fps); QualityInput.SelectedIndex = Array.IndexOf(new[] { .5, .75, 1 }, settings.RenderScale);
        try { StartupInput.IsChecked = SystemSettings.StartupEnabled; } catch (Exception error) { Status(error.Message, true); }
        filling = false;
    }
    private async void PlaybackChanged(object sender, RoutedEventArgs e)
    {
        if (filling || !ready) return;
        await RunAsync(() =>
        {
            try
            {
                library.Configure(new PlaybackSettings { MouseEnabled = MouseInput.IsChecked == true, PauseWhenCovered = CoveredInput.IsChecked == true, PauseOnBattery = BatteryInput.IsChecked == true,
                    Fps = new[] { 15, 30, 60, 120, 144, 165, 240, 0 }[Math.Max(0, FpsInput.SelectedIndex)], RenderScale = new[] { .5, .75, 1 }[Math.Max(0, QualityInput.SelectedIndex)] });
                wallpapers.Refresh(); Status("Параметры сохранены."); return Task.CompletedTask;
            }
            finally { FillPreferences(); }
        });
    }
    private async void StartupClick(object sender, RoutedEventArgs e) => await RunAsync(() =>
    {
        try { SystemSettings.StartupEnabled = StartupInput.IsChecked == true; Status("Настройка автозапуска сохранена."); }
        finally { FillPreferences(); } return Task.CompletedTask;
    });
    private SystemSettings PlatformSettings => system ?? throw new IOException("Не удалось прочитать резервные настройки панели. Исходный файл сохранён.");
    internal Task StartTaskbarBehaviorAsync() => behaviorUpdate = RestoreTaskbarBehaviorOnStartAsync();

    private async Task RestoreTaskbarBehaviorOnStartAsync()
    {
        if (system is null) return;
        SetBehaviorControls(enabled: false);
        try { await system.ApplyOnStartAsync(windowsAppearance.Begin); }
        catch (Exception error) { if (!Quitting) SetBehaviorStatus(error.Message, error: true); }
        finally
        {
            if (route == "taskbar" && TaskbarBehaviorTab.IsChecked == true && !Quitting)
            {
                try { await ReadBehaviorAsync(); }
                catch (Exception error) { if (!Quitting) SetBehaviorStatus(error.Message, error: true); }
            }
            SetBehaviorControls(enabled: true);
        }
    }

    private void TaskbarBehaviorTabChecked(object sender, RoutedEventArgs e)
    {
        if (ready && route == "taskbar") RefreshBehavior();
    }

    private void SetBehaviorControls(bool enabled)
    {
        TaskbarBehaviorControls.IsEnabled = enabled;
        RestoreTaskbarBehaviorButton.IsEnabled = enabled;
    }

    private void SetBehaviorStatus(string? message, bool error = false)
    {
        TaskbarBehaviorStatus.Text = message;
        TaskbarBehaviorStatus.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        TaskbarBehaviorStatus.SetResourceReference(TextBlock.ForegroundProperty, error ? "ErrorBrush" : "MutedBrush");
    }

    private void RefreshBehavior()
    {
        if (!Quitting && behaviorUpdate.IsCompleted && behaviorRefresh.IsCompleted)
            behaviorRefresh = RunBehaviorAsync();
    }

    private async Task ReadBehaviorAsync()
    {
        var (settings, legacy) = await Task.Run(() =>
        {
            var platform = PlatformSettings;
            return (platform.ReadTaskbar(), platform.LegacyAvailable || platform.CanRestoreLegacy ? platform.ReadLegacy() : null);
        });
        if (Quitting) return;
        fillingBehavior = true;
        try
        {
            AlignmentInput.SelectedIndex = settings.Alignment < AlignmentInput.Items.Count ? settings.Alignment : -1;
            SearchInput.SelectedIndex = settings.Search < SearchInput.Items.Count ? settings.Search : -1;
            AutoHideInput.IsEnabled = settings.AutoHide.HasValue;
            AutoHideInput.IsChecked = settings.AutoHide == true;
            TaskViewInput.IsChecked = settings.TaskView;
            LegacyPanel.Visibility = legacy is not null ? Visibility.Visible : Visibility.Collapsed;
            if (legacy is not null)
            {
                LegacyHeight.Value = legacy.Height;
                LegacyIcon.Value = legacy.Icon;
                LegacyButton.Value = legacy.Button;
                LegacySmallIcon.Value = legacy.SmallIcon;
                LegacySmallButton.Value = legacy.SmallButton;
            }
            if (!settings.AutoHide.HasValue) SetBehaviorStatus("Автоскрытие недоступно, пока Проводник Windows не отвечает.", error: true);
        }
        finally { fillingBehavior = false; }
    }

    private async Task RunBehaviorAsync(Func<Task<string>>? change = null)
    {
        SetBehaviorControls(enabled: false);
        SetBehaviorStatus(change is null ? null : "Обновляем параметры панели Windows…");
        string? failure = null;
        string? message = null;
        try
        {
            if (change is not null) message = await change();
        }
        catch (Exception error) { failure = error.Message; }
        try
        {
            if (!Quitting)
            {
                await ReadBehaviorAsync();
                if (failure is not null) SetBehaviorStatus(failure, error: true);
                else if (message is not null && AutoHideInput.IsEnabled) SetBehaviorStatus(message);
            }
        }
        catch (Exception error) { if (!Quitting) SetBehaviorStatus(failure ?? error.Message, error: true); }
        finally { SetBehaviorControls(enabled: true); }
    }

    private void BehaviorChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || Quitting || !behaviorUpdate.IsCompleted || !behaviorRefresh.IsCompleted ||
            fillingBehavior || sender is not FrameworkElement { Tag: string key }) return;
        JsonNode? value = sender switch
        {
            ComboBox { SelectedIndex: >= 0 } choice => JsonValue.Create(choice.SelectedIndex),
            CheckBox toggle when key == "autoHide" => JsonValue.Create(toggle.IsChecked == true),
            CheckBox toggle => JsonValue.Create(toggle.IsChecked == true ? 1 : 0),
            _ => null
        };
        if (value is not null) behaviorUpdate = RunBehaviorAsync(() => PlatformSettings.ApplyAsync(key, value, windowsAppearance.Begin));
    }

    private void RestoreBehaviorClick(object sender, RoutedEventArgs e)
    {
        if (!Quitting && behaviorUpdate.IsCompleted && behaviorRefresh.IsCompleted)
            behaviorUpdate = RunBehaviorAsync(() => PlatformSettings.RestoreAsync());
    }

    private void UpdateAppearanceStatus()
    {
        bool busy = pendingAppearance is not null || appearance.Applying || appearance.Connecting;
        bool failed = !busy && appearance.Error is not null;
        AppearanceStatus.Text = appearance.Connecting ? "Подключаемся к панели Windows…"
            : busy ? "Применяем настройки панели…"
            : appearance.Error ?? (appearance.Active && appearance.ActiveEffect != TaskbarIconEffect.Off ? "Оформление и анимация значков применены."
            : appearance.Active ? "Оформление применено к панели Windows."
            : appearance.ActiveEffect != TaskbarIconEffect.Off ? "Анимация значков включена."
            : appearance.Available ? "Панель Windows использует своё оформление." : "Для оформления нужен модуль панели Windows 11 x64.");
        AppearanceStatus.SetResourceReference(TextBlock.ForegroundProperty, failed ? "ErrorBrush" : "MutedBrush");
        RetryAppearanceButton.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RetryAppearanceClick(object sender, RoutedEventArgs e)
    {
        if (Quitting || !appearanceUpdates.IsCompleted) return;
        var next = failedAppearance ?? appearance.Settings;
        FillAppearance(next);
        QueueAppearance(next);
    }

    private void FillAppearance(AppearanceSettings? settings = null)
    {
        var value = settings ?? appearance.Settings;
        fillingAppearance = true;
        AppearanceEnabled.IsChecked = value.Enabled;
        IconEffectInput.SelectedIndex = (int)value.Effect;
        SetAppearanceSizes(value.Height, value.Icon, value.Button);
        taskbarColor = value.Color;
        TaskbarMaterialInput.SelectedIndex = value.Glass ? 2 : value.Gradient ? 1 : 0;
        GlassOutlineInput.IsChecked = value.GlassOutline;
        WallpaperColorsInput.IsChecked = value.MatchWallpaperColors;
        glassColor = value.GlassColor;
        OpacityInput.Value = value.Opacity;
        RadiusInput.Value = value.Radius;
        HideWidgetsInput.IsChecked = value.HideWidgets;
        fillingAppearance = false;
        UpdateAppearanceStatus();
        UpdateTaskbarPreview(value);
    }
    private void SetAppearanceSizes(int height, int icon, int button)
    {
        HeightInput.Value = height;
        int maxIcon = Math.Min(64, height - 8);
        icon = Math.Min(icon, maxIcon);
        // Set values as well as constraints so that relaxing a bound does not
        // restore a previously coerced value.
        IconInput.Maximum = maxIcon;
        IconInput.Value = icon;
        ButtonInput.Minimum = Math.Max(28, icon);
        ButtonInput.Value = Math.Max(button, icon);
    }
    private void UpdateTaskbarPreview(AppearanceSettings value)
    {
        bool automatic = value.UsesWallpaperColors();
        bool matched = automatic && appearance.MatchedColors is not null;
        value = value.WithWallpaperColors(appearance.MatchedColors);
        var previous = taskbarPreview?.Settings;
        var preview = (value, automatic, matched);
        if (taskbarPreview == preview) return;
        taskbarPreview = preview;
        ColorValue.Text = value.Color;
        GlassColorValue.Text = value.GlassColor;
        ColorButton.IsEnabled = GlassColorButton.IsEnabled = !matched;
        WallpaperColorsStatus.Visibility = automatic ? Visibility.Visible : Visibility.Collapsed;
        WallpaperColorsStatus.Text = matched ? "Цвета из активных обоев." : "Ручные цвета, пока оттенки обоев недоступны.";
        var color = (Color)ColorConverter.ConvertFromString(value.Color);
        var end = (Color)ColorConverter.ConvertFromString(value.GlassColor);
        if (previous?.Color != value.Color) ColorSwatch.Background = new SolidColorBrush(color);
        if (previous?.GlassColor != value.GlassColor) GlassSwatch.Background = new SolidColorBrush(end);
        GlassColors.Visibility = value.Glass || value.Gradient ? Visibility.Visible : Visibility.Collapsed;
        GlassOutlineInput.Visibility = value.Glass ? Visibility.Visible : Visibility.Collapsed;
        TaskbarSample.Height = value.Height;
        double glassRadius = Math.Min(value.Height / 2.0, value.Radius);
        TaskbarSample.CornerRadius = new CornerRadius(value.Glass ? glassRadius : value.Radius);
        TaskbarGlassArea.Visibility = value.Glass && value.Opacity != 0 ? Visibility.Visible : Visibility.Collapsed;
        if (value.Glass)
        {
            TaskbarSample.Background = Brushes.Transparent;
            TaskbarGlassArea.Opacity = value.Opacity / 100.0;
            TaskbarGlassLayer.Configure(color, end, glassRadius, value.GlassOutline);
            ClipTaskbarGlass();
        }
        else if (previous is null || previous.Color != value.Color || previous.GlassColor != value.GlassColor ||
            previous.Opacity != value.Opacity || previous.Glass || previous.Gradient != value.Gradient)
        {
            color.A = (byte)((value.Opacity * 255 + 50) / 100);
            end.A = color.A;
            TaskbarSample.Background = value.Gradient ? new LinearGradientBrush(color, end, 0) : new SolidColorBrush(color);
        }
        WidgetsSample.Visibility = value.HideWidgets ? Visibility.Collapsed : Visibility.Visible;
        if (previous?.Button != value.Button || previous?.Icon != value.Icon)
        {
            foreach (Border button in TaskbarSampleIcons.Children)
            {
                button.Width = value.Button;
                if (button.Child is Border icon) icon.Width = icon.Height = value.Icon;
            }
        }
        if (previous?.Effect != value.Effect || previous?.Height != value.Height || previous?.Icon != value.Icon ||
            previous?.Enabled != value.Enabled) UpdateTaskbarSampleEffects(value.Effect);
    }

    private void TaskbarGlassSizeChanged(object sender, SizeChangedEventArgs e) => ClipTaskbarGlass();

    private void ClipTaskbarGlass()
    {
        double radius = TaskbarSample.CornerRadius.TopLeft;
        var next = (TaskbarGlassArea.RenderSize, radius);
        if (taskbarClip == next) return;
        var clip = new RectangleGeometry(new Rect(next.RenderSize), radius, radius);
        clip.Freeze();
        TaskbarGlassArea.Clip = clip;
        taskbarClip = next;
    }

    private void SetTaskbarSampleHover(Border? hovered)
    {
        taskbarSampleHover = hovered;
        UpdateTaskbarSampleEffects(SelectedIconEffect);
    }

    private TaskbarIconEffect SelectedIconEffect => (TaskbarIconEffect)Math.Max(0, IconEffectInput.SelectedIndex);

    internal void UpdateTaskbarSampleEffects(TaskbarIconEffect effect)
    {
        int hovered = taskbarSampleHover is null ? -1 : TaskbarSampleIcons.Children.IndexOf(taskbarSampleHover);
        for (int index = 0; index < TaskbarSampleIcons.Children.Count; index++)
        {
            var icon = (Border)((Border)TaskbarSampleIcons.Children[index]).Child;
            double distance = AppearanceEnabled.IsChecked == true ? Math.Clamp((TaskbarSample.Height - icon.Height) / 2 - 1, 2, 5) : 5;
            bool selected = index == hovered;
            bool adjacent = hovered >= 0 && Math.Abs(index - hovered) == 1;
            (double scale, double angle, double y) = effect switch
            {
                TaskbarIconEffect.Lift when selected => (1, 0, -distance),
                TaskbarIconEffect.Carousel when selected => (1, 0, -distance),
                TaskbarIconEffect.Carousel when adjacent => (.97, index < hovered ? 8 : -8, -.36 * distance),
                TaskbarIconEffect.Zoom when selected => (1.14, 0, 0),
                _ => (1, 0, 0)
            };
            if (icon.RenderTransform is not TransformGroup transform)
            {
                if (scale == 1 && angle == 0 && y == 0) continue;
                transform = new TransformGroup { Children = { new ScaleTransform(), new RotateTransform(), new TranslateTransform() } };
                icon.RenderTransformOrigin = new Point(.5, .5);
                icon.RenderTransform = transform;
            }
            bool useMotion = effect != TaskbarIconEffect.Off && SystemParameters.ClientAreaAnimation;
            int duration = selected || (effect == TaskbarIconEffect.Carousel && adjacent) ? 120 : 170;
            AnimatePreviewProperty(transform.Children[0], ScaleTransform.ScaleXProperty, scale, duration, useMotion);
            AnimatePreviewProperty(transform.Children[0], ScaleTransform.ScaleYProperty, scale, duration, useMotion);
            AnimatePreviewProperty(transform.Children[1], RotateTransform.AngleProperty, angle, duration, useMotion);
            AnimatePreviewProperty(transform.Children[2], TranslateTransform.YProperty, y, duration, useMotion);
        }
    }

    private static void AnimatePreviewProperty(Transform target, DependencyProperty property, double value, int duration, bool animate)
    {
        if (Equals(target.GetAnimationBaseValue(property), value) && (animate || !target.HasAnimatedProperties)) return;
        double before = (double)target.GetValue(property);
        target.SetValue(property, value);
        target.BeginAnimation(property, animate && before != value
            ? new DoubleAnimation(before, value, TimeSpan.FromMilliseconds(duration))
            {
                FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            }
            : null);
    }
    private static int Number(Slider input) => (int)Math.Round(input.Value);
    private AppearanceSettings ReadAppearance() => new()
    {
        Enabled = AppearanceEnabled.IsChecked == true,
        IconEffect = SelectedIconEffect,
        Height = Number(HeightInput),
        Icon = Number(IconInput),
        Button = Number(ButtonInput),
        Color = taskbarColor,
        Glass = TaskbarMaterialInput.SelectedIndex == 2,
        Gradient = TaskbarMaterialInput.SelectedIndex == 1,
        GlassOutline = GlassOutlineInput.IsChecked == true,
        GlassColor = glassColor,
        MatchWallpaperColors = WallpaperColorsInput.IsChecked == true,
        Opacity = Number(OpacityInput),
        Radius = Number(RadiusInput),
        HideWidgets = HideWidgetsInput.IsChecked == true
    };
    private void AppearanceChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || fillingAppearance) return;
        if (ReferenceEquals(sender, TaskbarMaterialInput) || ReferenceEquals(sender, WallpaperColorsInput) || ReferenceEquals(sender, AppearanceEnabled))
            UnlinkThemeTaskbar();
        if (ReferenceEquals(sender, HeightInput) || ReferenceEquals(sender, IconInput))
        {
            fillingAppearance = true;
            SetAppearanceSizes(Number(HeightInput), Number(IconInput), Number(ButtonInput));
            fillingAppearance = false;
        }
        QueueAppearance();
    }
    private void QueueAppearance(AppearanceSettings? settings = null)
    {
        if (Quitting) return;
        var value = settings ?? ReadAppearance();
        if (ready) UpdateTaskbarPreview(value);
        pendingAppearance = value;
        UpdateAppearanceStatus();
        if (appearanceUpdates.IsCompleted) appearanceUpdates = ApplyAppearanceUpdatesAsync();
    }
    private async Task ApplyAppearanceUpdatesAsync()
    {
        // Let WPF finish the current input/layout update before sending its last value.
        // Requests that arrive while Explorer is busy replace the pending value.
        await Dispatcher.Yield(DispatcherPriority.Render);
        while (!Quitting && pendingAppearance is not null)
        {
            var next = pendingAppearance;
            pendingAppearance = null;
            var palette = next.UsesWallpaperColors() ? await wallpapers.ReadColorsAsync() : null;
            if (Quitting) break;
            if (pendingAppearance is not null) continue;
            if (next == appearance.Settings && palette == appearance.MatchedColors && appearance.Error is null &&
                next.Enabled == appearance.Active && next.Effect == appearance.ActiveEffect)
            {
                UpdateAppearanceStatus();
                continue;
            }

            AppearanceStatus.Text = "Обновление оформления…";
            string? previousError = appearance.Error;
            try
            {
                await appearance.ApplyAsync(next, palette);
                failedAppearance = null;
                if (ready && pendingAppearance is null) UpdateTaskbarPreview(next);
                if (previousError is not null && StatusText.Text == previousError)
                    Status("Настройки оформления сохранены.");
            }
            catch (Exception error)
            {
                if (Quitting) break;
                if (pendingAppearance is null)
                {
                    failedAppearance = next;
                    if (ready) FillAppearance();
                    Status(appearance.Error ?? error.Message, true);
                }
            }
            UpdateAppearanceStatus();
        }
    }
    internal Task FinishTaskbarUpdatesAsync() => Task.WhenAll(appearanceUpdates, behaviorUpdate, behaviorRefresh);
    private void PresetClick(object sender, RoutedEventArgs e)
    {
        var (height, icon, button) = ((Button)sender).Tag switch
        {
            "compact" => (36, 20, 36),
            "large" => (64, 40, 52),
            _ => (48, 24, 44)
        };
        fillingAppearance = true;
        SetAppearanceSizes(height, icon, button);
        fillingAppearance = false;
        QueueAppearance();
    }
    private void ColorClick(object sender, RoutedEventArgs e) => PickTaskbarColor(second: false);
    private void GlassColorClick(object sender, RoutedEventArgs e) => PickTaskbarColor(second: true);
    private void PickTaskbarColor(bool second)
    {
        var dialog = new Views.ColorPicker(second ? glassColor : taskbarColor) { Owner = this };
        TrackWindowFrame(dialog);
        if (dialog.ShowDialog() != true) return;
        SetTaskbarColor(dialog.SelectedColor, second);
    }
    internal void SetTaskbarColor(string color, bool second)
    {
        UnlinkThemeTaskbar();
        if (second) glassColor = color;
        else taskbarColor = color;
        QueueAppearance();
    }
    private async void ApplyLegacyClick(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        try { await PlatformSettings.ApplyLegacyAsync(new(Number(LegacyHeight), Number(LegacyIcon), Number(LegacyButton), Number(LegacySmallIcon), Number(LegacySmallButton))); Status("Размеры Windhawk сохранены."); } finally { await ReadBehaviorAsync(); }
    });
    private async void RestoreLegacyClick(object sender, RoutedEventArgs e) => await RunAsync(async () => { try { await PlatformSettings.ApplyLegacyAsync(new(), true); Status("Прежние размеры возвращены."); } finally { await ReadBehaviorAsync(); } });
    private void RefreshTaskbarClick(object sender, RoutedEventArgs e) => RefreshBehavior();
    private void LegacyHelpClick(object sender, RoutedEventArgs e) => OpenTarget("https://windhawk.net/mods/taskbar-icon-size");
    private void OpenWindowsClick(object sender, RoutedEventArgs e) => OpenTarget("ms-settings:taskbar");
    private void CopyDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(wallpapers.DiagnosticReport() + "\n\n" + appearance.DiagnosticReport()); Status("Диагностика скопирована. Код и названия ваших обоев в неё не входят."); }
        catch (Exception error) { Status(error.Message, true); }
    }
    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void HideClick(object sender, RoutedEventArgs e) => Hide();
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (windowBlurSaveTimer.IsEnabled) SaveWindowPreferences();
        if (!Quitting) { e.Cancel = true; Hide(); }
    }
    internal bool ConfirmExit() => !dirty || MessageBox.Show(this, "В редакторе есть несохранённые изменения. Выйти из приложения?", "MagmPaper", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
}
