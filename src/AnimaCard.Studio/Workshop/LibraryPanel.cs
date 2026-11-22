using System.Diagnostics;
using AnimaCard.Shared;

namespace AnimaCard.Studio.Workshop;

/// <summary>Biblioteca dentro de la ventana principal: miniatura, aplicar al escritorio y desinstalar.</summary>
internal sealed class LibraryPanel : UserControl
{
    private readonly EngineClient _client;
    private readonly LocalLibrary _library;
    private readonly WorkshopClient _workshop;

    private readonly ListView _list = new();
    private readonly ImageList _thumbs = new() { ImageSize = new Size(112, 112), ColorDepth = ColorDepth.Depth32Bit };
    private readonly Button _applyButton = new();
    private readonly Button _removeButton = new();
    private readonly Button _folderButton = new();
    private readonly Button _refreshButton = new();
    private readonly Label _status = new();
    private readonly List<Image> _images = new();

    public LibraryPanel(EngineClient client, LocalLibrary library, WorkshopClient workshop)
    {
        _client = client;
        _library = library;
        _workshop = workshop;
        Dock = DockStyle.Fill;
        Font = new Font("Segoe UI", 9f);

        _list.Dock = DockStyle.Fill;
        _list.View = View.LargeIcon;
        _list.LargeImageList = _thumbs;
        _list.HideSelection = false;
        _list.MultiSelect = false;

        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 46,
            Padding = new Padding(8),
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
        };

        _applyButton.Text = "Aplicar al escritorio";
        _applyButton.Width = 150;
        _applyButton.Click += async (_, _) => await ApplySelectedAsync();

        _removeButton.Text = "Desinstalar";
        _removeButton.Width = 100;
        _removeButton.Click += (_, _) => RemoveSelected();

        _folderButton.Text = "Abrir carpeta";
        _folderButton.Width = 110;
        _folderButton.Click += (_, _) => OpenFolder();

        _refreshButton.Text = "Actualizar";
        _refreshButton.Width = 90;
        _refreshButton.Click += (_, _) => Render();

        bar.Controls.AddRange(new Control[] { _applyButton, _removeButton, _folderButton, _refreshButton });

        _status.Dock = DockStyle.Bottom;
        _status.Height = 24;
        _status.TextAlign = ContentAlignment.MiddleLeft;
        _status.Padding = new Padding(10, 0, 0, 0);

        Controls.Add(_list);
        Controls.Add(_status);
        Controls.Add(bar);

        _list.DoubleClick += async (_, _) => await ApplySelectedAsync();
    }

    /// <summary>Al abrir la pestaña se pinta sola: nadie tiene que acordarse de llamarla.</summary>
    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        Render();
    }

    public void Render()
    {
        if (IsDisposed) return;

        var selected = _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as string : null;

        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var entry in _library.All())
        {
            var item = new ListViewItem(entry.Title)
            {
                Tag = entry.Id,
                Name = entry.Id,
                ToolTipText = $"{entry.SizeText} · descargado {entry.AddedText}\n{entry.AssetPath}",
            };
            if (_thumbs.Images.ContainsKey(entry.Id)) item.ImageKey = entry.Id;
            if (entry.Id == selected) item.Selected = true;
            _list.Items.Add(item);
        }
        _list.EndUpdate();

        _status.Text = $"{_list.Items.Count} animación(es) en la biblioteca. Doble clic para aplicar.";
        Log.Write(AppPaths.StudioLogFile, $"biblioteca: {_list.Items.Count} entrada(s) mostradas");
        _ = LoadThumbnailsAsync();
    }

    private async Task LoadThumbnailsAsync()
    {
        foreach (var entry in _library.All())
        {
            if (IsDisposed) return;
            if (_thumbs.Images.ContainsKey(entry.Id)) continue;

            var preview = await _workshop.GetPreviewAsync(
                new WorkshopItem { Id = entry.Id, PreviewUrl = entry.PreviewUrl }, CancellationToken.None);
            if (preview is null) continue;

            Bitmap? thumb = null;
            try { thumb = MakeThumb(preview, 112); }
            catch (Exception ex) { Log.Error(AppPaths.StudioLogFile, $"biblioteca: miniatura de {entry.Id}", ex); }
            if (thumb is null) continue;
            if (IsDisposed) { thumb.Dispose(); return; }

            _images.Add(thumb);
            _thumbs.Images.Add(entry.Id, thumb);
            var node = _list.Items[entry.Id];
            if (node is not null) node.ImageKey = entry.Id;
        }
    }

    private async Task ApplySelectedAsync()
    {
        if (_list.SelectedItems.Count == 0)
        {
            _status.Text = "Selecciona una animación de la biblioteca.";
            return;
        }

        var id = _list.SelectedItems[0].Tag as string;
        var entry = id is null ? null : _library.Find(id);
        if (entry is null) return;

        if (!File.Exists(entry.AssetPath))
        {
            _status.Text = $"El archivo ya no existe: {entry.AssetPath}";
            return;
        }

        _status.Text = "Aplicando…";
        Log.Write(AppPaths.StudioLogFile, $"biblioteca: aplicar {entry.Id} «{entry.Title}» {entry.AssetPath}");

        var response = await _client.SendAsync(IpcContract.ApplyAsset,
            new ApplyAssetPayload { Path = entry.AssetPath }, 120000);

        if (response.Ok)
        {
            _status.Text = $"«{entry.Title}» aplicada al escritorio.";
        }
        else
        {
            Log.Error(AppPaths.StudioLogFile, $"biblioteca: no se pudo aplicar {entry.Id}: {response.Error}");
            _status.Text = $"No se pudo aplicar: {response.Error}";
        }
    }

    private void RemoveSelected()
    {
        if (_list.SelectedItems.Count == 0) return;
        var id = _list.SelectedItems[0].Tag as string;
        if (id is null) return;

        var entry = _library.Find(id);
        if (entry is null) return;

        var answer = MessageBox.Show(this,
            $"¿Quitar «{entry.Title}» de la biblioteca y borrar sus archivos descargados?",
            "AnimaCard", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;

        _library.Remove(id, deleteFiles: true);
        Render();
        _status.Text = "Eliminada de la biblioteca.";
    }

    private void OpenFolder()
    {
        if (_list.SelectedItems.Count == 0) return;
        var id = _list.SelectedItems[0].Tag as string;
        var entry = id is null ? null : _library.Find(id);
        if (entry is null) return;

        var folder = Directory.Exists(entry.Folder)
            ? entry.Folder
            : Path.GetDirectoryName(entry.AssetPath);

        try
        {
            if (folder is not null && Directory.Exists(folder))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _status.Text = $"No se pudo abrir la carpeta: {ex.Message}";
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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var image in _images) image.Dispose();
            _images.Clear();
            _thumbs.Images.Clear();
            _thumbs.Dispose();
        }
        base.Dispose(disposing);
    }
}
