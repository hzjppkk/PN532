namespace PN532.Core.Cards;

/// <summary>Editable document over immutable snapshots, with undo and modification tracking.</summary>
public sealed class CardDocument
{
    private readonly Stack<CardImage> _undo = new();
    private readonly Stack<CardImage> _redo = new();
    private CardImage? _saved;

    private CardDocument(CardImage image, string? path)
    {
        Image = image;
        Path = path;
        _saved = path is null ? null : image;
    }

    /// <summary>Current snapshot; later edits do not affect a reference already taken.</summary>
    public CardImage Image { get; private set; }

    public string? Path { get; private set; }

    /// <summary>True for a never-saved document as well.</summary>
    public bool IsModified => _saved is null || !_saved.ContentEquals(Image);
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public event EventHandler? Changed;

    public static CardDocument FromImage(CardImage image) => new(image, null);

    public static CardDocument Open(string path) =>
        new(CardFormats.Decode(File.ReadAllBytes(path), CardFormats.FromPath(path)), System.IO.Path.GetFullPath(path));

    public void SetBlock(int block, IReadOnlyList<byte?> bytes)
    {
        var next = Image.WithBlock(block, bytes);
        if (next.ContentEquals(Image))
            return;
        _undo.Push(Image);
        _redo.Clear();
        Apply(next);
    }

    public void Undo() => Step(_undo, _redo);

    public void Redo() => Step(_redo, _undo);

    /// <summary>Writes through a temporary file so a failure leaves the existing file intact.</summary>
    public void Save(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        var content = CardFormats.Encode(Image, CardFormats.FromPath(full));
        var temp = $"{full}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, content);
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }

        Path = full;
        _saved = Image;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Step(Stack<CardImage> from, Stack<CardImage> to)
    {
        if (from.Count == 0)
            return;
        to.Push(Image);
        Apply(from.Pop());
    }

    private void Apply(CardImage image)
    {
        Image = image;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
