using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using PN532.Contracts;
using PN532.Core.Cards;

namespace PN532.Presentation;

/// <summary>One block row; setting Hex edits the document.</summary>
public sealed class BlockRow(DocumentViewModel owner, int block) : INotifyPropertyChanged
{
    private byte?[] _bytes = new byte?[CardLayout.BlockSize];

    public int Sector { get; } = CardLayout.SectorOfBlock(block);
    public int Block => block;
    public string Kind { get; } = block == 0 ? "厂商块"
        : CardLayout.TrailerBlock(CardLayout.SectorOfBlock(block)) == block ? "控制块" : "数据";

    public string Hex
    {
        get => BlockText.Format(_bytes, " ");
        set => owner.Edit(block, value);
    }

    public string Ascii => string.Concat(_bytes.Select(b => b is >= 0x20 and < 0x7F ? (char)b.Value : '.'));

    public string Detail => ComputeDetail();

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(byte?[] bytes)
    {
        if (bytes.AsSpan().SequenceEqual(_bytes))
            return;
        _bytes = bytes;
        PropertyChanged?.Invoke(this, new(nameof(Hex)));
        PropertyChanged?.Invoke(this, new(nameof(Ascii)));
        PropertyChanged?.Invoke(this, new(nameof(Detail)));
    }

    private string ComputeDetail()
    {
        if (Kind == "数据" && ValueBlock.TryDecode(_bytes, out var val, out var addr))
            return $"值块: {val} (地址 0x{addr:X2})";
        if (Kind == "控制块" && _bytes[6] is { } b6 && _bytes[7] is { } b7 && _bytes[8] is { } b8)
            return AccessBits.TryDecode(b6, b7, b8, out var info) && info is not null ? info.Summary : "控制位无效";
        return "";
    }
}

/// <summary>Presents the workspace document; only changed rows are refreshed on edits.</summary>
public sealed class DocumentViewModel : INotifyPropertyChanged
{
    private readonly IDocumentWorkspace _workspace;
    private CardDocument? _document;

    public DocumentViewModel(IDocumentWorkspace workspace)
    {
        _workspace = workspace;
        workspace.CurrentChanged += (_, _) => Attach();
        Attach();
    }

    public ObservableCollection<BlockRow> Rows { get; } = [];

    public bool HasDocument => _document is not null;
    public bool CanUndo => _document?.CanUndo == true;
    public bool CanRedo => _document?.CanRedo == true;
    public bool IsModified => _document?.IsModified == true;
    public string? CurrentPath => _document?.Path;

    public string Title => _document is null
        ? "未打开文件"
        : $"{_document.Path ?? "未命名"}{(_document.IsModified ? " *" : "")}（{_document.Image.Layout.SectorCount} 扇区）";

    public string Checks => _document is null ? "" : string.Join(Environment.NewLine, CardChecks.Run(_document.Image));

    public string AccessSummary => _document is null ? "" : BuildAccessSummary(_document.Image);

    private static string BuildAccessSummary(CardImage image)
    {
        var lines = new List<string>();
        for (var sector = 0; sector < image.Layout.SectorCount; sector++)
        {
            var offset = CardLayout.TrailerBlock(sector) * CardLayout.BlockSize;
            if (image[offset + 6] is { } b6 && image[offset + 7] is { } b7 && image[offset + 8] is { } b8
                && AccessBits.TryDecode(b6, b7, b8, out var info) && info is not null)
                lines.Add($"S{sector:D2}: {info.Summary}");
        }

        return string.Join(" | ", lines.Take(4)) + (lines.Count > 4 ? $" …(共 {lines.Count} 扇区)" : "");
    }

    /// <summary>Reason the last operation failed, empty after a successful one.</summary>
    public string Message { get; private set; } = "";

    public string DiffSummary { get; private set; } = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Open(string path)
    {
        DiffSummary = "";
        Try(() => _workspace.Show(CardDocument.Open(path)));
    }

    public void Create(CardLayout layout)
    {
        DiffSummary = "";
        Try(() => _workspace.Show(CardDocument.FromImage(CardImage.Unknown(layout))));
    }

    public void Save(string path) => Try(() => _document?.Save(path));

    public void Undo() => Try(() => _document?.Undo());

    public void Redo() => Try(() => _document?.Redo());

    public void FixBlock0Bcc() => Try(() =>
    {
        if (_document is null)
            return;
        var b0 = _document.Image.GetBlock(0);
        if (b0.AsSpan(0, 4).ToArray().Any(b => !b.HasValue))
            throw new CardFormatException("块 0 前 4 字节含未知数据，无法计算 BCC。");
        var fixedBlock = (byte?[])b0.Clone();
        fixedBlock[4] = CardChecks.ComputeBcc([b0[0]!.Value, b0[1]!.Value, b0[2]!.Value, b0[3]!.Value]);
        _document.SetBlock(0, fixedBlock);
    });

    public void SetValueBlock(int block, int value, byte address) => Try(() =>
    {
        if (_document is null)
            return;
        if (block == 0 || CardLayout.TrailerBlock(CardLayout.SectorOfBlock(block)) == block)
            throw new CardFormatException("块 0 与控制块不能设为值块。");
        var encoded = ValueBlock.Encode(value, address);
        var nullable = Array.ConvertAll(encoded, b => (byte?)b);
        _document.SetBlock(block, nullable);
    });

    public void CompareWithFile(string path) => Try(() =>
    {
        if (_document is null)
            throw new CardFormatException("请先打开或读取当前卡片数据。");
        var other = CardDocument.Open(path);
        var diffs = CardDiff.Compare(_document.Image, other.Image);
        if (diffs.Count == 0 && _document.Image.Layout == other.Image.Layout)
        {
            DiffSummary = $"与 {Path.GetFileName(path)} 完全一致。";
        }
        else
        {
            var header = _document.Image.Layout == other.Image.Layout
                ? $"与 {Path.GetFileName(path)} 共 {diffs.Count} 块存在差异："
                : $"容量不同（当前 {_document.Image.Layout.SectorCount} 扇区，对比 {other.Image.Layout.SectorCount} 扇区）；公共区域共 {diffs.Count} 块差异：";
            var lines = diffs.Take(20).Select(d =>
                $"扇区 {d.Sector} 块 {d.Block}: {BlockText.Format(d.Left, "")} -> {BlockText.Format(d.Right, "")}");
            DiffSummary = header + Environment.NewLine + string.Join(Environment.NewLine, lines)
                + (diffs.Count > 20 ? $"{Environment.NewLine}…另有 {diffs.Count - 20} 块差异" : "");
        }

        PropertyChanged?.Invoke(this, new(nameof(DiffSummary)));
    });

    internal void Edit(int block, string hex) => Try(() => _document?.SetBlock(block, BlockText.Parse(hex)));

    private void Try(Action action)
    {
        try
        {
            action();
            Message = "";
        }
        catch (Exception ex) when (ex is CardFormatException or IOException or UnauthorizedAccessException)
        {
            Message = ex.Message;
        }

        PropertyChanged?.Invoke(this, new(nameof(Message)));
    }

    private void Attach()
    {
        if (_document is not null)
            _document.Changed -= OnDocumentChanged;
        _document = _workspace.Current;
        Rows.Clear();
        if (_document is not null)
        {
            _document.Changed += OnDocumentChanged;
            for (var block = 0; block < _document.Image.Layout.BlockCount; block++)
                Rows.Add(new BlockRow(this, block));
        }

        Refresh();
    }

    private void OnDocumentChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        if (_document is not null)
        {
            foreach (var row in Rows)
                row.Update(_document.Image.GetBlock(row.Block));
        }

        // An empty name refreshes every binding on this object.
        PropertyChanged?.Invoke(this, new(string.Empty));
    }
}
