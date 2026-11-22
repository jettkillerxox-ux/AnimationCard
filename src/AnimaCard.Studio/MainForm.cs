using AnimaCard.Shared;
using AnimaCard.Studio.Workshop;

namespace AnimaCard.Studio;

/// <summary>
/// Ventana única de AnimaCard: escritorio (capas y ajustes), biblioteca y tienda en la misma
/// interfaz. Al cerrarla el aplicador sigue vivo con las animaciones puestas.
/// </summary>
internal sealed class MainForm : Form
{
    private readonly EngineClient _client = new();
    private readonly LocalLibrary _library = new();
    private readonly WorkshopClient _workshopClient = new();
    private readonly LibraryPanel _libraryPanel;
    private readonly ShopPanel _shopPanel;

    private readonly ListView _list = new();
    private readonly ImageList _thumbs = new() { ImageSize = new Size(96, 96), ColorDepth = ColorDepth.Depth32Bit };
    private readonly List<Image> _thumbImages = new();
    private readonly HashSet<string> _thumbRequests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _layerPaths = new();
    private readonly Label _status = new();
    private readonly Label _selectedName = new();
    private readonly NumericUpDown _scale = new();
    private readonly NumericUpDown _opacity = new();
    private readonly NumericUpDown _speed = new();
    private readonly Button _speedReset = new();
    private readonly NumericUpDown _x = new();
    private readonly NumericUpDown _y = new();
    private readonly CheckBox _locked = new();
    private readonly CheckBox _through = new();
    private readonly CheckBox _editor = new();
    private readonly CheckBox _levelBottom = new();
    private readonly Button _endEditor = new();
    private readonly Label _hint = new();
    private readonly Button _addButton = new();
    private readonly Button _removeButton = new();
    private readonly Button _toggleButton = new();
    private readonly Button _leftButton = new();
    private readonly Button _rightButton = new();
    private readonly Button _moveUpButton = new();
    private readonly Button _moveDownButton = new();
    private readonly Button _smallerButton = new();
    private readonly Button _biggerButton = new();
    private readonly Button _fitButton = new();
    private readonly Button _frontButton = new();
    private readonly Button _backButton = new();

    private readonly List<LayerInfo> _layers = new();
    private string? _selectedId;
    private bool _syncing;
    private bool _layersVisible = true;

    public MainForm()
    {
        Text = "AnimaCard";
        Width = 1180;
        Height = 740;
        MinimumSize = new Size(900, 560);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9f);

        _libraryPanel = new LibraryPanel(_client, _library, _workshopClient);
        _shopPanel = new ShopPanel(_client, _library, _workshopClient);
        _shopPanel.LibraryChanged += () =>
        {
            _libraryPanel.Render();
            _status.Text = "Biblioteca actualizada con la descarga.";
        };

        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(14, 6) };
        var desktopTab = new TabPage("Escritorio") { Padding = new Padding(6) };
        var libraryTab = new TabPage("Biblioteca") { Padding = new Padding(0) };
        var shopTab = new TabPage("Tienda") { Padding = new Padding(0) };

        BuildDesktopTab(desktopTab);
        libraryTab.Controls.Add(_libraryPanel);
        shopTab.Controls.Add(_shopPanel);

        tabs.TabPages.Add(desktopTab);
        tabs.TabPages.Add(libraryTab);
        tabs.TabPages.Add(shopTab);

        _status.Dock = DockStyle.Bottom;
        _status.Height = 24;
        _status.TextAlign = ContentAlignment.MiddleLeft;
        _status.Padding = new Padding(10, 0, 0, 0);
        _status.Text = "Conectando con el aplicador…";

        Controls.Add(tabs);
        Controls.Add(_status);

        _client.LayersChanged += layers => BeginInvoke(() => RenderLayers(layers));
        _client.EngineMessage += message => BeginInvoke(() => _status.Text = message);
        _client.EditorModeChanged += enabled => BeginInvoke(() => SetEditorChecked(enabled));

        tabs.SelectedIndexChanged += (_, _) =>
            Log.Write(AppPaths.StudioLogFile, $"pestana: {tabs.SelectedTab?.Text}");

        Load += async (_, _) => await InitialLoadAsync();
        FormClosed += (_, _) =>
        {
            _shopPanel.Dispose();
            _libraryPanel.Dispose();
            _workshopClient.Dispose();
            _client.Dispose();
            foreach (var image in _thumbImages) image.Dispose();
            _thumbImages.Clear();
            _thumbs.Images.Clear();
            _thumbs.Dispose();
        };
    }

    // ---------- pestaña Escritorio ----------

    private void BuildDesktopTab(TabPage page)
    {
        // Previa + nombre: asi se identifica cada animacion de un vistazo antes de moverla.
        _list.Dock = DockStyle.Fill;
        _list.View = View.LargeIcon;
        _list.LargeImageList = _thumbs;
        _list.MultiSelect = false;
        _list.HideSelection = false;
        _list.ShowItemToolTips = true;
        _list.LabelWrap = true;
        _list.SelectedIndexChanged += (_, _) => UpdateProperties();

        var props = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            Padding = new Padding(10, 10, 8, 8),
            AutoScroll = true,
        };
        props.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 78));
        props.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _selectedName.AutoEllipsis = true;
        _selectedName.Font = new Font("Segoe UI", 9f, FontStyle.Bold);

        ConfigureNumeric(_scale, 5, 800, 100, 5);
        ConfigureNumeric(_opacity, 0, 100, 100, 5);
        ConfigureNumeric(_speed, 10, 800, 100, 10);
        ConfigureNumeric(_x, 0, 20000, 0, 10);
        ConfigureNumeric(_y, 0, 20000, 0, 10);

        _speed.Dock = DockStyle.None;
        _speed.Width = 96;
        _speed.Height = 24;
        _speedReset.Text = "1×";
        _speedReset.Width = 38;
        _speedReset.Height = 24;
        _speedReset.Margin = new Padding(6, 0, 0, 0);
        _speedReset.Click += (_, _) => _speed.Value = 100;

        _scale.ValueChanged += (_, _) => PushSelectedUpdate(new UpdateLayerPayload { Scale = (double)_scale.Value / 100.0 });
        _opacity.ValueChanged += (_, _) => PushSelectedUpdate(new UpdateLayerPayload { Opacity = (double)_opacity.Value / 100.0 });
        _speed.ValueChanged += (_, _) => PushSelectedUpdate(new UpdateLayerPayload { Speed = (double)_speed.Value / 100.0 });
        _x.ValueChanged += (_, _) => PushSelectedUpdate(new UpdateLayerPayload { X = (double)_x.Value });
        _y.ValueChanged += (_, _) => PushSelectedUpdate(new UpdateLayerPayload { Y = (double)_y.Value });

        _locked.Text = "Fijar (no mover)";
        _through.Text = "Atravesar clics";
        _locked.CheckedChanged += (_, _) => PushSelectedUpdate(new UpdateLayerPayload { Locked = _locked.Checked });
        _through.CheckedChanged += (_, _) => PushSelectedUpdate(new UpdateLayerPayload { ClickThrough = _through.Checked });

        // --- mover con botones (10 px por pulsacion) ---
        _leftButton.Text = "◀";
        _rightButton.Text = "▶";
        _moveUpButton.Text = "▲";
        _moveDownButton.Text = "▼";
        foreach (var button in new[] { _leftButton, _rightButton, _moveUpButton, _moveDownButton })
        {
            button.Width = 40;
            button.Height = 26;
            button.Margin = new Padding(0, 0, 6, 0);
            button.Click += (_, _) => Nudge(
                button == _leftButton ? -10 : button == _rightButton ? 10 : 0,
                button == _moveUpButton ? -10 : button == _moveDownButton ? 10 : 0);
        }

        // --- tamano ---
        _smallerButton.Text = "−";
        _biggerButton.Text = "+";
        _smallerButton.Width = 40;
        _biggerButton.Width = 40;
        foreach (var button in new[] { _smallerButton, _biggerButton })
        {
            button.Height = 26;
            button.Margin = new Padding(0, 0, 6, 0);
        }
        _smallerButton.Click += (_, _) => ScaleStep(1 / 1.1);
        _biggerButton.Click += (_, _) => ScaleStep(1.1);

        _fitButton.Text = "Ajustar al monitor";
        _fitButton.Height = 26;
        _fitButton.Width = 150;
        _fitButton.Click += (_, _) => PushSelectedUpdate(new UpdateLayerPayload { FitToMonitor = true });

        // --- orden entre capas ---
        _frontButton.Text = "Al frente";
        _backButton.Text = "Al fondo";
        _frontButton.Width = _backButton.Width = 90;
        _frontButton.Height = _backButton.Height = 26;
        _frontButton.Margin = new Padding(0, 0, 6, 0);
        _frontButton.Click += (_, _) => PushSelectedUpdate(new UpdateLayerPayload { ZDelta = 999 });
        _backButton.Click += (_, _) => PushSelectedUpdate(new UpdateLayerPayload { ZDelta = -999 });

        // --- nivel y modo edicion ---
        _levelBottom.Text = "Detrás de las ventanas (fondo)";
        _levelBottom.Checked = true;
        _levelBottom.CheckedChanged += async (_, _) => await SetLevelAsync(_levelBottom.Checked);

        _editor.Text = "Editar sobre el escritorio (siempre activo)";
        _editor.Checked = true;
        _editor.CheckedChanged += async (_, _) => await ToggleEditorAsync();

        _endEditor.Text = "Terminar edición";
        _endEditor.Height = 26;
        _endEditor.Width = 150;
        _endEditor.Click += (_, _) =>
        {
            _editor.Checked = false;
        };

        _hint.Text = "Editar en el escritorio está siempre activo: arrastra una animación para moverla y "
                   + "usa su esquina inferior derecha para el tamaño. Solo el rectángulo de cada capa "
                   + "recibe el ratón, así que el resto del escritorio y las ventanas funcionan normal. "
                   + "Si una capa estorba, marca «Atravesar clics» o pulsa «Terminar edición».";
        _hint.Height = 118;
        _hint.ForeColor = Color.DimGray;

        AddRow(props, "Selección", _selectedName, 42);
        AddRow(props, "Mover", Row(_leftButton, _moveUpButton, _moveDownButton, _rightButton), 30);
        AddRow(props, "Tamaño", Row(_smallerButton, _biggerButton, _fitButton), 30);
        AddRow(props, "Escala %", _scale, 26);
        AddRow(props, "Opacidad %", _opacity, 26);
        AddRow(props, "Velocidad %", Row(_speed, _speedReset), 30);
        AddRow(props, "X", _x, 26);
        AddRow(props, "Y", _y, 26);
        AddRow(props, "", _locked, 24);
        AddRow(props, "", _through, 24);
        AddRow(props, "Orden", Row(_frontButton, _backButton), 30);
        AddRow(props, "", _levelBottom, 24);
        AddRow(props, "", _editor, 24);
        AddRow(props, "", _endEditor, 30);
        AddRow(props, "", _hint, 124);

        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            FixedPanel = FixedPanel.Panel2,
            SplitterWidth = 6,
        };
        split.HandleCreated += (_, _) =>
        {
            split.Panel2MinSize = 280;
            split.SplitterDistance = Math.Max(320, split.Width - 320);
        };
        split.Panel1.Controls.Add(_list);
        split.Panel2.Controls.Add(props);

        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 46,
            Padding = new Padding(8),
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
        };

        _addButton.Text = "Añadir animación…";
        _addButton.Width = 150;
        _addButton.Click += async (_, _) => await AddAssetAsync();

        _removeButton.Text = "Quitar";
        _removeButton.Width = 80;
        _removeButton.Click += async (_, _) => await RemoveSelectedAsync();

        _toggleButton.Text = "Ocultar todo";
        _toggleButton.Width = 110;
        _toggleButton.Click += async (_, _) => await ToggleLayersAsync();

        bar.Controls.AddRange(new Control[] { _addButton, _removeButton, _toggleButton });

        page.Controls.Add(split);
        page.Controls.Add(bar);
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var panel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        panel.Controls.AddRange(controls);
        return panel;
    }

    private static void ConfigureNumeric(NumericUpDown control, decimal min, decimal max, decimal value, decimal increment)
    {
        control.Minimum = min;
        control.Maximum = max;
        control.Value = value;
        control.Increment = increment;
        control.Dock = DockStyle.Fill;
    }

    private static void AddRow(TableLayoutPanel table, string label, Control control, int height)
    {
        int row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        if (!string.IsNullOrEmpty(label))
            table.Controls.Add(new Label { Text = label, TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill }, 0, row);
        table.Controls.Add(control, 1, row);
        control.Dock = DockStyle.Fill;
    }

    // ---------- datos ----------

    private async Task InitialLoadAsync()
    {
        if (!await _client.EnsureConnectedAsync())
        {
            Log.Error(AppPaths.StudioLogFile, "no se pudo conectar con el aplicador al iniciar la interfaz");
            _status.Text = "Aplicador no disponible. Revisa %APPDATA%\\AnimaCard\\engine.log";
            return;
        }
        await RefreshAsync();
        _libraryPanel.Render();
        Log.Write(AppPaths.StudioLogFile, "interfaz lista");
        _status.Text = "Aplicador conectado. Las animaciones siguen vivas al cerrar esta ventana.";
        await SyncEngineStateAsync();
    }

    /// <summary>Refleja en la interfaz el estado real del aplicador (edicion y nivel).</summary>
    private async Task SyncEngineStateAsync()
    {
        var response = await _client.SendAsync(IpcContract.Ping);
        if (!response.Ok || response.Payload is not System.Text.Json.JsonElement payload) return;

        try
        {
            bool editor = payload.TryGetProperty("editorMode", out var editorValue) && editorValue.GetBoolean();
            bool bottom = payload.TryGetProperty("overlayAtBottom", out var bottomValue) && bottomValue.GetBoolean();
            bool visible = !payload.TryGetProperty("layersVisible", out var visibleValue) || visibleValue.GetBoolean();

            // Antes la interfaz mostraba siempre «Ocultar todo» aunque el aplicador estuviera
            // oculto: todo lo que se aplicaba parecia no cargarse.
            SetLayersVisible(visible);
            SetEditorChecked(editor);
            _syncing = true;
            try { _levelBottom.Checked = bottom; }
            finally { _syncing = false; }

            Log.Write(AppPaths.StudioLogFile, $"estado del aplicador: edicion={editor} nivel={(bottom ? "fondo" : "encima")}");
        }
        catch (Exception ex)
        {
            Log.Error(AppPaths.StudioLogFile, "no se pudo leer el estado del aplicador", ex);
        }
    }

    private async Task RefreshAsync()
    {
        var response = await _client.SendAsync(IpcContract.ListLayers);
        if (!response.Ok) { _status.Text = $"Error: {response.Error}"; return; }

        var json = System.Text.Json.JsonSerializer.Serialize(response.Payload, IpcJson.Options);
        var layers = System.Text.Json.JsonSerializer.Deserialize<List<LayerInfo>>(json, IpcJson.Options) ?? new();
        RenderLayers(layers);
    }

    private void RenderLayers(IReadOnlyList<LayerInfo> layers)
    {
        _layers.Clear();
        _layers.AddRange(layers);

        var selected = _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as string : _selectedId;

        _layerPaths.Clear();
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var layer in layers)
        {
            var state = new List<string>();
            if (!layer.Visible) state.Add("oculta");
            if (layer.Locked) state.Add("fijada");
            if (layer.ClickThrough) state.Add("atravesar clics");

            var text = state.Count == 0 ? layer.Name : $"{layer.Name} · {string.Join(", ", state)}";
            var item = new ListViewItem(text)
            {
                Tag = layer.Id,
                Name = layer.Id,
                ToolTipText = $"{layer.Format} · {layer.Width}×{layer.Height} px\n" +
                              $"{layer.FrameCount} frames · {(layer.Fps > 0 ? layer.Fps.ToString("0.#") + " fps" : "estatica")}\n" +
                              $"Velocidad {layer.Speed * 100:0.#}% · escala {layer.Scale * 100:0}%\n{layer.Path}",
            };

            _layerPaths[layer.Id] = layer.Path;
            var key = ThumbnailKey(layer.Path);
            if (key is not null && _thumbs.Images.ContainsKey(key)) item.ImageKey = key;
            else if (key is not null) _ = LoadThumbnailAsync(key);

            if (layer.Id == selected) item.Selected = true;
            _list.Items.Add(item);
        }
        _list.EndUpdate();

        _selectedId = _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as string : null;
        UpdateProperties();
        _status.Text = $"{layers.Count} animación(es) activas.";
    }

    private LayerInfo? SelectedLayer =>
        _selectedId is null ? null : _layers.FirstOrDefault(layer => layer.Id == _selectedId);

    // ---------- miniaturas ----------

    private static string? ThumbnailKey(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return null; }
    }

    /// <summary>Genera la previa del archivo una sola vez; las capas del mismo archivo la comparten.</summary>
    private async Task LoadThumbnailAsync(string key)
    {
        lock (_thumbRequests)
        {
            if (!_thumbRequests.Add(key)) return;
        }

        Bitmap? thumb = null;
        try { thumb = await Task.Run(() => MakeThumb(key, _thumbs.ImageSize.Width)); }
        catch (Exception ex) { Log.Error(AppPaths.StudioLogFile, $"miniatura de capa {key}", ex); }

        if (thumb is null) return;
        if (IsDisposed || !IsHandleCreated) { thumb.Dispose(); return; }

        try { BeginInvoke(() => AttachThumb(key, thumb)); }
        catch { thumb.Dispose(); }
    }

    private void AttachThumb(string key, Bitmap thumb)
    {
        if (IsDisposed || _thumbs.Images.ContainsKey(key)) { thumb.Dispose(); return; }

        _thumbImages.Add(thumb);
        _thumbs.Images.Add(key, thumb);

        foreach (ListViewItem item in _list.Items)
        {
            if (item.Tag is string id && _layerPaths.TryGetValue(id, out var path) &&
                string.Equals(path, key, StringComparison.OrdinalIgnoreCase))
                item.ImageKey = key;
        }
    }

    private static Bitmap MakeThumb(string path, int size)
    {
        using var source = Image.FromFile(path);
        var canvas = new Bitmap(size, size);
        using var graphics = Graphics.FromImage(canvas);
        graphics.Clear(Color.FromArgb(24, 24, 28));
        graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;

        double scale = Math.Min((double)size / source.Width, (double)size / source.Height);
        int width = Math.Max(1, (int)(source.Width * scale));
        int height = Math.Max(1, (int)(source.Height * scale));
        graphics.DrawImage(source, (size - width) / 2, (size - height) / 2, width, height);
        return canvas;
    }

    private void UpdateProperties()
    {
        var id = _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as string : null;
        if (id != _selectedId) _selectedId = id;

        var layer = SelectedLayer;
        _syncing = true;
        try
        {
            bool enabled = layer is not null;
            _scale.Enabled = _opacity.Enabled = _x.Enabled = _y.Enabled = enabled;
            _speed.Enabled = _speedReset.Enabled = enabled;
            _locked.Enabled = _through.Enabled = _fitButton.Enabled = enabled;
            _leftButton.Enabled = _rightButton.Enabled = _moveUpButton.Enabled = _moveDownButton.Enabled = enabled;
            _smallerButton.Enabled = _biggerButton.Enabled = enabled;
            _frontButton.Enabled = _backButton.Enabled = enabled;

            if (layer is null)
            {
                _selectedName.Text = "Ninguna capa";
                _scale.Value = 100;
                _opacity.Value = 100;
                _speed.Value = 100;
                _x.Value = _y.Value = 0;
                _locked.Checked = _through.Checked = false;
                return;
            }

            _selectedName.Text = $"{layer.Name}\n{layer.Width}×{layer.Height} px · {layer.Format}\n" +
                                 $"{layer.FrameCount} frames · " +
                                 $"{(layer.Fps > 0 ? layer.Fps.ToString("0.#") + " fps" : "estatica")} · " +
                                 $"{layer.Speed * 100:0.#}% de velocidad";
            _scale.Value = Math.Clamp((decimal)Math.Round(layer.Scale * 100), _scale.Minimum, _scale.Maximum);
            _opacity.Value = Math.Clamp((decimal)Math.Round(layer.Opacity * 100), 0, 100);
            _speed.Value = Math.Clamp((decimal)Math.Round(layer.Speed * 100), _speed.Minimum, _speed.Maximum);
            _x.Value = Math.Clamp((decimal)Math.Round(layer.X), _x.Minimum, _x.Maximum);
            _y.Value = Math.Clamp((decimal)Math.Round(layer.Y), _y.Minimum, _y.Maximum);
            _locked.Checked = layer.Locked;
            _through.Checked = layer.ClickThrough;
        }
        finally
        {
            _syncing = false;
        }
    }

    // ---------- cambios ----------

    private void PushSelectedUpdate(UpdateLayerPayload payload)
    {
        if (_syncing || _selectedId is null) return;
        payload.Id = _selectedId;
        _ = SendUpdateAsync(payload);
    }

    private async Task SendUpdateAsync(UpdateLayerPayload payload)
    {
        var response = await _client.SendAsync(IpcContract.UpdateLayer, payload);
        if (response.Ok) return;

        Log.Error(AppPaths.StudioLogFile, $"updateLayer fallo: {response.Error}");
        _status.Text = $"No se pudo actualizar: {response.Error}";
    }

    private void Nudge(double dx, double dy)
    {
        var layer = SelectedLayer;
        if (layer is null) return;
        PushSelectedUpdate(new UpdateLayerPayload
        {
            X = Math.Max(0, layer.X + dx),
            Y = Math.Max(0, layer.Y + dy),
        });
    }

    private void ScaleStep(double factor)
    {
        var layer = SelectedLayer;
        if (layer is null) return;
        PushSelectedUpdate(new UpdateLayerPayload { Scale = Math.Clamp(layer.Scale * factor, 0.05, 8.0) });
    }

    private async Task SetLevelAsync(bool bottom)
    {
        if (_syncing) return;

        var response = await _client.SendAsync(IpcContract.SetOverlayLevel, new { bottom });
        if (!response.Ok)
        {
            Log.Error(AppPaths.StudioLogFile, $"setOverlayLevel({bottom}) fallo: {response.Error}");
            _status.Text = $"No se pudo cambiar el nivel: {response.Error}";
            return;
        }

        Log.Write(AppPaths.StudioLogFile, $"nivel: {(bottom ? "fondo" : "encima")}");
        _status.Text = bottom
            ? "Animaciones en el fondo: otras ventanas las tapan."
            : "Animaciones por encima de todas las ventanas.";
    }

    private async Task ToggleEditorAsync()
    {
        if (_syncing) return;
        var enabled = _editor.Checked;
        var response = await _client.SendAsync(IpcContract.SetEditorMode, new { enabled });
        if (!response.Ok)
        {
            Log.Error(AppPaths.StudioLogFile, $"setEditorMode({enabled}) fallo: {response.Error}");
            _status.Text = $"No se pudo cambiar el modo edición: {response.Error}";
            SetEditorChecked(!enabled);
            return;
        }
        Log.Write(AppPaths.StudioLogFile, $"modo edicion {(enabled ? "activado" : "desactivado")}");
        _status.Text = enabled
            ? "Modo edición: arrastra las animaciones. Solo sus rectángulos reciben clics; se cierra solo a los 60 s."
            : "Modo edición desactivado: los clics del ratón vuelven al escritorio.";
    }

    private void SetEditorChecked(bool enabled)
    {
        _syncing = true;
        try { _editor.Checked = enabled; }
        finally { _syncing = false; }
    }

    private async Task AddAssetAsync()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Añadir animación",
            Filter = "Animaciones|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp;*.apng|Todos los archivos|*.*",
            Multiselect = true,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        _status.Text = "Cargando…";
        foreach (var file in dialog.FileNames)
        {
            Log.Write(AppPaths.StudioLogFile, $"añadir desde disco: {file}");
            var response = await _client.SendAsync(IpcContract.ApplyAsset, new ApplyAssetPayload { Path = file }, 120000);
            if (response.Ok) continue;

            Log.Error(AppPaths.StudioLogFile, $"no se pudo añadir {file}: {response.Error}");
            _status.Text = $"Error al añadir {Path.GetFileName(file)}: {response.Error}";
        }
        await RefreshAsync();
        await SyncEngineStateAsync();
    }

    private async Task RemoveSelectedAsync()
    {
        if (_list.SelectedItems.Count == 0) return;
        var id = _list.SelectedItems[0].Tag as string;
        if (id is null) return;
        await _client.SendAsync(IpcContract.RemoveLayer, new UpdateLayerPayload { Id = id });
        await RefreshAsync();
    }

    private async Task ToggleLayersAsync()
    {
        var visible = !_layersVisible;
        SetLayersVisible(visible);
        var response = await _client.SendAsync(IpcContract.SetEngineVisible, new { visible });
        if (!response.Ok)
        {
            Log.Error(AppPaths.StudioLogFile, $"setEngineVisible({visible}) fallo: {response.Error}");
            SetLayersVisible(!visible);
            _status.Text = $"No se pudo cambiar la visibilidad: {response.Error}";
            return;
        }
        _status.Text = visible ? "Mostrando todas las animaciones." : "Animaciones ocultas.";
    }

    private void SetLayersVisible(bool visible)
    {
        _layersVisible = visible;
        _toggleButton.Text = visible ? "Ocultar todo" : "Mostrar todo";
        if (!visible)
            _status.Text = "Las animaciones están ocultas: pulsa «Mostrar todo» para verlas en el escritorio.";
    }
}
