using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using AnimaCard.Shared;

namespace AnimaCard.Studio.Workshop;

/// <summary>
/// Tienda de la Workshop 3474900 dentro de la ventana principal: catálogo, ficha y descarga
/// por SteamCMD. Sin API key, sin cuenta y sin permisos de administrador (plan §13).
/// </summary>
internal sealed class ShopPanel : UserControl
{
    private readonly EngineClient _client;
    private readonly WorkshopClient _workshop;
    private readonly LocalLibrary _library;
    private readonly SteamCmdDownloader _downloader = new();

    private readonly TextBox _search = new();
    private readonly Button _searchButton = new();
    private readonly ComboBox _sort = new();
    private readonly Button _prevButton = new();
    private readonly Button _nextButton = new();
    private readonly Label _pageLabel = new();
    private readonly ListView _list = new();
    private readonly ImageList _thumbs = new() { ImageSize = new Size(128, 128), ColorDepth = ColorDepth.Depth32Bit };
    private readonly PictureBox _preview = new();
    private readonly Label _title = new();
    private readonly Label _meta = new();
    private readonly Label _tags = new();
    private readonly TextBox _description = new();
    private readonly Button _downloadButton = new();
    private readonly Button _cancelButton = new();
    private readonly Button _applyButton = new();
    private readonly Button _folderButton = new();
    private readonly ProgressBar _progress = new();
    private readonly Label _status = new();

    private readonly Dictionary<string, WorkshopItem> _items = new();
    private readonly List<Image> _images = new();
    private WorkshopItem? _selected;
    private Image? _previewImage;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _downloadCts;
    private string? _downloadingId;
    private string _activeSort = "trend";
    private int _page;
    private bool _loading;
    private bool _loadedOnce;

    /// <summary>Avisa a la biblioteca de que hay una descarga nueva.</summary>
    public event Action? LibraryChanged;

    public ShopPanel(EngineClient client, LocalLibrary library, WorkshopClient workshop)
    {
        _client = client;
        _library = library;
        _workshop = workshop;
        Dock = DockStyle.Fill;
        Font = new Font("Segoe UI", 9f);

        // --- barra superior ---
        var top = new Panel { Dock = DockStyle.Top, Height = 48, Padding = new Padding(8, 10, 8, 8) };

        _search.SetBounds(8, 10, 280, 26);
        _search.PlaceholderText = "Buscar en la Workshop…";
        _search.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; _ = LoadPageAsync(1); }
        };

        _searchButton.SetBounds(296, 9, 80, 27);
        _searchButton.Text = "Buscar";
        _searchButton.Click += (_, _) => _ = LoadPageAsync(1);

        _sort.SetBounds(386, 10, 150, 26);
        _sort.DropDownStyle = ComboBoxStyle.DropDownList;
        _sort.Items.AddRange(new object[] { "Tendencia", "Recientes", "Populares" });
        _sort.SelectedIndex = 0;
        _sort.SelectedIndexChanged += (_, _) =>
        {
            _activeSort = _sort.SelectedIndex switch { 1 => "mostrecent", 2 => "popular", _ => "trend" };
            _ = LoadPageAsync(1);
        };

        _prevButton.SetBounds(546, 9, 90, 27);
        _prevButton.Text = "◀ Anterior";
        _prevButton.Enabled = false;
        _prevButton.Click += (_, _) => _ = LoadPageAsync(_page - 1);

        _pageLabel.SetBounds(642, 10, 70, 22);
        _pageLabel.TextAlign = ContentAlignment.MiddleCenter;
        _pageLabel.Text = "Página 1";

        _nextButton.SetBounds(718, 9, 90, 27);
        _nextButton.Text = "Siguiente ▶";
        _nextButton.Click += (_, _) => _ = LoadPageAsync(_page + 1);

        top.Controls.AddRange(new Control[] { _search, _searchButton, _sort, _prevButton, _pageLabel, _nextButton });

        // --- lista + ficha ---
        _list.Dock = DockStyle.Fill;
        _list.View = View.LargeIcon;
        _list.LargeImageList = _thumbs;
        _list.HideSelection = false;
        _list.MultiSelect = false;
        _list.SelectedIndexChanged += (_, _) => ShowDetails();

        var details = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            Padding = new Padding(10),
        };
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        details.RowStyles.Add(new RowStyle(SizeType.Absolute, 200));
        details.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
        details.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        details.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        details.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        details.RowStyles.Add(new RowStyle(SizeType.Absolute, 118));

        _preview.Dock = DockStyle.Fill;
        _preview.SizeMode = PictureBoxSizeMode.Zoom;
        _preview.BackColor = Color.FromArgb(24, 24, 28);

        _title.Dock = DockStyle.Fill;
        _title.Font = new Font("Segoe UI", 10.5f, FontStyle.Bold);
        _title.AutoEllipsis = true;

        _meta.Dock = DockStyle.Fill;
        _meta.ForeColor = Color.DimGray;

        _tags.Dock = DockStyle.Fill;
        _tags.ForeColor = Color.DimGray;
        _tags.AutoEllipsis = true;

        _description.Dock = DockStyle.Fill;
        _description.Multiline = true;
        _description.ReadOnly = true;
        _description.ScrollBars = ScrollBars.Vertical;
        _description.BorderStyle = BorderStyle.FixedSingle;
        _description.BackColor = Color.White;

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(0),
        };

        _downloadButton.Text = "Descargar";
        _downloadButton.Size = new Size(250, 32);
        _downloadButton.Click += async (_, _) => await DownloadAsync();

        _applyButton.Text = "Aplicar al escritorio";
        _applyButton.Size = new Size(250, 30);
        _applyButton.Click += async (_, _) => await ApplyAsync();

        _folderButton.Text = "Abrir carpeta";
        _folderButton.Size = new Size(250, 26);
        _folderButton.Click += (_, _) => OpenFolder();

        _cancelButton.Text = "Cancelar descarga";
        _cancelButton.Size = new Size(250, 26);
        _cancelButton.Visible = false;
        _cancelButton.Click += (_, _) => _downloadCts?.Cancel();

        actions.Controls.AddRange(new Control[] { _downloadButton, _applyButton, _folderButton, _cancelButton });

        details.Controls.Add(_preview, 0, 0);
        details.Controls.Add(_title, 0, 1);
        details.Controls.Add(_meta, 0, 2);
        details.Controls.Add(_tags, 0, 3);
        details.Controls.Add(_description, 0, 4);
        details.Controls.Add(actions, 0, 5);

        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            FixedPanel = FixedPanel.Panel2,
            SplitterWidth = 6,
        };
        // El divisor solo es valido cuando el contenedor ya tiene su tamano real (no en el constructor).
        split.HandleCreated += (_, _) =>
        {
            split.Panel2MinSize = 280;
            split.SplitterDistance = Math.Max(300, split.Width - 310);
        };
        split.Panel1.Controls.Add(_list);
        split.Panel2.Controls.Add(details);

        // --- barra inferior ---
        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 60 };

        _progress.SetBounds(10, 8, 420, 16);
        _progress.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _progress.Style = ProgressBarStyle.Continuous;

        _status.SetBounds(10, 30, 700, 20);
        _status.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _status.Text = "La tienda se carga al abrir esta pestaña.";

        bottom.Controls.AddRange(new Control[] { _progress, _status });

        Controls.Add(split);
        Controls.Add(bottom);
        Controls.Add(top);

        UpdateDownloadState();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (_loadedOnce) return;
        _loadedOnce = true;
        _ = LoadPageAsync(1);
    }

    // ---------- catalogo ----------

    /// <summary>Carga una pagina concreta del catalogo (1 = primera).</summary>
    private async Task LoadPageAsync(int page)
    {
        if (_loading || page < 1) return;
        _loading = true;

        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        _searchButton.Enabled = false;
        _prevButton.Enabled = false;
        _nextButton.Enabled = false;
        _status.Text = $"Cargando página {page}…";

        try
        {
            var items = await _workshop.BrowseAsync(_activeSort, page, _search.Text, ct);
            ct.ThrowIfCancellationRequested();

            _list.Items.Clear();
            _items.Clear();
            foreach (var item in items)
            {
                _items[item.Id] = item;
                var node = new ListViewItem(item.Title) { Tag = item.Id, Name = item.Id };
                if (_thumbs.Images.ContainsKey(item.Id)) node.ImageKey = item.Id;
                _list.Items.Add(node);
            }

            _page = page;
            _pageLabel.Text = $"Página {_page}";

            // La ficha anterior ya no pertenece a esta pagina.
            _selected = null;
            _title.Text = "";
            _meta.Text = "";
            _tags.Text = "";
            _description.Text = "";
            SetPreviewImage(null);

            _status.Text = items.Count == 0
                ? $"La página {_page} no tiene resultados."
                : $"{items.Count} animaciones · página {_page} · sin API key ni cuenta";

            Log.Write(AppPaths.StudioLogFile, $"tienda: pagina {_page} con {items.Count} items");
            _ = LoadThumbnailsAsync(items, ct);
        }
        catch (OperationCanceledException)
        {
            // reemplazado por una busqueda o pagina mas reciente
        }
        catch (Exception ex)
        {
            Log.Error(AppPaths.StudioLogFile, $"tienda: no se pudo cargar la pagina {page}", ex);
            _status.Text = $"No se pudo cargar la tienda: {ex.Message}";
        }
        finally
        {
            _loading = false;
            if (!IsDisposed)
            {
                _searchButton.Enabled = true;
                _prevButton.Enabled = _page > 1;
                _nextButton.Enabled = _list.Items.Count > 0;
            }
        }
    }

    private async Task LoadThumbnailsAsync(IReadOnlyList<WorkshopItem> items, CancellationToken ct)
    {
        try
        {
            await Parallel.ForEachAsync(items,
                new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct },
                async (item, token) =>
                {
                    var path = await _workshop.GetPreviewAsync(item, token);
                    if (path is null) return;

                    Bitmap? thumb = null;
                    try { thumb = MakeThumb(path, 128); }
                    catch (Exception ex) { Log.Error(AppPaths.StudioLogFile, $"tienda: miniatura de {item.Id}", ex); }
                    if (thumb is null) return;

                    if (IsDisposed || !IsHandleCreated) { thumb.Dispose(); return; }
                    try
                    {
                        BeginInvoke(() => AttachThumb(item.Id, thumb));
                    }
                    catch
                    {
                        thumb.Dispose();
                    }
                });
        }
        catch (OperationCanceledException)
        {
            // listado reemplazado
        }
    }

    private void AttachThumb(string id, Bitmap thumb)
    {
        if (IsDisposed) { thumb.Dispose(); return; }
        if (_thumbs.Images.ContainsKey(id)) { thumb.Dispose(); return; }

        _images.Add(thumb);
        _thumbs.Images.Add(id, thumb);

        var node = _list.Items[id];
        if (node is not null) node.ImageKey = id;
        if (_selected?.Id == id && _previewImage is null) _preview.Image = thumb;
    }

    private void ShowDetails()
    {
        if (_list.SelectedItems.Count == 0)
        {
            _selected = null;
            UpdateDownloadState();
            return;
        }

        var id = _list.SelectedItems[0].Tag as string;
        if (id is null || !_items.TryGetValue(id, out var item)) return;

        _selected = item;
        _title.Text = item.Title;
        _meta.Text = $"{item.SizeText}   ·   {item.Views:N0} visitas   ·   {item.Subscriptions:N0} suscripciones   ·   actualizado {item.UpdatedText}";
        _tags.Text = string.IsNullOrWhiteSpace(item.Tags) ? "" : "Etiquetas: " + item.Tags;
        _description.Text = CleanDescription(item.Description);

        UpdateDownloadState();

        var cached = _thumbs.Images.ContainsKey(item.Id) ? _thumbs.Images[item.Id] : null;
        SetPreviewImage(cached);
        if (cached is not null) return;

        _ = LoadLargePreviewAsync(item);
    }

    private async Task LoadLargePreviewAsync(WorkshopItem item)
    {
        try
        {
            var path = await _workshop.GetPreviewAsync(item, CancellationToken.None);
            if (path is null || IsDisposed) return;

            using var source = Image.FromFile(path);
            var copy = new Bitmap(source);
            BeginInvoke(() =>
            {
                if (IsDisposed || _selected?.Id != item.Id) { copy.Dispose(); return; }
                SetPreviewImage(copy);
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Write(AppPaths.StudioLogFile, $"preview grande: {ex.Message}");
        }
    }

    private void SetPreviewImage(Image? image)
    {
        if (ReferenceEquals(_previewImage, image)) return;
        _preview.Image = image;
        _previewImage?.Dispose();
        _previewImage = image;
    }

    // ---------- descarga ----------

    /// <summary>
    /// Estado de los botones segun la seleccion actual. Se recalcula siempre: antes el texto
    /// "Descargar de nuevo" se escribia al terminar la descarga sobre la ficha que estuviera
    /// abierta, asi que una animacion sin descargar aparecia como ya descargada.
    /// </summary>
    private void UpdateDownloadState()
    {
        if (_selected is null)
        {
            _downloadButton.Text = "Descargar";
            _downloadButton.Enabled = false;
            _applyButton.Enabled = false;
            _folderButton.Enabled = false;
            _cancelButton.Visible = false;
            return;
        }

        bool downloading = _downloadingId is not null;
        bool mine = downloading && _downloadingId == _selected.Id;
        bool inLibrary = _library.Contains(_selected.Id);

        _downloadButton.Text = mine
            ? "Descargando…"
            : inLibrary ? "Descargar de nuevo" : $"Descargar ({_selected.SizeText})";
        _downloadButton.Enabled = !downloading;
        _applyButton.Enabled = !downloading;
        _folderButton.Enabled = inLibrary && !downloading;
        _cancelButton.Visible = downloading;
    }

    private async Task DownloadAsync()
    {
        if (_selected is null || _downloadCts is not null) return;
        var item = _selected;

        Log.Write(AppPaths.StudioLogFile, $"tienda: descargar {item.Id} «{item.Title}» ({item.SizeText})");

        _downloadCts = new CancellationTokenSource();
        _downloadingId = item.Id;
        UpdateDownloadState();
        _progress.Style = ProgressBarStyle.Continuous;
        _progress.Value = 0;
        _status.Text = "Preparando descarga…";

        var progress = new Progress<DownloadProgress>(report =>
        {
            if (report.Percent is double percent)
            {
                _progress.Style = ProgressBarStyle.Continuous;
                _progress.Value = (int)Math.Clamp(percent, 0, 100);
            }
            else
            {
                _progress.Style = ProgressBarStyle.Marquee;
            }
            _status.Text = report.Message;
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
            _downloadingId = null;
            UpdateDownloadState();
            _progress.Style = ProgressBarStyle.Continuous;
        }

        if (outcome.Ok && outcome.AssetPath is not null)
        {
            _library.Upsert(new LibraryEntry
            {
                Id = item.Id,
                Title = item.Title,
                AssetPath = outcome.AssetPath,
                Folder = outcome.Folder ?? "",
                PreviewUrl = item.PreviewUrl,
                FileSize = item.FileSize,
                AddedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            });

            _progress.Value = 100;
            _status.Text = $"Descargado y añadido a la biblioteca: {Path.GetFileName(outcome.AssetPath)}";
            UpdateDownloadState();
            Log.Write(AppPaths.StudioLogFile, $"tienda: descargado {item.Id} -> {outcome.AssetPath}");
            LibraryChanged?.Invoke();
        }
        else
        {
            _progress.Value = 0;
            if (outcome.Error == "descarga cancelada")
            {
                Log.Warn(AppPaths.StudioLogFile, $"tienda: descarga cancelada de {item.Id}");
                _status.Text = "Descarga cancelada.";
            }
            else
            {
                Log.Error(AppPaths.StudioLogFile, $"tienda: descarga fallida de {item.Id}: {outcome.Error}");
                _status.Text = $"No se pudo descargar: {outcome.Error}";
            }
        }
    }

    private async Task ApplyAsync()
    {
        if (_selected is null) return;

        var entry = _library.Find(_selected.Id);
        if (entry is null)
        {
            _status.Text = "Descarga primero la animación para poder aplicarla.";
            return;
        }

        if (!File.Exists(entry.AssetPath))
        {
            _status.Text = $"El archivo ya no existe: {entry.AssetPath}";
            return;
        }

        _status.Text = "Aplicando al escritorio…";
        Log.Write(AppPaths.StudioLogFile, $"tienda: aplicar {entry.Id} «{entry.Title}»");

        var response = await _client.SendAsync(IpcContract.ApplyAsset,
            new ApplyAssetPayload { Path = entry.AssetPath }, 120000);

        if (response.Ok)
        {
            _status.Text = $"«{entry.Title}» aplicada al escritorio.";
        }
        else
        {
            Log.Error(AppPaths.StudioLogFile, $"tienda: no se pudo aplicar {entry.Id}: {response.Error}");
            _status.Text = $"No se pudo aplicar: {response.Error}";
        }
    }

    private void OpenFolder()
    {
        if (_selected is null) return;
        var entry = _library.Find(_selected.Id);
        if (entry is null || !Directory.Exists(entry.Folder)) return;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{entry.Folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _status.Text = $"No se pudo abrir la carpeta: {ex.Message}";
        }
    }

    // ---------- utilidades ----------

    private static readonly Regex HtmlTag = new("<[^>]+>", RegexOptions.Compiled);

    private static string CleanDescription(string description)
    {
        if (string.IsNullOrWhiteSpace(description)) return "";
        var text = description
            .Replace("<br />", "\n").Replace("<br/>", "\n").Replace("<br>", "\n")
            .Replace("</p>", "\n");
        text = HtmlTag.Replace(text, "");
        return WebUtility.HtmlDecode(text).Trim();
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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _loadCts?.Cancel(); } catch { }
            try { _downloadCts?.Cancel(); } catch { }

            SetPreviewImage(null);
            foreach (var image in _images) image.Dispose();
            _images.Clear();
            _thumbs.Images.Clear();
            _thumbs.Dispose();
        }
        base.Dispose(disposing);
    }
}
