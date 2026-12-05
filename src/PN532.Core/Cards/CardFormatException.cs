namespace PN532.Core.Cards;

/// <summary>Input that cannot be read or written without losing or inventing data.</summary>
public sealed class CardFormatException(string message) : Exception(message);
