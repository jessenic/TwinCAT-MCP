using System.Text.RegularExpressions;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Symbols;

/// <summary>Where an <see cref="HmiSymbolEntry"/> was seen.</summary>
[Flags]
public enum HmiSymbolSources
{
    None = 0,
    /// <summary>In the project's server config (SYMBOLS), i.e. mapped in the project.</summary>
    Mapped = 1,
    /// <summary>In a running engineering server's ListSymbols.</summary>
    Live = 2,
    /// <summary>In a PLC .tmc file: the variable exists in the PLC.</summary>
    Tmc = 4,
}

/// <summary>
/// One symbol a page could bind.
/// </summary>
/// <param name="Name">What goes inside <c>%s%...%/s%</c>. For an unmapped TMC variable it is the name the IDE proposes
/// when mapping it; the binding only works after the symbol is mapped.</param>
/// <param name="Sources">Which sources know the symbol.</param>
/// <param name="PlcPath">The ADS path in the PLC ("MAIN.bStart"), for PLC symbols. For a mapped symbol the TMC resolved,
/// array indices are the PLC's own (MAPPING "a[0]" on ARRAY [1..8] is "a[1]"); otherwise it is the MAPPING as written.</param>
/// <param name="Type">The IEC type from the TMC, else the type name in the server's schema ref.</param>
/// <param name="Comment">The PLC comment.</param>
/// <param name="Mapped">True when the server knows the name itself (config or live). A member of a mapped struct is not
/// mapped itself but still binds: see <see cref="ViaMappedParent"/>.</param>
/// <param name="Domain">The server extension ("ADS", "TcHmiSrv", ...); null for an unmapped TMC variable.</param>
/// <param name="SchemaRef">The server's type ref, for mapped symbols.</param>
/// <param name="Runtime">The ADS runtime ("PLC1"), for PLC symbols.</param>
/// <param name="Binding">What to put inside <c>%s%...%/s%</c> today: the name of a mapped symbol, or for a member of a
/// mapped struct the parent's name plus the member path in the server's subsymbol syntax
/// ("PLC1.GVL.stOuter::nCount", nested levels "PLC1.GVL.stOuter::stInner::rValue", as the
/// projects bind them). Null when nothing binds yet and the symbol has to be mapped first.</param>
/// <param name="ViaMappedParent">True for a TMC variable that lies under a mapped symbol's address: it needs no mapping
/// of its own and binds through <see cref="Binding"/>; the dotted <see cref="Name"/> would not resolve.</param>
public sealed record HmiSymbolEntry(
    string Name,
    HmiSymbolSources Sources,
    string? PlcPath,
    string? Type,
    string? Comment,
    bool Mapped,
    string? Domain = null,
    string? SchemaRef = null,
    string? Runtime = null,
    string? Binding = null,
    bool ViaMappedParent = false)
{
    /// <summary>True when a binding resolves today: mapped itself or reachable through a mapped parent.</summary>
    public bool Bindable => Binding is not null;
}

/// <summary>
/// The symbols a page can bind, merged from the project's mapped symbols, a running server's symbol list and the
/// PLC's TMC files. Mapped and live symbols are matched by name; a TMC variable is matched to a mapped symbol by its
/// ADS address (MAPPING), not by name, because a mapped name can differ from the PLC path (renamed variables, array
/// elements mapped as "aMotors.0.rSpeed"). TMC variables nobody mapped are listed too, marked <c>Mapped = false</c>, so an
/// agent can tell "exists in the PLC but needs map_hmi_symbol" from "does not exist". A TMC variable below a mapped
/// symbol (a member of a mapped struct or FB) needs no mapping: the server serves it as a subsymbol of the parent, so it
/// is marked <see cref="HmiSymbolEntry.ViaMappedParent"/> with the parent-relative <see cref="HmiSymbolEntry.Binding"/>
/// ("PLC1.X.Struct::Member"), the form the projects use hundreds of times. Listing those as "map it first" made agents map
/// every member or bind the dotted name, which does not resolve.
/// </summary>
public sealed class HmiSymbolIndex
{
    private readonly Dictionary<string, HmiSymbolEntry> _byName;

    private HmiSymbolIndex(List<HmiSymbolEntry> entries, IReadOnlyList<HmiProjectIssue> issues, IEnumerable<(string Alias, HmiSymbolEntry Entry)> aliases)
    {
        Entries = entries;
        Issues = issues;
        _byName = new Dictionary<string, HmiSymbolEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries) _byName.TryAdd(entry.Name, entry);
        // "PLC1.X.Struct::Member" finds the member too; mapped names come first, so they keep their own key.
        foreach (var entry in entries)
            if (entry.Binding is { } binding)
                _byName.TryAdd(binding, entry);
        foreach (var (alias, entry) in aliases)
            _byName.TryAdd(alias, entry);
    }

    /// <summary>All entries: mapped/live ones first (in source order), then TMC variables (members of mapped symbols
    /// and unmapped ones, in TMC order).</summary>
    public IReadOnlyList<HmiSymbolEntry> Entries { get; }

    /// <summary>
    /// Why the list may be incomplete, as passed to <see cref="Build"/> (e.g. <see cref="HmiMappedSymbolsResult.Issues"/>:
    /// no server config, so nothing shows as mapped). Show them next to the list.
    /// </summary>
    public IReadOnlyList<HmiProjectIssue> Issues { get; }

    /// <param name="mapped">From <see cref="HmiMappedSymbols.Read"/>.</param>
    /// <param name="live">From <see cref="HmiServerSymbolClient.ListSymbolsAsync"/>.</param>
    /// <param name="tmcFiles">From <see cref="HmiTmcSymbols.Load"/>, one per HmiTmcFiles entry.</param>
    /// <param name="includeHidden">Hidden server symbols (server functions, ADS.* internals) are left out unless asked for.</param>
    /// <param name="issues">Issues from reading the sources, kept on <see cref="Issues"/>.</param>
    public static HmiSymbolIndex Build(
        IEnumerable<HmiMappedSymbol>? mapped = null,
        IEnumerable<HmiMappedSymbol>? live = null,
        IEnumerable<HmiTmcSymbols>? tmcFiles = null,
        bool includeHidden = false,
        IEnumerable<HmiProjectIssue>? issues = null)
    {
        var tmcs = tmcFiles?.ToList() ?? [];
        var entries = new List<HmiSymbolEntry>();
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        // (runtime, PLC path) of every mapped symbol -> its name: a TMC variable already mapped is not listed again,
        // and one below a mapped address binds through that name.
        var mappedAddresses = new Dictionary<(string, string), string>(TupleComparer);

        void AddServerSymbol(HmiMappedSymbol symbol, HmiSymbolSources source)
        {
            if (symbol.Hidden && !includeHidden) return;
            if (byName.TryGetValue(symbol.Name, out var index))
            {
                entries[index] = entries[index] with { Sources = entries[index].Sources | source };
                return;
            }

            string? type = null, comment = symbol.Comment, plcPath = symbol.PlcPath;
            var sources = source;
            if (symbol.Runtime is { } runtime && plcPath is not null)
            {
                // MAPPING indexes arrays from 0 whatever the PLC bounds are; the TMC gives the real PLC path.
                var tmc = tmcs.FirstOrDefault(t => string.Equals(t.RootNamespace, runtime, StringComparison.OrdinalIgnoreCase))?.ResolveMapping(plcPath);
                if (tmc is not null)
                {
                    sources |= HmiSymbolSources.Tmc;
                    type = tmc.Type;
                    comment ??= tmc.Comment;
                    plcPath = tmc.PlcPath;
                }
                mappedAddresses.TryAdd((runtime, plcPath), symbol.Name);
            }
            byName[symbol.Name] = entries.Count;
            entries.Add(new HmiSymbolEntry(symbol.Name, sources, plcPath, type ?? symbol.SchemaTypeName, comment, Mapped: true,
                symbol.Domain, symbol.SchemaRef, symbol.Runtime, Binding: symbol.Name));
        }

        foreach (var symbol in mapped ?? []) AddServerSymbol(symbol, HmiSymbolSources.Mapped);
        foreach (var symbol in live ?? []) AddServerSymbol(symbol, HmiSymbolSources.Live);

        foreach (var tmc in tmcs)
        {
            foreach (var symbol in tmc.Symbols)
            {
                if (mappedAddresses.ContainsKey((tmc.RootNamespace, symbol.PlcPath))) continue;
                // A mapped symbol may already own the proposed name for another address; the mapped one is what binds.
                if (byName.ContainsKey(symbol.Name)) continue;
                var binding = BindingThroughParent(mappedAddresses, tmc.RootNamespace, symbol.PlcPath);
                byName[symbol.Name] = entries.Count;
                entries.Add(new HmiSymbolEntry(symbol.Name, HmiSymbolSources.Tmc, symbol.PlcPath, symbol.Type, symbol.Comment, Mapped: false,
                    Runtime: tmc.RootNamespace, Binding: binding, ViaMappedParent: binding is not null));
            }
        }
        // A member mapped itself below a mapped parent (a project may map both "PLC1.GVL.stOuter" and
        // "...stOuter.nCount") binds either way, and pages use the parent spelling
        // (%s%PLC1.GVL.stOuter::nCount%/s%), so Get() resolves that spelling to the mapped entry too.
        // Its Binding stays its own name: that is the binding the server lists.
        var aliases = new List<(string, HmiSymbolEntry)>();
        foreach (var entry in entries)
            if (entry.Mapped && entry.Runtime is { } runtime && entry.PlcPath is { } path
                && BindingThroughParent(mappedAddresses, runtime, path) is { } alias)
                aliases.Add((alias, entry));
        return new HmiSymbolIndex(entries, issues?.ToList() ?? [], aliases);
    }

    /// <summary>
    /// The subsymbol binding of a PLC path below the nearest mapped ancestor: "GVL_IO.stPid.rKp" under
    /// the mapped "PLC1.GVL_IO.stPid" is "PLC1.GVL_IO.stPid::rKp"; each further member
    /// level adds "::". The parent goes by address, so a renamed mapping ("PLC1.Pid" for that path) gives "PLC1.Pid::rKp".
    /// Null without a mapped ancestor. Paths whose remainder holds an array index are left alone: the subsymbol index is
    /// the server's zero-based element offset, not the PLC index, and TMC listings never expand array elements anyway.
    /// </summary>
    private static string? BindingThroughParent(Dictionary<(string, string), string> mappedAddresses, string runtime, string plcPath)
    {
        if (mappedAddresses.Count == 0) return null;
        for (var dot = plcPath.LastIndexOf('.'); dot > 0; dot = plcPath.LastIndexOf('.', dot - 1))
        {
            if (!mappedAddresses.TryGetValue((runtime, plcPath[..dot]), out var parent)) continue;
            var rest = plcPath[(dot + 1)..];
            return rest.Contains('[') ? null : parent + "::" + rest.Replace(".", "::", StringComparison.Ordinal);
        }
        return null;
    }

    /// <summary>
    /// The entry with this exact name (case-insensitive), or null. The subsymbol spelling through a mapped parent
    /// ("PLC1.X.Struct::Member") finds the member, whether it binds through the parent or is mapped itself as well.
    /// </summary>
    public HmiSymbolEntry? Get(string name) => _byName.GetValueOrDefault(name.Trim());

    /// <summary>
    /// Entries whose name or PLC path matches, case-insensitively: a plain pattern is a substring, one with * or ? is a
    /// wildcard over the whole name, and '|' separates alternatives ("Motor|*.bStart"); the subsymbol binding
    /// ("PLC1.X::Member") matches too. Mapped symbols sort first, then members bindable through a mapped parent, then
    /// by name. An empty pattern lists everything.
    /// </summary>
    public IReadOnlyList<HmiSymbolEntry> Search(string? pattern, int limit = 50)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var matchers = (pattern ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(CreateMatcher)
            .ToList();
        return Entries
            .Where(e => matchers.Count == 0 || matchers.Any(m => m(e.Name) || (e.PlcPath is { } path && m(path)) || (e.ViaMappedParent && m(e.Binding!))))
            .OrderByDescending(e => e.Mapped)
            .ThenByDescending(e => e.ViaMappedParent)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();
    }

    private static Func<string, bool> CreateMatcher(string pattern)
    {
        if (pattern.IndexOfAny(['*', '?']) < 0)
            return text => text.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        var regex = new Regex("^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
        return regex.IsMatch;
    }

    private static readonly IEqualityComparer<(string, string)> TupleComparer = new OrdinalIgnoreCaseTupleComparer();

    private sealed class OrdinalIgnoreCaseTupleComparer : IEqualityComparer<(string, string)>
    {
        public bool Equals((string, string) x, (string, string) y)
            => StringComparer.OrdinalIgnoreCase.Equals(x.Item1, y.Item1) && StringComparer.OrdinalIgnoreCase.Equals(x.Item2, y.Item2);

        public int GetHashCode((string, string) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Item1), StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Item2));
    }
}
