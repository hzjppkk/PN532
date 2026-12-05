using PN532.Contracts;
using PN532.Core.Cards;

namespace PN532.Desktop.Hosting;

public sealed class DocumentWorkspace : IDocumentWorkspace
{
    public CardDocument? Current { get; private set; }

    public event EventHandler? CurrentChanged;

    public void Show(CardDocument document)
    {
        Current = document;
        CurrentChanged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>Used while no login module exists.</summary>
public sealed class AnonymousAccount : IAccountState
{
    public bool IsSignedIn => false;
}
