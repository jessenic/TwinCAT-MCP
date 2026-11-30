using System.Security.Cryptography;
using System.Text;

namespace TwinCatMcp.Hmi.Authoring;

/// <summary>
/// A text file of an HMI project as it is on disk: the decoded text, how to encode it back (encoding and byte order
/// mark) and the SHA-256 of the exact bytes, which is the hash the read tools return and edits check against.
/// </summary>
public sealed class HmiFileText
{
    private HmiFileText(string text, Encoding encoding, bool hasBom, string sha256)
    {
        Text = text;
        Encoding = encoding;
        HasBom = hasBom;
        Sha256 = sha256;
    }

    public string Text { get; }
    public Encoding Encoding { get; }
    public bool HasBom { get; }

    /// <summary>Lower-case hex SHA-256 of the file bytes.</summary>
    public string Sha256 { get; }

    /// <summary>
    /// The file could not be decoded as text without loss of meaning (not valid UTF-8 and no BOM) and was read as
    /// Latin-1. Its text is shown, but writes are refused: new characters could not be encoded the way the rest of
    /// the file is.
    /// </summary>
    public bool UndecodableAsUtf8 { get; private init; }

    /// <summary>The file's line break: the more common of CRLF (the designer's style) and LF; CRLF for a file without line breaks or a tie.</summary>
    public string NewLine => NewLineOf(Text);

    public static string NewLineOf(string text)
    {
        var (crlf, lf) = CountNewLines(text);
        return lf > crlf ? "\n" : "\r\n";
    }

    /// <summary>The text has both CRLF and bare LF line breaks.</summary>
    public static bool HasMixedNewLines(string text)
    {
        var (crlf, lf) = CountNewLines(text);
        return crlf > 0 && lf > 0;
    }

    private static (int Crlf, int Lf) CountNewLines(string text)
    {
        int crlf = 0, lf = 0;
        for (var i = text.IndexOf('\n'); i >= 0; i = text.IndexOf('\n', i + 1))
        {
            if (i > 0 && text[i - 1] == '\r')
                crlf++;
            else
                lf++;
        }
        return (crlf, lf);
    }

    public static HmiFileText Read(string path) => FromBytes(File.ReadAllBytes(path));

    public static HmiFileText FromBytes(byte[] bytes)
    {
        var (encoding, bomLength) = Detect(bytes);
        string text;
        try
        {
            text = encoding.GetString(bytes, bomLength, bytes.Length - bomLength);
        }
        catch (DecoderFallbackException)
        {
            // Not valid UTF-8 (never seen from the designer): Latin-1 round-trips every byte for reading, but the
            // file cannot be written back (see UndecodableAsUtf8).
            encoding = Encoding.Latin1;
            bomLength = 0;
            text = encoding.GetString(bytes);
            return new HmiFileText(text, encoding, false, Hash(bytes)) { UndecodableAsUtf8 = true };
        }
        return new HmiFileText(text, encoding, bomLength > 0, Hash(bytes));
    }

    /// <summary>A new file's text: UTF-8 without BOM, which is what TE2000 writes.</summary>
    public static HmiFileText ForNewFile(string text)
    {
        var encoding = new UTF8Encoding(false, throwOnInvalidBytes: true);
        return new HmiFileText(text, encoding, false, Hash(encoding.GetBytes(text)));
    }

    /// <summary>The bytes of <paramref name="text"/> in this file's encoding, with its BOM if it had one.</summary>
    /// <exception cref="HmiEditException">The file is not valid UTF-8 (<see cref="UndecodableAsUtf8"/>), or the
    /// text cannot be stored in its encoding without changing characters.</exception>
    public byte[] Encode(string text)
    {
        if (UndecodableAsUtf8)
            throw new HmiEditException(UndecodableReason);
        byte[] body;
        try { body = Encoding.GetBytes(text); }
        catch (EncoderFallbackException ex) { throw new HmiEditException($"The new text cannot be stored in the file's encoding ({Encoding.WebName}): {ex.Message}"); }
        if (!string.Equals(Encoding.GetString(body), text, StringComparison.Ordinal))
            throw new HmiEditException($"The new text cannot be stored in the file's encoding ({Encoding.WebName}) without changing characters; nothing was written.");
        if (!HasBom)
            return body;
        var preamble = Encoding.GetPreamble();
        if (preamble.Length == 0)
            preamble = Encoding.UTF8.GetPreamble();
        return [.. preamble, .. body];
    }

    public const string UndecodableReason =
        "The file is not valid UTF-8 (it has bytes in another encoding, e.g. a character pasted from a Windows-1252 text), so it is not written: " +
        "new characters could not be encoded consistently with the rest of the file. Open the file in XAE or an editor, fix or re-save it as UTF-8, then retry.";

    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>Converts every line break of <paramref name="text"/> to <paramref name="newLine"/>.</summary>
    public static string NormalizeNewLines(string text, string newLine)
    {
        var lf = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return newLine == "\n" ? lf : lf.Replace("\n", newLine, StringComparison.Ordinal);
    }

    private static (Encoding Encoding, int BomLength) Detect(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return (new UTF8Encoding(true, throwOnInvalidBytes: true), 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return (new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true), 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return (new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true), 2);
        return (new UTF8Encoding(false, throwOnInvalidBytes: true), 0);
    }
}
