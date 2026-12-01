using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using AnimaCard.Shared;
using AnimaCard.Studio.Workshop;
using Microsoft.Win32;

namespace AnimaCard.Studio;

public partial class MainWindow : Window
{
    private readonly EngineClient _client = new();
    private readonly LocalLibrary _library = new();
    private readonly WorkshopClient _workshop = new();
    private readonly SteamCmdDownloader _downloader = new();

    private readonly List<LayerInfo> _layers = new();
    private readonly Dictionary<string, Border> _desktopCards = new();
    private readonly Dictionary<string, Border> _libraryCards = new();
    private readonly Dictionary<string, Border> _shopCards = new();
    private readonly Dictionary<string, Image> _shopThumbImages = new();
    private readonly Dictionary<string, Image> _libraryThumbImages = new();
    private readonly Dictionary<string, Image> _desktopThumbImages = new();
    private readonly Dictionary<string, WorkshopItem> _shopItems = new();
    private readonly Dictionary<string, BitmapImage> _thumbCache = new(StringComparer.OrdinalIgnoreCase);

    private string? _selectedLayerId;
    private bool _syncing;

    // C3: debounce de sliders (~120 ms): los ValueChanged llegan decenas de
    // veces por segundo al arrastrar; solo se envía el último valor.
    private System.Windows.Threading.DispatcherTimer? _sliderDebounceTimer;
    private UpdateLayerPayload? _pendingSliderUpdate;
    private bool _layersVisible = true;

    // Estado de la tienda
    private CancellationTokenSource? _shopLoadCts;
    private string _activeSort = "trend";
    private int _shopPage;
    private bool _shopLoading;
    private bool _shopLoadedOnce;

    // Estado del modal
    private WorkshopItem? _modalWorkshopItem;
    private LibraryEntry? _modalLibraryEntry;
    private string? _modalSelectedAssetPath;
    private readonly Dictionary<string, Border> _modalSubCards = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _downloadCts;
    private bool _downloading;

    // Bóveda de animaciones ocultas (siempre arranca bloqueada; la clave AES solo vive en RAM)
    private bool _vaultUnlocked;
    private bool _vaultSetupMode;
    private string? _pendingHideEntryId;
    private byte[]? _vaultKey;

    private static readonly Regex HtmlTag = new("<[^>]+>", RegexOptions.Compiled);

    public MainWindow()
    {
        InitializeComponent();

        SourceInitialized += (_, _) => WindowBackdrop.ApplyAcrylic(this);
        Loaded += async (_, _) => await InitialLoadAsync();
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (VaultModalOverlay.Visibility == Visibility.Visible) CloseVaultModal();
            else if (LayerModalOverlay.Visibility == Visibility.Visible) CloseLayerModal();
            else if (ModalOverlay.Visibility == Visibility.Visible && !_downloading) CloseModal();
        };
        Closed += (_, _) =>
        {
            // C3: enviar el último valor de slider pendiente antes de cerrar.
            _sliderDebounceTimer?.Stop();
            var pendingSlider = _pendingSliderUpdate;
            _pendingSliderUpdate = null;
            if (pendingSlider is not null) PushUpdate(pendingSlider);
            try { _shopLoadCts?.Cancel(); } catch { }
            try { _downloadCts?.Cancel(); } catch { }
            ClearVaultKey();
            VaultSecurity.WipeUnlockedSession();
            _workshop.Dispose();
            _client.Dispose();
        };

        _client.LayersChanged += layers => Dispatcher.BeginInvoke(() => RenderDesktopLayers(layers));
        _client.EngineMessage += msg => Dispatcher.BeginInvoke(() => StatusText.Text = msg);
        _client.EditorModeChanged += enabled => Dispatcher.BeginInvoke(() => SetEditorChecked(enabled));
    }

    // ---------- controles de ventana y pestañas ----------

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnTabChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;

        DesktopView.Visibility = TabDesktop.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        LibraryView.Visibility = TabLibrary.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ShopView.Visibility = TabShop.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (TabDesktop.IsChecked == true) UpdateGridColumns(DesktopScroll, DesktopCardsPanel);
        if (TabLibrary.IsChecked == true) { RenderLibrary(); UpdateGridColumns(LibraryScroll, LibraryCardsPanel); }
        if (TabShop.IsChecked == true)
        {
            UpdateGridColumns(ShopScroll, ShopCardsPanel);
            if (!_shopLoadedOnce)
            {
                _shopLoadedOnce = true;
                _ = LoadShopPageAsync(1);
            }
        }
    }

    // ---------- carga inicial y motor ----------

    private async Task InitialLoadAsync()
    {
        VaultSecurity.WipeUnlockedSession();

        if (!await _client.EnsureConnectedAsync())
        {
            ConnBadge.Text = "● DESCONECTADO";
            ConnBadge.Foreground = (Brush)FindResource("AccentPinkBrush");
            StatusText.Text = "Aplicador no disponible. Revisa %APPDATA%\\AnimaCard\\engine.log";
            return;
        }

        ConnBadge.Text = "● MOTOR ACTIVO";
        ConnBadge.Foreground = (Brush)FindResource("GreenBrush");

        await RefreshDesktopAsync();
        RenderLibrary();
        StatusText.Text = "Aplicador conectado. Las animaciones siguen vivas al cerrar esta ventana.";
        await SyncEngineStateAsync();
    }

    private async Task SyncEngineStateAsync()
    {
        var response = await _client.SendAsync(IpcContract.Ping);
        if (!response.Ok || response.Payload is not JsonElement payload) return;

        try
        {
            bool editor = payload.TryGetProperty("editorMode", out var ev) && ev.GetBoolean();
            bool bottom = payload.TryGetProperty("overlayAtBottom", out var bv) && bv.GetBoolean();
            bool visible = !payload.TryGetProperty("layersVisible", out var vv) || vv.GetBoolean();
            int fps = payload.TryGetProperty("targetFps", out var fv) ? fv.GetInt32() : 30;

            SetLayersVisible(visible);
            SetEditorChecked(editor);
            _syncing = true;
            ChkLevelBottom.IsChecked = bottom;
            ChkAutoStart.IsChecked = IsAutoStartEnabled();
            FpsCombo.SelectedIndex = fps <= 24 ? 0 : fps >= 60 ? 2 : 1;
            _syncing = false;
        }
        catch { }
    }

    private async Task RefreshDesktopAsync()
    {
        var response = await _client.SendAsync(IpcContract.ListLayers);
        if (!response.Ok) { StatusText.Text = $"Error: {response.Error}"; return; }

        var json = JsonSerializer.Serialize(response.Payload, IpcJson.Options);
        var layers = JsonSerializer.Deserialize<List<LayerInfo>>(json, IpcJson.Options) ?? new();
        RenderDesktopLayers(layers);
    }

    // ---------- pestaña Escritorio ----------

    private void RenderDesktopLayers(IReadOnlyList<LayerInfo> layers)
    {
        _layers.Clear();
        _layers.AddRange(layers);
        if (_selectedLayerId is not null && !_layers.Any(l => l.Id == _selectedLayerId))
            _selectedLayerId = null;

        DesktopCardsPanel.Children.Clear();
        _desktopCards.Clear();
        _desktopThumbImages.Clear();

        foreach (var layer in layers)
        {
            string badge = !layer.Visible ? "OCULTA"
                : layer.Locked ? "FIJADA"
                : layer.ClickThrough ? "CLIC LIBRE"
                : layer.Format;

            Color badgeColor = !layer.Visible ? Color.FromRgb(104, 114, 152)
                : layer.Locked ? Color.FromRgb(236, 72, 153)
                : Color.FromRgb(56, 189, 248);

            var sub = $"{layer.Width}×{layer.Height} · {(layer.Fps > 0 ? layer.Fps.ToString("0.#") + " fps" : "estática")}";
            var (card, img) = BuildCard(layer.Name, sub, badge, badgeColor, layer.Id == _selectedLayerId);

            string id = layer.Id;
            card.MouseLeftButtonDown += (_, _) => SelectDesktopLayer(id);

            _desktopCards[id] = card;
            _desktopThumbImages[id] = img;
            DesktopCardsPanel.Children.Add(card);

            _ = LoadLocalThumbAsync(layer.Path, img);
        }

        UpdateInspector();
        StatusText.Text = $"{layers.Count} animación(es) activas en el escritorio.";
    }

    private void SelectDesktopLayer(string id)
    {
        _selectedLayerId = id;
        foreach (var (cid, card) in _desktopCards)
            SetCardSelected(card, cid == id);
        UpdateInspector();
        OpenLayerModal();
    }

    private void OpenLayerModal()
    {
        var layer = SelectedLayer;
        if (layer is null) return;

        LayerModalPreview.Source = _desktopThumbImages.TryGetValue(layer.Id, out var img) ? img.Source : null;
        _ = LoadLocalThumbAsync(layer.Path, LayerModalPreview, decodeWidth: 360);
        MainContentRoot.Effect = new BlurEffect { Radius = 8, RenderingBias = RenderingBias.Performance };
        LayerModalOverlay.Visibility = Visibility.Visible;
    }

    private void CloseLayerModal()
    {
        LayerModalOverlay.Visibility = Visibility.Collapsed;
        if (ModalOverlay.Visibility != Visibility.Visible)
            MainContentRoot.Effect = null;
    }

    private void OnCloseLayerModalClick(object sender, RoutedEventArgs e) => CloseLayerModal();
    private void OnLayerModalBackdropClick(object sender, MouseButtonEventArgs e) => CloseLayerModal();

    private LayerInfo? SelectedLayer =>
        _selectedLayerId is null ? null : _layers.FirstOrDefault(l => l.Id == _selectedLayerId);

    private void UpdateInspector()
    {
        var layer = SelectedLayer;
        _syncing = true;
        try
        {
            if (layer is null)
            {
                if (LayerModalOverlay.Visibility == Visibility.Visible) CloseLayerModal();
                return;
            }

            SelectedNameText.Text = layer.Name;
            SelectedMetaText.Text = $"{layer.Width}×{layer.Height} px · {layer.Format}\n" +
                                    $"{layer.FrameCount} frames · {(layer.Fps > 0 ? layer.Fps.ToString("0.#") + " fps" : "estática")}";
            SelectedPathText.Text = layer.Path;

            double scalePct = Math.Round(layer.Scale * 100);
            double opPct = Math.Round(layer.Opacity * 100);
            double spPct = Math.Round(layer.Speed * 100);

            ScaleSlider.Value = Math.Clamp(scalePct, ScaleSlider.Minimum, ScaleSlider.Maximum);
            ScaleValueText.Text = $"{scalePct:0}%";
            OpacitySlider.Value = Math.Clamp(opPct, 0, 100);
            OpacityValueText.Text = $"{opPct:0}%";
            SpeedSlider.Value = Math.Clamp(spPct, SpeedSlider.Minimum, SpeedSlider.Maximum);
            SpeedValueText.Text = $"{spPct:0}%";
            PosXBox.Text = Math.Round(layer.X).ToString("0");
            PosYBox.Text = Math.Round(layer.Y).ToString("0");
            ChkVisible.IsChecked = layer.Visible;
            ChkLocked.IsChecked = layer.Locked;
            ChkThrough.IsChecked = layer.ClickThrough;
        }
        finally { _syncing = false; }
    }

    private void PushUpdate(UpdateLayerPayload payload)
    {
        if (_syncing || _selectedLayerId is null) return;
        payload.Id = _selectedLayerId;
        _ = _client.SendAsync(IpcContract.UpdateLayer, payload);
    }

    /// <summary>C3: envía cambios de slider con debounce de ~120 ms. Coalesca
    /// por propiedad (Scale/Opacity/Speed) para no perder el valor final de un
    /// slider si se mueve otro distinto dentro de la ventana de debounce.</summary>
    private void PushSliderUpdate(UpdateLayerPayload payload)
    {
        if (_syncing || _selectedLayerId is null) return;

        if (_pendingSliderUpdate is null || _pendingSliderUpdate.Id != _selectedLayerId)
        {
            // Capa distinta a la del valor pendiente: enviar lo pendiente ya mismo.
            var stale = _pendingSliderUpdate;
            _pendingSliderUpdate = null;
            if (stale is not null) PushUpdate(stale);
            _pendingSliderUpdate = new UpdateLayerPayload { Id = _selectedLayerId };
        }

        if (payload.Scale is not null) _pendingSliderUpdate.Scale = payload.Scale;
        if (payload.Opacity is not null) _pendingSliderUpdate.Opacity = payload.Opacity;
        if (payload.Speed is not null) _pendingSliderUpdate.Speed = payload.Speed;

        if (_sliderDebounceTimer is null)
        {
            _sliderDebounceTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(120),
            };
            _sliderDebounceTimer.Tick += (_, _) =>
            {
                _sliderDebounceTimer.Stop();
                if (_syncing) { _sliderDebounceTimer.Start(); return; }
                var pending = _pendingSliderUpdate;
                _pendingSliderUpdate = null;
                if (pending is not null) PushUpdate(pending);
            };
        }
        _sliderDebounceTimer.Stop();
        _sliderDebounceTimer.Start();
    }

    private void OnNudgeClick(object sender, RoutedEventArgs e)
    {
        var layer = SelectedLayer;
        if (layer is null || sender is not Button b || b.Tag is not string tag) return;
        var parts = tag.Split(',');
        double dx = double.Parse(parts[0]), dy = double.Parse(parts[1]);
        PushUpdate(new UpdateLayerPayload { X = layer.X + dx, Y = layer.Y + dy });
    }

    private void OnScaleSmallerClick(object sender, RoutedEventArgs e)
    {
        var layer = SelectedLayer;
        if (layer is not null) PushUpdate(new UpdateLayerPayload { Scale = Math.Clamp(layer.Scale / 1.1, 0.05, 8.0) });
    }

    private void OnScaleBiggerClick(object sender, RoutedEventArgs e)
    {
        var layer = SelectedLayer;
        if (layer is not null) PushUpdate(new UpdateLayerPayload { Scale = Math.Clamp(layer.Scale * 1.1, 0.05, 8.0) });
    }

    private void OnFitClick(object sender, RoutedEventArgs e) => PushUpdate(new UpdateLayerPayload { FitToMonitor = true });

    private void OnScaleSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ScaleValueText is null) return;
        ScaleValueText.Text = $"{Math.Round(e.NewValue):0}%";
        PushSliderUpdate(new UpdateLayerPayload { Scale = e.NewValue / 100.0 });
    }

    private void OnOpacitySliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (OpacityValueText is null) return;
        OpacityValueText.Text = $"{Math.Round(e.NewValue):0}%";
        PushSliderUpdate(new UpdateLayerPayload { Opacity = e.NewValue / 100.0 });
    }

    private void OnSpeedSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SpeedValueText is null) return;
        SpeedValueText.Text = $"{Math.Round(e.NewValue):0}%";
        PushSliderUpdate(new UpdateLayerPayload { Speed = e.NewValue / 100.0 });
    }

    private void OnSpeedResetClick(object sender, RoutedEventArgs e) => SpeedSlider.Value = 100;

    private void OnPosKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) CommitPosition();
    }
    private void OnPosLostFocus(object sender, RoutedEventArgs e) => CommitPosition();

    private void CommitPosition()
    {
        if (_syncing || _selectedLayerId is null) return;
        if (double.TryParse(PosXBox.Text, out var x) && double.TryParse(PosYBox.Text, out var y))
            PushUpdate(new UpdateLayerPayload { X = x, Y = y });
    }

    private void OnFrontClick(object sender, RoutedEventArgs e) => PushUpdate(new UpdateLayerPayload { ZDelta = 999 });
    private void OnBackClick(object sender, RoutedEventArgs e) => PushUpdate(new UpdateLayerPayload { ZDelta = -999 });
    private void OnVisibleClick(object sender, RoutedEventArgs e) => PushUpdate(new UpdateLayerPayload { Visible = ChkVisible.IsChecked == true });
    private void OnLockedClick(object sender, RoutedEventArgs e) => PushUpdate(new UpdateLayerPayload { Locked = ChkLocked.IsChecked == true });
    private void OnThroughClick(object sender, RoutedEventArgs e) => PushUpdate(new UpdateLayerPayload { ClickThrough = ChkThrough.IsChecked == true });

    private async void OnLevelBottomClick(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        bool bottom = ChkLevelBottom.IsChecked == true;
        await _client.SendAsync(IpcContract.SetOverlayLevel, new { bottom });
        StatusText.Text = bottom ? "Animaciones en el fondo: otras ventanas las tapan." : "Animaciones por encima de las ventanas.";
    }

    private async void OnEditorClick(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        bool enabled = ChkEditor.IsChecked == true;
        await _client.SendAsync(IpcContract.SetEditorMode, new { enabled });
        StatusText.Text = enabled ? "Modo edición activo en el escritorio." : "Modo edición desactivado.";
    }

    private async void OnFpsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _syncing) return;
        int fps = FpsCombo.SelectedIndex switch { 0 => 24, 2 => 60, _ => 30 };
        await _client.SendAsync(IpcContract.SetTargetFps, new { fps });
        StatusText.Text = $"Rendimiento ajustado a {fps} FPS.";
    }

    private void OnEndEditorClick(object sender, RoutedEventArgs e)
    {
        ChkEditor.IsChecked = false;
        OnEditorClick(sender, e);
    }

    private void SetEditorChecked(bool enabled)
    {
        _syncing = true;
        ChkEditor.IsChecked = enabled;
        _syncing = false;
    }

    private async void OnAddAssetClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Añadir animación",
            Filter = "Animaciones|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp;*.apng|Todos los archivos|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog(this) != true) return;

        StatusText.Text = "Cargando…";
        foreach (var file in dlg.FileNames)
            await _client.SendAsync(IpcContract.ApplyAsset, new ApplyAssetPayload { Path = file }, 120000);

        await RefreshDesktopAsync();
        await SyncEngineStateAsync();
    }

    private async void OnRemoveLayerClick(object sender, RoutedEventArgs e)
    {
        if (_selectedLayerId is null) return;
        string id = _selectedLayerId;
        CloseLayerModal();
        await _client.SendAsync(IpcContract.RemoveLayer, new UpdateLayerPayload { Id = id });
        await RefreshDesktopAsync();
    }

    private void OnToggleLayersClick(object sender, RoutedEventArgs e)
    {
        bool visible = !_layersVisible;
        SetLayersVisible(visible);
        _ = _client.SendAsync(IpcContract.SetEngineVisible, new { visible });
    }

    private const string AutoStartRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutoStartValueName = "AnimaCard";

    private static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRunKey, writable: false);
            var val = key?.GetValue(AutoStartValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch { return false; }
    }

    private void OnAutoStartClick(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        bool enable = ChkAutoStart.IsChecked == true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRunKey, writable: true);
            if (key is null) return;

            if (enable)
            {
                string enginePath = Path.Combine(AppContext.BaseDirectory, AppPaths.EngineExe);
                key.SetValue(AutoStartValueName, $"\"{enginePath}\" --minimized");
                StatusText.Text = "Inicio automático con Windows activado.";
            }
            else
            {
                key.DeleteValue(AutoStartValueName, throwOnMissingValue: false);
                StatusText.Text = "Inicio automático con Windows desactivado.";
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"No se pudo cambiar el inicio automático: {ex.Message}";
            _syncing = true;
            ChkAutoStart.IsChecked = IsAutoStartEnabled();
            _syncing = false;
        }
    }

    private void SetLayersVisible(bool visible)
    {
        _layersVisible = visible;
        BtnToggleLayers.Content = visible ? "OCULTAR TODO" : "MOSTRAR TODO";
    }

    // ---------- pestaña Biblioteca ----------

    private void RenderLibrary()
    {
        LibraryCardsPanel.Children.Clear();
        _libraryCards.Clear();
        _libraryThumbImages.Clear();

        var allEntries = _library.All();
        int hiddenCount = allEntries.Count(e => e.Hidden);
        var visibleEntries = _vaultUnlocked ? allEntries : allEntries.Where(e => !e.Hidden).ToList();

        foreach (var entry in visibleEntries)
        {
            var folder = ActiveFolderFor(entry);
            var assets = LocalLibrary.ListAssets(folder, entry.Hidden ? null : entry.AssetPath);
            bool isPack = assets.Count > 1;
            var ext = Path.GetExtension(assets.FirstOrDefault() ?? entry.AssetPath).TrimStart('.').ToUpperInvariant();

            string badge = entry.Hidden ? "🔒 OCULTA"
                : isPack ? $"{assets.Count} ANIMS"
                : (string.IsNullOrEmpty(ext) ? "LOCAL" : ext);
            Color badgeColor = entry.Hidden ? Color.FromRgb(168, 85, 247)
                : isPack ? Color.FromRgb(236, 72, 153)
                : Color.FromRgb(56, 189, 248);
            string sub = isPack ? $"{assets.Count} animaciones · {entry.SizeText}" : $"{entry.SizeText} · {entry.AddedText}";

            var (card, img) = BuildCard(entry.Title, sub, badge, badgeColor, false);
            string id = entry.Id;
            card.MouseLeftButtonDown += (_, _) => OpenLibraryModal(id);

            _libraryCards[id] = card;
            _libraryThumbImages[id] = img;
            LibraryCardsPanel.Children.Add(card);

            if (entry.Hidden && assets.Count > 0)
                _ = LoadLocalThumbAsync(assets[0], img);
            else
                _ = LoadWorkshopPreviewAsync(new WorkshopItem { Id = entry.Id, PreviewUrl = entry.PreviewUrl }, img);
        }

        if (_vaultUnlocked)
        {
            BtnToggleVault.Visibility = Visibility.Visible;
            BtnToggleVault.Content = "🔓 Bloquear ocultas";
        }
        else if (hiddenCount > 0)
        {
            BtnToggleVault.Visibility = Visibility.Visible;
            BtnToggleVault.Content = $"🔒 Ocultas ({hiddenCount})";
        }
        else
        {
            BtnToggleVault.Visibility = Visibility.Collapsed;
        }

        LibraryCountText.Text = _vaultUnlocked && hiddenCount > 0
            ? $"{visibleEntries.Count} paquete(s) ({hiddenCount} oculto(s) desbloqueado(s)) · haz clic en una tarjeta para gestionar"
            : $"{visibleEntries.Count} paquete(s) en biblioteca · haz clic en una tarjeta para ver todas sus animaciones";
    }

    private void OnRefreshLibraryClick(object sender, RoutedEventArgs e) => RenderLibrary();

    // ---------- pestaña Tienda ----------

    private void OnShopSearchClick(object sender, RoutedEventArgs e) => _ = LoadShopPageAsync(1);

    private void OnShopSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (ShopSearchPlaceholder is not null)
            ShopSearchPlaceholder.Visibility = string.IsNullOrEmpty(ShopSearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnCardsViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is ScrollViewer sv && sv.Content is System.Windows.Controls.Primitives.UniformGrid grid)
            UpdateGridColumns(sv, grid);
    }

    private static void UpdateGridColumns(ScrollViewer sv, System.Windows.Controls.Primitives.UniformGrid grid)
    {
        double width = sv.ActualWidth > 0 ? sv.ActualWidth : sv.ViewportWidth;
        if (width < 100) return;
        double usable = width - 36;
        int cols = Math.Max(3, (int)Math.Floor(usable / 195.0));
        if (grid.Columns != cols) grid.Columns = cols;
    }

    private void OnShopSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _ = LoadShopPageAsync(1);
    }

    private void OnShopSortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _activeSort = ShopSortCombo.SelectedIndex switch { 1 => "mostrecent", 2 => "popular", _ => "trend" };
        _ = LoadShopPageAsync(1);
    }

    private void OnShopPrevClick(object sender, RoutedEventArgs e) => _ = LoadShopPageAsync(_shopPage - 1);
    private void OnShopNextClick(object sender, RoutedEventArgs e) => _ = LoadShopPageAsync(_shopPage + 1);

    private async Task LoadShopPageAsync(int page)
    {
        if (_shopLoading || page < 1) return;
        _shopLoading = true;

        _shopLoadCts?.Cancel();
        _shopLoadCts = new CancellationTokenSource();
        var ct = _shopLoadCts.Token;

        BtnShopSearch.IsEnabled = BtnShopPrev.IsEnabled = BtnShopNext.IsEnabled = false;
        ShopStatusText.Text = $"Cargando página {page}…";

        try
        {
            var items = await _workshop.BrowseAsync(_activeSort, page, ShopSearchBox.Text, ct);
            ct.ThrowIfCancellationRequested();

            ShopCardsPanel.Children.Clear();
            _shopCards.Clear();
            _shopThumbImages.Clear();
            _shopItems.Clear();

            foreach (var item in items)
            {
                _shopItems[item.Id] = item;
                var libEntry = _library.Find(item.Id);
                bool inLib = libEntry is not null && (!libEntry.Hidden || _vaultUnlocked);
                var (card, img) = BuildCard(
                    item.Title,
                    item.SizeText,
                    inLib ? "EN BIBLIOTECA" : "WORKSHOP",
                    inLib ? Color.FromRgb(56, 189, 248) : Color.FromRgb(236, 72, 153),
                    false);

                string id = item.Id;
                card.MouseLeftButtonDown += (_, _) => OpenShopModal(id);

                _shopCards[id] = card;
                _shopThumbImages[id] = img;
                ShopCardsPanel.Children.Add(card);

                _ = LoadWorkshopPreviewAsync(item, img, ct);
            }

            _shopPage = page;
            ShopPageText.Text = $"Página {_shopPage}";
            ShopStatusText.Text = items.Count == 0
                ? $"La página {_shopPage} no tiene resultados."
                : $"{items.Count} animaciones · página {_shopPage} · haz clic en una tarjeta para abrir la vista previa";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ShopStatusText.Text = $"No se pudo cargar la tienda: {ex.Message}";
        }
        finally
        {
            _shopLoading = false;
            BtnShopSearch.IsEnabled = true;
            BtnShopPrev.IsEnabled = _shopPage > 1;
            BtnShopNext.IsEnabled = _shopCards.Count > 0;
        }
    }

    // ---------- MODAL CON EXPLORADOR DE PAQUETES ----------

    private void OpenLibraryModal(string id)
    {
        var entry = _library.Find(id);
        if (entry is null) return;

        _modalWorkshopItem = null;
        _modalLibraryEntry = entry;
        _modalSelectedAssetPath = null;

        ModalTitleText.Text = entry.Title;
        var activeFolder = ActiveFolderFor(entry);
        var assets = LocalLibrary.ListAssets(activeFolder, entry.Hidden ? null : entry.AssetPath);
        ModalMetaText.Text = assets.Count > 1
            ? $"{assets.Count} animaciones incluidas · {entry.SizeText} · {entry.AddedText}"
            : $"{entry.SizeText} · descargado {entry.AddedText}";
        ModalDescBox.Text = entry.Hidden
            ? $"Carpeta cifrada (AES-256-GCM):\n{VaultSecurity.GetEncryptedDir(entry.Id)}"
            : $"Carpeta local:\n{entry.Folder}";
        ModalPreviewImage.Source = _libraryThumbImages.TryGetValue(id, out var img) ? img.Source : null;
        ModalProgressBar.Value = 0;
        ModalStatusText.Text = "";

        ShowModal();
    }

    private void OpenShopModal(string id)
    {
        if (!_shopItems.TryGetValue(id, out var item)) return;

        _modalWorkshopItem = item;
        var libEntry = _library.Find(id);
        _modalLibraryEntry = libEntry is not null && (!libEntry.Hidden || _vaultUnlocked) ? libEntry : null;
        _modalSelectedAssetPath = null;

        ModalTitleText.Text = item.Title;
        ModalMetaText.Text = $"{item.SizeText} · {item.Views:N0} visitas · {item.Subscriptions:N0} suscr.";
        ModalDescBox.Text = CleanDescription(item.Description);
        ModalPreviewImage.Source = _shopThumbImages.TryGetValue(id, out var img) ? img.Source : null;
        ModalProgressBar.Value = 0;
        ModalStatusText.Text = "";

        ShowModal();
    }

    private void ShowModal()
    {
        RefreshModalState();
        MainContentRoot.Effect = new BlurEffect { Radius = 8, RenderingBias = RenderingBias.Performance };
        ModalOverlay.Visibility = Visibility.Visible;
    }

    private void CloseModal()
    {
        if (_downloading) return;
        ModalOverlay.Visibility = Visibility.Collapsed;
        MainContentRoot.Effect = null;
    }

    private void OnCloseModalClick(object sender, RoutedEventArgs e) => CloseModal();
    private void OnModalBackdropClick(object sender, MouseButtonEventArgs e) => CloseModal();
    private void OnModalCardClick(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void RefreshModalState()
    {
        bool inLib = _modalLibraryEntry is not null;
        bool isShop = _modalWorkshopItem is not null;

        ModalBadgeText.Text = inLib ? "EN BIBLIOTECA" : "WORKSHOP";
        ModalBadgeBorder.Background = (Brush)FindResource(inLib ? "AccentVioletBrush" : "AccentPinkBrush");

        BtnModalDownload.Visibility = isShop ? Visibility.Visible : Visibility.Collapsed;
        if (isShop)
        {
            BtnModalDownload.Content = _downloading
                ? "Descargando…"
                : inLib ? "↓ Redescargar" : $"↓ Descargar ({_modalWorkshopItem!.SizeText})";
            BtnModalDownload.IsEnabled = !_downloading;
        }

        BtnModalRemove.Visibility = !isShop && inLib ? Visibility.Visible : Visibility.Collapsed;
        BtnModalHide.Visibility = inLib ? Visibility.Visible : Visibility.Collapsed;
        if (inLib)
        {
            BtnModalHide.Content = _modalLibraryEntry!.Hidden ? "👁 Mostrar en biblioteca" : "🔒 Ocultar";
            BtnModalHide.IsEnabled = !_downloading;
        }
        BtnModalFolder.IsEnabled = inLib && !_downloading;
        BtnModalCancel.Visibility = _downloading ? Visibility.Visible : Visibility.Collapsed;

        PopulateModalPackStrip();
        BtnModalApply.IsEnabled = !_downloading && !string.IsNullOrEmpty(_modalSelectedAssetPath);
    }

    private void PopulateModalPackStrip()
    {
        ModalPackStrip.Children.Clear();
        _modalSubCards.Clear();

        if (_modalLibraryEntry is null)
        {
            ModalPackHeader.Text = "ANIMACIONES EN ESTE PAQUETE  ·  Descarga el paquete para ver todas las animaciones incluidas";
            _modalSelectedAssetPath = null;
            return;
        }

        var activeFolder = ActiveFolderFor(_modalLibraryEntry);
        var assets = LocalLibrary.ListAssets(activeFolder, _modalLibraryEntry.Hidden ? null : _modalLibraryEntry.AssetPath);
        ModalPackHeader.Text = assets.Count == 1
            ? "ANIMACIONES EN ESTE PAQUETE (1 archivo)"
            : $"ANIMACIONES EN ESTE PAQUETE ({assets.Count} archivos · haz clic para elegir cuál aplicar)";

        if (_modalSelectedAssetPath is null || !assets.Contains(_modalSelectedAssetPath, StringComparer.OrdinalIgnoreCase))
            _modalSelectedAssetPath = assets.FirstOrDefault();

        foreach (var path in assets)
        {
            var ext = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
            var name = Path.GetFileNameWithoutExtension(path);
            long size = 0;
            try { size = new FileInfo(path).Length; } catch { }
            var sizeText = size >= 1024 * 1024 ? $"{size / 1048576.0:0.#} MB" : $"{size / 1024.0:0} KB";

            bool sel = string.Equals(path, _modalSelectedAssetPath, StringComparison.OrdinalIgnoreCase);
            var (mini, img) = BuildMiniCard(name, sizeText, ext, sel);

            string captured = path;
            mini.MouseLeftButtonDown += (_, e) =>
            {
                SelectModalSubAsset(captured);
                if (e.ClickCount == 2) _ = ApplyModalAssetAsync();
            };

            _modalSubCards[captured] = mini;
            ModalPackStrip.Children.Add(mini);
            _ = LoadLocalThumbAsync(captured, img);
        }

        if (_modalSelectedAssetPath is not null)
            _ = LoadLocalThumbAsync(_modalSelectedAssetPath, ModalPreviewImage, decodeWidth: 360);
    }

    private void SelectModalSubAsset(string path)
    {
        _modalSelectedAssetPath = path;
        foreach (var (p, card) in _modalSubCards)
            SetCardSelected(card, string.Equals(p, path, StringComparison.OrdinalIgnoreCase));

        BtnModalApply.IsEnabled = !_downloading;
        ModalStatusText.Text = $"Seleccionada: {Path.GetFileName(path)}";
        _ = LoadLocalThumbAsync(path, ModalPreviewImage, decodeWidth: 360);
    }

    private async void OnModalDownloadClick(object sender, RoutedEventArgs e)
    {
        if (_modalWorkshopItem is null || _downloading) return;
        var item = _modalWorkshopItem;

        _downloading = true;
        _downloadCts = new CancellationTokenSource();
        RefreshModalState();
        ModalProgressBar.IsIndeterminate = true;
        ModalProgressBar.Value = 0;
        ModalStatusText.Text = "Preparando descarga…";

        var progress = new Progress<DownloadProgress>(report =>
        {
            if (report.Percent is double pct)
            {
                ModalProgressBar.IsIndeterminate = false;
                ModalProgressBar.Value = Math.Clamp(pct, 0, 100);
            }
            else ModalProgressBar.IsIndeterminate = true;
            ModalStatusText.Text = report.Message;
        });

        DownloadOutcome outcome;
        try
        {
            outcome = await _downloader.DownloadAsync(WorkshopClient.AppId, item.Id, progress, _downloadCts.Token);
        }
        finally
        {
            _downloadCts.Dispose();
            _downloadCts = null;
            _downloading = false;
            ModalProgressBar.IsIndeterminate = false;
        }

        if (outcome.Ok && outcome.AssetPath is not null)
        {
            var entry = new LibraryEntry
            {
                Id = item.Id,
                Title = item.Title,
                AssetPath = outcome.AssetPath,
                Folder = outcome.Folder ?? "",
                PreviewUrl = item.PreviewUrl,
                FileSize = item.FileSize,
                AddedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
            _library.Upsert(entry);
            _modalLibraryEntry = entry;
            _modalSelectedAssetPath = entry.AssetPath;
            ModalProgressBar.Value = 100;
            ModalStatusText.Text = "Descarga completada. Elige una animación abajo y pulsa «Aplicar al escritorio».";
            RenderLibrary();
        }
        else
        {
            ModalProgressBar.Value = 0;
            ModalStatusText.Text = outcome.Error == "descarga cancelada"
                ? "Descarga cancelada."
                : $"Error al descargar: {outcome.Error}";
        }

        RefreshModalState();
    }

    private void OnModalCancelClick(object sender, RoutedEventArgs e) => _downloadCts?.Cancel();

    private async void OnModalApplyClick(object sender, RoutedEventArgs e) => await ApplyModalAssetAsync();

    private async Task ApplyModalAssetAsync()
    {
        if (string.IsNullOrEmpty(_modalSelectedAssetPath) || !File.Exists(_modalSelectedAssetPath))
        {
            ModalStatusText.Text = "Descarga primero el paquete para aplicar una animación.";
            return;
        }

        BtnModalApply.IsEnabled = false;
        ModalStatusText.Text = $"Aplicando {Path.GetFileName(_modalSelectedAssetPath)}…";

        var response = await _client.SendAsync(IpcContract.ApplyAsset,
            new ApplyAssetPayload { Path = _modalSelectedAssetPath }, 120000);

        BtnModalApply.IsEnabled = true;
        ModalStatusText.Text = response.Ok
            ? $"«{Path.GetFileNameWithoutExtension(_modalSelectedAssetPath)}» aplicada al escritorio."
            : $"No se pudo aplicar: {response.Error}";
    }

    private void OnModalFolderClick(object sender, RoutedEventArgs e)
    {
        if (_modalLibraryEntry is null) return;
        var activeFolder = ActiveFolderFor(_modalLibraryEntry);
        var folder = Directory.Exists(activeFolder)
            ? activeFolder
            : Path.GetDirectoryName(_modalLibraryEntry.AssetPath);
        try
        {
            if (folder is not null && Directory.Exists(folder))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void OnModalRemoveClick(object sender, RoutedEventArgs e)
    {
        if (_modalLibraryEntry is null) return;
        var answer = MessageBox.Show(this,
            $"¿Quitar «{_modalLibraryEntry.Title}» de la biblioteca y borrar sus archivos descargados?",
            "AnimaCard", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        if (_modalLibraryEntry.Hidden)
            VaultSecurity.DeleteEncryptedPackage(_modalLibraryEntry.Id);

        _library.Remove(_modalLibraryEntry.Id, deleteFiles: true);
        RenderLibrary();
        CloseModal();
    }

    // ---------- Bóveda de animaciones ocultas (carpeta cifrada AES-256-GCM) ----------

    private string ActiveFolderFor(LibraryEntry entry) =>
        entry.Hidden && _vaultUnlocked ? VaultSecurity.GetUnlockedDir(entry.Id) : entry.Folder;

    private void ClearVaultKey()
    {
        if (_vaultKey is not null)
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(_vaultKey);
            _vaultKey = null;
        }
    }

    private async void OnModalHideClick(object sender, RoutedEventArgs e)
    {
        if (_modalLibraryEntry is null || _downloading) return;
        var entry = _modalLibraryEntry;

        if (entry.Hidden)
        {
            if (_vaultKey is null) return;
            BtnModalHide.IsEnabled = false;
            ModalStatusText.Text = "Descifrando y restaurando a la biblioteca…";
            try
            {
                byte[] key = _vaultKey;
                var (restoredFolder, restoredAsset) = await Task.Run(() =>
                    VaultSecurity.UnhidePackage(entry.Id, entry.AppId, key));
                _library.SetHidden(entry.Id, false, restoredFolder, restoredAsset ?? "");
                entry.Hidden = false;
                entry.Folder = restoredFolder;
                entry.AssetPath = restoredAsset ?? "";
                RenderLibrary();
                RefreshModalState();
                ModalStatusText.Text = "Animación descifrada y visible de nuevo en la biblioteca.";
            }
            catch (Exception ex)
            {
                ModalStatusText.Text = $"No se pudo restaurar: {ex.Message}";
                BtnModalHide.IsEnabled = true;
            }
            return;
        }

        // Si es la primera vez que se oculta una animación, pedir establecer contraseña cifrada
        if (!VaultSecurity.HasPassword())
        {
            OpenVaultModal(setupMode: true, pendingHideId: entry.Id);
            return;
        }

        // Si la bóveda ya está desbloqueada, ya tenemos la clave AES en RAM
        if (_vaultKey is not null)
        {
            await EncryptAndHideEntryAsync(entry, _vaultKey, disposeKeyAfter: false);
            return;
        }

        // Si está bloqueada, pedir la contraseña para derivar la clave AES y cifrar el paquete en la carpeta protegida
        OpenVaultModal(setupMode: false, pendingHideId: entry.Id);
    }

    private async Task EncryptAndHideEntryAsync(LibraryEntry entry, byte[] key, bool disposeKeyAfter)
    {
        BtnModalHide.IsEnabled = false;
        ModalStatusText.Text = "Cifrando archivos en la carpeta protegida…";
        try
        {
            string sourceFolder = Directory.Exists(entry.Folder)
                ? entry.Folder
                : Path.GetDirectoryName(entry.AssetPath) ?? "";

            string encDir = await Task.Run(() => VaultSecurity.EncryptPackage(entry.Id, sourceFolder, key));
            if (_vaultUnlocked)
            {
                // Si la bóveda estaba desbloqueada, dejar también lista la copia de sesión para que siga usable
                await Task.Run(() => VaultSecurity.DecryptPackageTo(entry.Id, VaultSecurity.GetUnlockedDir(entry.Id), key));
            }

            _library.SetHidden(entry.Id, true, encDir, "");
            entry.Hidden = true;
            entry.Folder = encDir;
            entry.AssetPath = "";

            RenderLibrary();
            CloseModal();
            StatusText.Text = "Animación cifrada y movida a la carpeta protegida.";
        }
        catch (Exception ex)
        {
            ModalStatusText.Text = $"No se pudo cifrar: {ex.Message}";
            BtnModalHide.IsEnabled = true;
        }
        finally
        {
            if (disposeKeyAfter)
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        }
    }

    private void OnToggleVaultClick(object sender, RoutedEventArgs e)
    {
        if (_vaultUnlocked)
        {
            _vaultUnlocked = false;
            ClearVaultKey();
            VaultSecurity.WipeUnlockedSession();
            RenderLibrary();
            StatusText.Text = "Carpeta protegida bloqueada y archivos temporales limpiados.";
            return;
        }

        if (!VaultSecurity.HasPassword())
        {
            OpenVaultModal(setupMode: true, pendingHideId: null);
            return;
        }

        OpenVaultModal(setupMode: false, pendingHideId: null);
    }

    private void OpenVaultModal(bool setupMode, string? pendingHideId)
    {
        _vaultSetupMode = setupMode;
        _pendingHideEntryId = pendingHideId;

        VaultPasswordBox.Password = "";
        VaultConfirmBox.Password = "";
        VaultErrorText.Text = "";
        VaultErrorText.Visibility = Visibility.Collapsed;

        if (setupMode)
        {
            VaultModalTitle.Text = "Establecer contraseña";
            VaultModalSubtitle.Text = "Crea una contraseña para tu carpeta protegida. Los archivos se cifran con AES-256-GCM y la contraseña se guarda con hash irreversible (PBKDF2-SHA256).";
            VaultConfirmPanel.Visibility = Visibility.Visible;
            BtnVaultConfirm.Content = pendingHideId is not null ? "Guardar y cifrar" : "Guardar contraseña";
        }
        else if (pendingHideId is not null)
        {
            VaultModalTitle.Text = "Cifrar en carpeta protegida";
            VaultModalSubtitle.Text = "Introduce tu contraseña para cifrar los archivos y moverlos a tu carpeta protegida.";
            VaultConfirmPanel.Visibility = Visibility.Collapsed;
            BtnVaultConfirm.Content = "Cifrar y ocultar";
        }
        else
        {
            VaultModalTitle.Text = "Desbloquear carpeta protegida";
            VaultModalSubtitle.Text = "Introduce tu contraseña para descifrar y ver tus animaciones ocultas en la biblioteca.";
            VaultConfirmPanel.Visibility = Visibility.Collapsed;
            BtnVaultConfirm.Content = "Desbloquear";
        }

        MainContentRoot.Effect = new BlurEffect { Radius = 8, RenderingBias = RenderingBias.Performance };
        VaultModalOverlay.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(() => VaultPasswordBox.Focus());
    }

    private void CloseVaultModal()
    {
        VaultModalOverlay.Visibility = Visibility.Collapsed;
        VaultPasswordBox.Password = "";
        VaultConfirmBox.Password = "";
        _pendingHideEntryId = null;

        if (ModalOverlay.Visibility != Visibility.Visible && LayerModalOverlay.Visibility != Visibility.Visible)
            MainContentRoot.Effect = null;
    }

    private void OnCloseVaultModalClick(object sender, RoutedEventArgs e) => CloseVaultModal();
    private void OnVaultBackdropClick(object sender, MouseButtonEventArgs e) => CloseVaultModal();

    private void OnVaultPasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _ = ConfirmVaultModalAsync();
    }

    private void OnVaultConfirmClick(object sender, RoutedEventArgs e) => _ = ConfirmVaultModalAsync();

    private async Task ConfirmVaultModalAsync()
    {
        var pwd = VaultPasswordBox.Password;
        BtnVaultConfirm.IsEnabled = false;

        try
        {
            if (_vaultSetupMode)
            {
                if (string.IsNullOrWhiteSpace(pwd) || pwd.Length < 4)
                {
                    ShowVaultError("La contraseña debe tener al menos 4 caracteres.");
                    return;
                }

                if (!string.Equals(pwd, VaultConfirmBox.Password, StringComparison.Ordinal))
                {
                    ShowVaultError("Las contraseñas no coinciden.");
                    VaultConfirmBox.SelectAll();
                    VaultConfirmBox.Focus();
                    return;
                }

                byte[] key = await Task.Run(() => VaultSecurity.SetPassword(pwd));
                string? hideId = _pendingHideEntryId;
                CloseVaultModal();

                if (!string.IsNullOrEmpty(hideId))
                {
                    var target = _library.Find(hideId);
                    if (target is not null)
                        await EncryptAndHideEntryAsync(target, key, disposeKeyAfter: true);
                    else
                        System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
                }
                else
                {
                    ClearVaultKey();
                    _vaultKey = key;
                    _vaultUnlocked = true;
                    RenderLibrary();
                    StatusText.Text = "Contraseña cifrada guardada.";
                }
                return;
            }

            // Modo verificación / desbloqueo
            byte[]? unlockedKey = string.IsNullOrEmpty(pwd)
                ? null
                : await Task.Run(() => VaultSecurity.TryUnlock(pwd));

            if (unlockedKey is null)
            {
                ShowVaultError("Contraseña incorrecta.");
                VaultPasswordBox.SelectAll();
                VaultPasswordBox.Focus();
                return;
            }

            string? pendingId = _pendingHideEntryId;
            CloseVaultModal();

            // Caso 1: solo venía a cifrar y ocultar un paquete nuevo (manteniendo la bóveda bloqueada)
            if (!string.IsNullOrEmpty(pendingId))
            {
                var target = _library.Find(pendingId);
                if (target is not null)
                    await EncryptAndHideEntryAsync(target, unlockedKey, disposeKeyAfter: true);
                else
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(unlockedKey);
                return;
            }

            // Caso 2: desbloquear toda la carpeta protegida para ver las animaciones ocultas
            StatusText.Text = "Descifrando carpeta protegida…";
            var hiddenEntries = _library.All().Where(e => e.Hidden).ToList();
            await Task.Run(() =>
            {
                foreach (var item in hiddenEntries)
                {
                    try
                    {
                        if (Directory.Exists(VaultSecurity.GetEncryptedDir(item.Id)))
                            VaultSecurity.DecryptPackageTo(item.Id, VaultSecurity.GetUnlockedDir(item.Id), unlockedKey);
                        else if (Directory.Exists(item.Folder))
                        {
                            // Migración automática de items ocultos antes del cifrado en carpeta
                            string encDir = VaultSecurity.EncryptPackage(item.Id, item.Folder, unlockedKey);
                            _library.SetHidden(item.Id, true, encDir, "");
                            VaultSecurity.DecryptPackageTo(item.Id, VaultSecurity.GetUnlockedDir(item.Id), unlockedKey);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Write(AppPaths.StudioLogFile, $"error descifrando {item.Id}: {ex.Message}");
                    }
                }
            });

            ClearVaultKey();
            _vaultKey = unlockedKey;
            _vaultUnlocked = true;
            RenderLibrary();
            StatusText.Text = "Carpeta protegida desbloqueada.";
        }
        finally
        {
            BtnVaultConfirm.IsEnabled = true;
        }
    }

    private void ShowVaultError(string message)
    {
        VaultErrorText.Text = message;
        VaultErrorText.Visibility = Visibility.Visible;
    }

    // ---------- fábrica de tarjetas WPF ----------

    private (Border Card, Image Thumb) BuildCard(string title, string subtitle, string badge, Color badgeColor, bool selected)
    {
        var img = new Image
        {
            Stretch = Stretch.Uniform,
            Margin = new Thickness(4),
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        var thumbBox = new Border
        {
            Height = 136,
            CornerRadius = new CornerRadius(9),
            Background = (Brush)FindResource("BgThumbBrush"),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 90, 102, 160)),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
        };

        var thumbGrid = new Grid();
        thumbGrid.Children.Add(img);

        if (!string.IsNullOrWhiteSpace(badge))
        {
            var pill = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(6),
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.FromArgb(220, 16, 18, 36)),
                Padding = new Thickness(6, 2, 7, 2),
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new Border { Width = 3, Height = 10, CornerRadius = new CornerRadius(1.5), Background = new SolidColorBrush(badgeColor), Margin = new Thickness(0, 0, 5, 0) },
                        new TextBlock { Text = badge.ToUpperInvariant(), FontSize = 9.5, FontWeight = FontWeights.Bold, Foreground = Brushes.White },
                    },
                },
            };
            thumbGrid.Children.Add(pill);
        }
        thumbBox.Child = thumbGrid;

        var content = new StackPanel { Margin = new Thickness(9) };
        content.Children.Add(thumbBox);
        content.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 36,
            Margin = new Thickness(2, 8, 2, 2),
        });
        content.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 11,
            Foreground = (Brush)FindResource("TextMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, 0, 2, 0),
        });

        var card = new Border
        {
            Height = 228,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(7),
            CornerRadius = new CornerRadius(13),
            Cursor = Cursors.Hand,
            Child = content,
        };

        SetCardSelected(card, selected);
        card.MouseEnter += (_, _) =>
        {
            if (card.Tag as bool? != true)
            {
                card.Background = (Brush)FindResource("BgCardHoverBrush");
                card.BorderBrush = (Brush)FindResource("CyanBrush");
            }
        };
        card.MouseLeave += (_, _) => SetCardSelected(card, card.Tag as bool? == true);

        return (card, img);
    }

    private (Border Card, Image Thumb) BuildMiniCard(string title, string subtitle, string badge, bool selected)
    {
        var img = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(3) };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        var thumbBox = new Border
        {
            Height = 82,
            CornerRadius = new CornerRadius(7),
            Background = (Brush)FindResource("BgThumbBrush"),
            ClipToBounds = true,
            Child = new Grid
            {
                Children =
                {
                    img,
                    new Border
                    {
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(4),
                        CornerRadius = new CornerRadius(4),
                        Background = new SolidColorBrush(Color.FromArgb(215, 16, 18, 36)),
                        Padding = new Thickness(5, 1, 5, 1),
                        Child = new TextBlock { Text = badge, FontSize = 8.5, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("CyanBrush") },
                    },
                },
            },
        };

        var stack = new StackPanel { Margin = new Thickness(6) };
        stack.Children.Add(thumbBox);
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, 5, 2, 1),
        });
        stack.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 9.5,
            Foreground = (Brush)FindResource("TextMutedBrush"),
            Margin = new Thickness(2, 0, 2, 0),
        });

        var card = new Border
        {
            Width = 138,
            Height = 132,
            Margin = new Thickness(4),
            CornerRadius = new CornerRadius(10),
            Cursor = Cursors.Hand,
            Child = stack,
        };
        SetCardSelected(card, selected);
        return (card, img);
    }

    private void SetCardSelected(Border card, bool selected)
    {
        card.Tag = selected;
        card.Background = (Brush)FindResource(selected ? "BgCardSelectedBrush" : "BgCardBrush");
        card.BorderBrush = selected ? (Brush)FindResource("NeonBorderGradient") : (Brush)FindResource("BorderBrushSubtle");
        card.BorderThickness = new Thickness(selected ? 1.8 : 1);
    }

    // ---------- miniaturas asíncronas (sin bloquear UI) ----------

    private async Task LoadLocalThumbAsync(string path, Image target, int decodeWidth = 180)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        string cacheKey = $"{path}|{decodeWidth}";
        if (_thumbCache.TryGetValue(cacheKey, out var cached))
        {
            target.Source = cached;
            return;
        }

        BitmapImage? bmp = await Task.Run(() => DecodeBitmap(path, decodeWidth));
        if (bmp is null) return;

        _thumbCache[cacheKey] = bmp;
        target.Source = bmp;
    }

    private async Task LoadWorkshopPreviewAsync(WorkshopItem item, Image target, CancellationToken ct = default)
    {
        try
        {
            var path = await _workshop.GetPreviewAsync(item, ct);
            if (path is null || ct.IsCancellationRequested) return;
            await LoadLocalThumbAsync(path, target);
        }
        catch { }
    }

    private static BitmapImage? DecodeBitmap(string path, int decodeWidth)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static string CleanDescription(string description)
    {
        if (string.IsNullOrWhiteSpace(description)) return "";
        var text = description
            .Replace("<br />", "\n").Replace("<br/>", "\n").Replace("<br>", "\n")
            .Replace("</p>", "\n");
        text = HtmlTag.Replace(text, "");
        return WebUtility.HtmlDecode(text).Trim();
    }
}

