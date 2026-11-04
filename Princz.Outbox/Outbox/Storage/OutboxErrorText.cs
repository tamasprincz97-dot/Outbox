using System.Text;

namespace Princz.Outbox.Outbox.Storage;

internal static class OutboxErrorText
{
    private const int MaxLength = 4000;

    /// <summary>
    /// PostgreSQL text rejects NUL and Npgsql rejects unpaired surrogates, which truncation can create.
    /// A rejected error would lose the failure outcome, so the message would never reach its retry limit.
    /// </summary>
    internal static string ForStorage(string error)
    {
        var text = error.Replace("\0", string.Empty);
        if (text.Length > MaxLength) text = text[..MaxLength];
        return Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));
    }
}
