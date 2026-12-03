using System.Text;
using System.Xml;
using System.Xml.Linq;
using TwinCatMcp.Source.Models;

namespace TwinCatMcp.Source;

/// <summary>
/// Loads and saves a single TwinCAT &lt;TcPlcObject&gt; XML file (.TcPOU/.TcGVL/.TcDUT) without disturbing
/// anything the TwinCAT IDE cares about: GUIDs, &lt;LineIds&gt;, element order, whitespace, or CDATA wrappers.
///
/// The file is kept as text. A write replaces the content of exactly one element (a declaration or an ST body) in
/// that text and leaves every other character as it was: the byte order mark, line ends, character references,
/// attribute quoting and the other members of the POU. Reading a text region returns what an XML reader sees: the
/// concatenation of all its text and CDATA nodes (a value containing <c>]]&gt;</c> is stored as several CDATA
/// sections). Saving goes to a temporary file in the same folder, which then replaces the original, and the file
/// is read again to confirm it holds what was written.
/// </summary>
public sealed class TcPlcObjectDocument
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private readonly string? _notWritable;
    private byte[] _diskBytes;
    private string _text;
    private XElement _objectElement = null!;
    private Dictionary<XElement, XmlElementSpan> _spans = null!;

    public string FilePath { get; }
    public PlcObjectKind Kind { get; }
    public string Name { get; private set; } = "";
    public string Guid { get; private set; } = "";

    /// <summary>The file starts with a UTF-8 byte order mark; a save keeps it.</summary>
    public bool HasByteOrderMark { get; }

    /// <summary>The line end most used in the file as loaded ("\r\n", "\n" or "\r"); new text is written with it.</summary>
    public string LineEnding { get; }

    /// <summary>The text differs from what was loaded or last saved.</summary>
    public bool IsModified => !_diskBytes.AsSpan().SequenceEqual(RenderBytes());

    /// <summary>SHA-256 (lower-case hex) of the file bytes as loaded or last saved.</summary>
    public string FileSha256 => Sha256(_diskBytes);

    /// <summary>SHA-256 (lower-case hex) of bytes, the form <see cref="FileSha256"/> uses.</summary>
    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

    /// <summary>SHA-256 of the file as it is on disk now.</summary>
    public static string HashFile(string filePath) => Sha256(ReadShared(filePath));

    /// <summary>Element names of the members a POU file holds below the object (a property holds Get and Set).</summary>
    public static readonly IReadOnlyList<string> MemberElementNames = ["Action", "Method", "Property", "Get", "Set", "Transition"];

    private TcPlcObjectDocument(string filePath, PlcObjectKind kind, byte[] bytes)
    {
        FilePath = filePath;
        Kind = kind;
        _diskBytes = bytes;
        HasByteOrderMark = bytes.AsSpan().StartsWith(Utf8Bom);
        var body = bytes.AsSpan(HasByteOrderMark ? Utf8Bom.Length : 0);
        try
        {
            _text = StrictUtf8.GetString(body);
        }
        catch (DecoderFallbackException)
        {
            // Readable, but a save could not give back the original bytes.
            _text = Encoding.UTF8.GetString(body);
            _notWritable = $"'{filePath}' is not valid UTF-8; it can be read but is not rewritten.";
        }
        LineEnding = DominantLineEnding(_text);
        Reparse();
    }

    public static TcPlcObjectDocument Load(string filePath)
    {
        var extension = Path.GetExtension(filePath);
        if (!PlcObjectKindExtensions.TryFromExtension(extension, out var kind))
            throw new NotSupportedException($"'{filePath}': unsupported TwinCAT object file extension '{extension}'");
        return new TcPlcObjectDocument(filePath, kind, ReadShared(filePath));
    }

    /// <summary>The raw declaration text (the VAR…END_VAR / TYPE…END_TYPE block), as an XML reader sees it.</summary>
    /// <param name="memberPath">Names below the object for a member (an action, a method, a property and its Get), or null for the object.</param>
    public string GetDeclarationText(IReadOnlyList<string>? memberPath = null)
    {
        var owner = Resolve(memberPath);
        var declaration = owner.Element("Declaration")
            ?? throw new InvalidDataException($"'{FilePath}': {Describe(owner)} has no <Declaration><![CDATA[...]]></Declaration>");
        return TextOf(declaration);
    }

    /// <summary>The declaration text, or null when the object or member has none (actions and transitions have none).</summary>
    public string? TryGetDeclarationText(IReadOnlyList<string>? memberPath = null)
    {
        var declaration = Resolve(memberPath).Element("Declaration");
        return declaration is null ? null : TextOf(declaration);
    }

    /// <summary>
    /// Every member below the object, depth first in file order: actions, methods, properties with their Get and Set,
    /// and transitions. <see cref="PlcMemberInfo.Name"/> is the path below the object ("P_Value.Get").
    /// </summary>
    public IReadOnlyList<PlcMemberInfo> Members()
    {
        var members = new List<PlcMemberInfo>();
        Collect(_objectElement, "");
        return members;

        void Collect(XElement parent, string prefix)
        {
            foreach (var element in parent.Elements().Where(IsMember))
            {
                var path = prefix + (string?)element.Attribute("Name");
                members.Add(Info(element, path));
                Collect(element, path + ".");
            }
        }
    }

    /// <summary>The member at <paramref name="memberPath"/>, with its names spelled as stored. Throws <see cref="InvalidDataException"/> when there is none.</summary>
    public PlcMemberInfo DescribeMember(IReadOnlyList<string> memberPath)
    {
        var element = Resolve(memberPath);
        var names = element.AncestorsAndSelf().TakeWhile(e => e != _objectElement).Reverse().Select(e => (string?)e.Attribute("Name") ?? "");
        return Info(element, string.Join('.', names));
    }

    private static PlcMemberInfo Info(XElement element, string path)
    {
        var body = BodyOf(element);
        string? language = null;
        if (body is not null)
        {
            language = body.Name.LocalName;
            if (GraphicalBody.StorageFormats.Contains(language, StringComparer.Ordinal))
                language = language == "NWL" ? ViewLanguage(body) : language;
        }
        return new PlcMemberInfo(path, element.Name.LocalName, (string?)element.Attribute("Id"), language);
    }

    // FBD or LD, from DefaultViewMode, as GraphicalBody reads it.
    private static string ViewLanguage(XElement nwl)
    {
        var mode = nwl.Descendants("v").FirstOrDefault(v => (string?)v.Attribute("n") == "DefaultViewMode")?.Value.Trim('"') ?? "";
        return mode.StartsWith("Ld", StringComparison.OrdinalIgnoreCase) ? "LD" : "FBD";
    }

    private static bool IsMember(XElement element)
        => element.Attribute("Name") is not null && MemberElementNames.Contains(element.Name.LocalName, StringComparer.Ordinal);

    /// <summary>The implementation (body) text of a text body (ST); null for graphical bodies and for GVLs/DUTs, which have none.</summary>
    public string? GetImplementationText(IReadOnlyList<string>? memberPath = null)
    {
        var body = BodyOf(Resolve(memberPath));
        if (body is null)
            return null;
        if (body.Name.LocalName.Equals("ST", StringComparison.OrdinalIgnoreCase))
            return TextOf(body);
        // Another text language: a body that holds CDATA and no elements.
        return !body.HasElements && body.Nodes().OfType<XCData>().Any() ? TextOf(body) : null;
    }

    /// <summary>
    /// The implementation language element name: "ST" for text, or a graphical one ("NWL" for FBD/LD networks,
    /// "SFC", "CFC", ...), whose body is XML rather than text. Null if this object has no implementation.
    /// </summary>
    public string? GetImplementationLanguage(IReadOnlyList<string>? memberPath = null) => BodyOf(Resolve(memberPath))?.Name.LocalName;

    /// <summary>
    /// The XML of a graphical implementation (&lt;NWL&gt;, &lt;SFC&gt;, &lt;CFC&gt;, ...) exactly as stored in the file, or null
    /// for Structured Text and objects without a body.
    /// </summary>
    public string? GetGraphicalImplementationXml(IReadOnlyList<string>? memberPath = null)
    {
        var body = BodyOf(Resolve(memberPath));
        if (body is null || body.Name.LocalName.Equals("ST", StringComparison.OrdinalIgnoreCase) || !body.HasElements)
            return null;
        var span = _spans[body];
        return _text[span.Start..span.End];
    }

    /// <summary>Readable name of an implementation language element (NWL is TwinCAT's FBD/LD network format).</summary>
    public static string DescribeLanguage(string language) => language.ToUpperInvariant() switch
    {
        "NWL" => "FBD/LD (network language, NWL)",
        "SFC" => "SFC",
        "CFC" => "CFC",
        "UML" or "UMLSC" => "UML statechart",
        _ => language,
    };

    /// <summary>
    /// Replaces the declaration text. Only the content of the &lt;Declaration&gt; element changes in the file text; it
    /// becomes one CDATA section (several when the text contains <c>]]&gt;</c>), with the file's line ends.
    /// </summary>
    public void SetDeclarationText(string text, IReadOnlyList<string>? memberPath = null)
    {
        var owner = Resolve(memberPath);
        var declaration = owner.Element("Declaration")
            ?? throw new InvalidDataException($"'{FilePath}': {Describe(owner)} has no <Declaration><![CDATA[...]]></Declaration> to edit");
        ReplaceContent(declaration, text);
    }

    /// <summary>Same contract as <see cref="SetDeclarationText"/>, for the &lt;Implementation&gt;&lt;ST&gt;...&lt;/ST&gt;&lt;/Implementation&gt; body.</summary>
    public void SetImplementationText(string text, IReadOnlyList<string>? memberPath = null)
    {
        var owner = Resolve(memberPath);
        var body = BodyOf(owner);
        if (body is not null && !body.Name.LocalName.Equals("ST", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"'{FilePath}': {Describe(owner)} is implemented in {DescribeLanguage(body.Name.LocalName)}, " +
                "a graphical language stored as XML. Only Structured Text bodies can be edited; the declaration can still be written.");
        if (body is null)
            throw new InvalidDataException($"'{FilePath}': {Describe(owner)} has no editable <Implementation> body (GVLs/DUTs have none)");
        ReplaceContent(body, text);
    }

    /// <summary>
    /// Replaces a graphical body (&lt;NWL&gt;, &lt;CFC&gt;, &lt;SFC&gt;) with <paramref name="xml"/>, which must have the same
    /// root element. The text from the start tag of the old body to its end tag is replaced by
    /// <paramref name="xml"/> as given; every other character of the file stays as it was. The caller checks the
    /// body (<see cref="GraphicalWriteGuard"/>) before.
    /// </summary>
    public void SetGraphicalImplementationXml(string xml, IReadOnlyList<string>? memberPath = null)
    {
        var owner = Resolve(memberPath);
        var body = BodyOf(owner);
        if (body is null || body.Name.LocalName.Equals("ST", StringComparison.OrdinalIgnoreCase) || !body.HasElements)
            throw new InvalidDataException($"'{FilePath}': {Describe(owner)} has no graphical body to replace.");
        XmlConvert.VerifyXmlChars(xml);
        var trimmed = xml.Trim().TrimStart('﻿');
        // An XML declaration belongs to a file, not to an element inside one.
        if (trimmed.StartsWith("<?xml", StringComparison.Ordinal) && trimmed.IndexOf("?>", StringComparison.Ordinal) is var end and > 0)
            trimmed = trimmed[(end + 2)..].TrimStart();
        var root = GraphicalBody.Parse(trimmed, expectedRoot: body.Name.LocalName).Root;
        if (root.Name.Namespace != body.Name.Namespace)
            throw new InvalidDataException($"'{FilePath}': the new body's root element is in another namespace than <{body.Name.LocalName}>.");
        var span = _spans[body];
        var previous = _text;
        _text = _text[..span.Start] + trimmed + _text[span.End..];
        try
        {
            Reparse();
        }
        catch
        {
            _text = previous;
            Reparse();
            throw;
        }
    }

    /// <summary>
    /// Writes the document to disk: to a temporary file in the same folder first, which then replaces the file, so
    /// a failure never leaves a half-written file. The text is checked as XML before anything is written, and the
    /// file is read again afterwards; an <see cref="IOException"/> says when it does not hold the written bytes.
    /// </summary>
    /// <param name="expectedFileSha256">When given, the file is read just before it is replaced, and
    /// <see cref="PlcFileChangedException"/> is thrown (nothing written) when its SHA-256 differs.</param>
    public void Save(string? expectedFileSha256 = null)
    {
        if (_notWritable is not null)
            throw new InvalidDataException(_notWritable);

        // Text that is not well-formed XML must never reach the file the IDE reads.
        _ = ParseText(_text);

        var bytes = RenderBytes();
        if (expectedFileSha256 is not null)
        {
            var current = HashFile(FilePath);
            if (!string.Equals(current, expectedFileSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new PlcFileChangedException(FilePath, expectedFileSha256.Trim(), current);
        }
        WriteAtomically(FilePath, bytes);

        var stored = ReadShared(FilePath);
        if (!stored.AsSpan().SequenceEqual(bytes))
            throw new IOException($"'{FilePath}' was written, but reading it back gives different content ({stored.Length} bytes, {bytes.Length} written). Another program may have changed it.");
        _diskBytes = bytes;
    }

    /// <summary>The bytes <see cref="Save"/> would write (used for dry-run previews).</summary>
    public byte[] RenderBytes()
    {
        var body = StrictUtf8.GetBytes(_text);
        return HasByteOrderMark ? [.. Utf8Bom, .. body] : body;
    }

    /// <summary>The text of an element as an XML reader sees it: all its text and CDATA child nodes, joined.</summary>
    public static string TextOf(XElement element) => string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value));

    /// <summary>
    /// Element content holding <paramref name="value"/> as CDATA. CDATA cannot contain <c>]]&gt;</c>, so the value is
    /// split there into two sections (<c>]]</c> ends the first, <c>&gt;</c> starts the next); a reader joins them again.
    /// </summary>
    public static string ToCData(string value) => "<![CDATA[" + value.Replace("]]>", "]]]]><![CDATA[>", StringComparison.Ordinal) + "]]>";

    private void ReplaceContent(XElement element, string value)
    {
        // A character XML does not allow (U+0001, a lone surrogate) would make the file unreadable: refuse it here.
        XmlConvert.VerifyXmlChars(value);
        var span = _spans[element];
        var content = ToCData(WithLineEnding(value, LineEnding));
        if (span.SelfClosing)
        {
            var startTag = _text[span.Start..span.End];
            var open = startTag[..^2].TrimEnd() + ">";
            _text = _text[..span.Start] + open + content + $"</{span.Name}>" + _text[span.End..];
        }
        else
        {
            _text = _text[..span.StartTagEnd] + content + _text[span.ContentEnd..];
        }
        Reparse();
    }

    private void Reparse()
    {
        var document = ParseText(_text);

        var root = document.Root;
        if (root is null || root.Name.LocalName != "TcPlcObject")
            throw new InvalidDataException($"'{FilePath}': expected root element <TcPlcObject>, found <{root?.Name.LocalName ?? "null"}>");
        var objectElement = root.Element(Kind.RootElementName())
            ?? throw new InvalidDataException($"'{FilePath}': expected <{Kind.RootElementName()}> child of <TcPlcObject>");

        var elements = root.DescendantsAndSelf().ToList();
        var spans = XmlTextSpans.Scan(_text);
        if (spans.Count != elements.Count)
            throw new InvalidDataException($"'{FilePath}': the element positions in the text could not be matched ({spans.Count} found, {elements.Count} parsed).");
        var map = new Dictionary<XElement, XmlElementSpan>(elements.Count);
        for (var i = 0; i < elements.Count; i++)
        {
            var name = spans[i].Name;
            if (!string.Equals(name[(name.IndexOf(':') + 1)..], elements[i].Name.LocalName, StringComparison.Ordinal))
                throw new InvalidDataException($"'{FilePath}': the element positions in the text could not be matched at <{name}>.");
            map[elements[i]] = spans[i];
        }

        _objectElement = objectElement;
        _spans = map;
        Name = (string?)objectElement.Attribute("Name") ?? throw new InvalidDataException($"'{FilePath}': missing Name attribute");
        Guid = (string?)objectElement.Attribute("Id") ?? throw new InvalidDataException($"'{FilePath}': missing Id attribute");
    }

    private static XDocument ParseText(string text)
    {
        using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    private XElement Resolve(IReadOnlyList<string>? memberPath)
    {
        var element = _objectElement;
        foreach (var name in memberPath ?? [])
        {
            var parent = element;
            element = parent.Elements().Where(IsMember).FirstOrDefault(e => string.Equals((string?)e.Attribute("Name"), name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException($"'{FilePath}': {Describe(parent)} has no member '{name}'" +
                    (parent.Elements().Where(IsMember).Select(e => (string?)e.Attribute("Name")).ToList() is { Count: > 0 } names
                        ? $" (it has {string.Join(", ", names)})." : "."));
        }
        return element;
    }

    private static XElement? BodyOf(XElement owner) => owner.Element("Implementation")?.Elements().FirstOrDefault();

    private static string Describe(XElement element) => $"<{element.Name.LocalName} Name=\"{(string?)element.Attribute("Name")}\">";

    private static string WithLineEnding(string value, string lineEnding)
    {
        var lf = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return lineEnding == "\n" ? lf : lf.Replace("\n", lineEnding, StringComparison.Ordinal);
    }

    /// <summary>The line end used most in <paramref name="text"/>; CRLF (TwinCAT's own) when there is none or a tie.</summary>
    public static string DominantLineEnding(string text)
    {
        int crlf = 0, lf = 0, cr = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') { crlf++; i++; }
                else cr++;
            }
            else if (text[i] == '\n')
            {
                lf++;
            }
        }
        if (lf > crlf && lf >= cr)
            return "\n";
        if (cr > crlf && cr > lf)
            return "\r";
        return "\r\n";
    }

    private static void WriteAtomically(string path, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var temp = Path.Combine(directory, $".{Path.GetFileName(path)}.{System.Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(path))
            {
                try
                {
                    File.Replace(temp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                }
                catch (PlatformNotSupportedException)
                {
                    File.Move(temp, path, overwrite: true);
                }
            }
            else
            {
                File.Move(temp, path);
            }
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    // XAE may be writing the file at this moment; read it shared and give a writer a moment to finish.
    private static byte[] ReadShared(string filePath)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                return buffer.ToArray();
            }
            catch (IOException) when (attempt < 5 && File.Exists(filePath))
            {
                Thread.Sleep(100);
            }
        }
    }
}

/// <summary>The file changed on disk after it was loaded; nothing was written.</summary>
public sealed class PlcFileChangedException(string filePath, string expectedSha256, string currentSha256)
    : IOException($"'{filePath}' changed on disk after it was read (expected SHA-256 {expectedSha256[..Math.Min(12, expectedSha256.Length)]}, now {currentSha256[..12]}). Nothing was written.")
{
    public string FilePath { get; } = filePath;
    public string ExpectedSha256 { get; } = expectedSha256;
    public string CurrentSha256 { get; } = currentSha256;
}
