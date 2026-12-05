using PN532.Core.Cards;

namespace PN532.Contracts;

/// <summary>The one card document shared by all modules. UI thread only.</summary>
public interface IDocumentWorkspace
{
    CardDocument? Current { get; }

    /// <summary>Raised when a different document becomes current, not on edits.</summary>
    event EventHandler? CurrentChanged;

    /// <summary>Replaces the current document; the caller is responsible for unsaved changes.</summary>
    void Show(CardDocument document);
}

/// <summary>Account session as other modules may see it; credentials stay inside the login module.</summary>
public interface IAccountState
{
    bool IsSignedIn { get; }
}
