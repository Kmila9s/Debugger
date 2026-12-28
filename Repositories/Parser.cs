using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Models;


namespace Debugger.Repositories;

/// <summary>
/// Bridge between VHDL source files and the Interpreter module's data models.
/// </summary>
/// <remarks>
/// <para>
/// The Parser class is responsible for reading VHDL source files and extracting
/// structural information to create <see cref="Entity"/> and <see cref="Architecture"/>
/// objects that can be used by the Interpreter module for simulation.
/// </para>
/// <para>
/// <b>Parsing Algorithm:</b>
/// The parser uses a simple state machine approach with three states:
/// <list type="bullet">
/// <item><description><c>it=0</c>: Default state - looking for entity or architecture keywords</description></item>
/// <item><description><c>it=1</c>: Inside entity block - collecting lines until "end" keyword</description></item>
/// <item><description><c>it=2</c>: Inside architecture block - collecting lines until "end" keyword</description></item>
/// </list>
/// </para>
/// <para>
/// <b>Limitations:</b>
/// <list type="bullet">
/// <item><description>Uses string matching rather than full tokenization for structure detection</description></item>
/// <item><description>Does not handle multiline comments</description></item>
/// </list>
/// </para>
/// </remarks>
/// <seealso cref="Entity"/>
/// <seealso cref="Architecture"/>
public class Parser
{
    /// <summary>
    /// Gets the raw content of the VHDL file.
    /// </summary>
    /// <value>The complete text content of the VHDL file as read from disk.</value>
    public string FileContent { get; private set; }

    /// <summary>
    /// Gets the list of parsed Entity objects.
    /// </summary>
    /// <value>
    /// A list of <see cref="Entity"/> objects created from the VHDL file.
    /// Each entity includes its associated architecture after successful parsing.
    /// </value>
    public List<Entity> Entities { get; private set; } = new();

    /// <summary>
    /// Structured diagnostics collected during the most recent <see cref="ParseFile()"/>
    /// call. Errors that used to propagate as a <c>ParserException</c>
    /// still do — but we also mirror them here so the Editor can surface
    /// line-accurate Monaco markers without catching exceptions.
    /// Warnings (missing semicolons, style lapses, etc.) are pushed here and
    /// don't interrupt the parse path.
    /// </summary>
    public List<global::Parser.Models.Diagnostic> Diagnostics { get; private set; } = new();

    /// <summary>
    /// Keywords that should not be treated as end-block markers when they
    /// follow <c>end</c>. Without these, lines like <c>end loop;</c> inside a
    /// for-loop or <c>end case;</c> inside a process body would prematurely
    /// terminate the architecture and feed Synthesize() a truncated chunk.
    /// </summary>
    private List<string> _excludedEnds = new()
    {
        "if", "when", "process", "loop", "case", "generate", "record",
        "component", "block", "units"
    };

    /// <summary>
    /// Initializes a new instance of the <see cref="Parser"/> class.
    /// </summary>
    /// <param name="design">The load the file is read in: its registries, its log, its progress.</param>
    /// <param name="filePath">The path to the VHDL file to parse.</param>
    /// <exception cref="FileNotFoundException">Thrown if the specified file does not exist.</exception>
    /// <remarks>
    /// The constructor reads the entire file content into memory during initialization.
    /// </remarks>
    public Parser(Interpreter.Vhdl.Analysis.DesignContext design, string filePath)
    {
        if (!File.Exists(filePath)) throw new FileNotFoundException($"\"{filePath}\" does not exist: there is no VHDL file to parse", filePath);
        Design = design;
        FileContent = Interpreter.Vhdl.Analysis.GenericPackages.Read(design, filePath);
    }

    private Parser(Interpreter.Vhdl.Analysis.DesignContext design)
    {
        Design = design;
        FileContent = string.Empty;
    }

    /// <summary>The load this parser reads in (v3.2.7 C3): its entities and architectures are analysed there.</summary>
    public Interpreter.Vhdl.Analysis.DesignContext Design { get; }

    /// <summary>
    /// False for a unit's text read without its context clause (a companion unit of another file, G21): its units see
    /// every package, and no name is reported as not visible (v3.2.7 C8).
    /// </summary>
    public bool KnowsContext { get; init; } = true;

    /// <summary>
    /// Creates a parser over in-memory source text (e.g. an elaborated,
    /// flattened design) so callers never have to round-trip it through a
    /// temporary file.
    /// </summary>
    /// <param name="design">The load the source is read in.</param>
    /// <param name="source">The complete VHDL source to parse.</param>
    /// <param name="knowsContext">False for a unit's text without its context clause (<see cref="KnowsContext"/>).</param>
    public static Parser FromSource(Interpreter.Vhdl.Analysis.DesignContext design, string source, bool knowsContext = true) =>
        new(design) { FileContent = source ?? string.Empty, KnowsContext = knowsContext };

    /// <summary>
    /// Parses the VHDL file content to identify and create Entity and Architecture objects.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Processing Steps:</b>
    /// <list type="number">
    /// <item><description>Split file content into lines and normalize whitespace</description></item>
    /// <item><description>Iterate through lines using state machine (it variable)</description></item>
    /// <item><description>When "entity" keyword found, switch to entity collection mode (it=1)</description></item>
    /// <item><description>When "architecture" keyword found, extract entity name and switch to architecture mode (it=2)</description></item>
    /// <item><description>Collect lines until appropriate "end" keyword is found</description></item>
    /// <item><description>Create Entity or Architecture objects from collected lines</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>Entity/Architecture Association:</b>
    /// The architecture declaration specifies which entity it belongs to using the syntax:
    /// <c>architecture ArchName of EntityName is</c>. The parser extracts the entity name
    /// (at index 3 after splitting by space) and looks it up in the Entities list.
    /// </para>
    /// </remarks>
    /// <exception cref="Exception">
    /// Thrown with message "Entity not found" if an architecture references an entity
    /// that was not previously parsed from the file.
    /// </exception>
    public void ParseFile() => ParseFile(CancellationToken.None);

    /// <summary>
    /// F-G-08 pass 4 (2026-07-17): cancellable overload. Threads the token
    /// through both <c>entity.Syntetize</c> and <c>arch.Syntetize</c> calls
    /// so the wall-timeout hook set by <c>KMILA_SIM_WALL_TIMEOUT_MS</c> in
    /// <c>HeadlessSimulator</c> can actually break a stuck synthesis descent
    /// instead of waiting for the outer HTTP client to disconnect.
    /// </summary>
    public void ParseFile(CancellationToken cancellationToken)
    {
        // Run the source-level lint pass FIRST so its warning diagnostics are
        // populated even when the structural parse below throws (missing
        // `end`, unresolved entity reference, etc). Without this, any fatal
        // parse error blanked the Diagnostics list and students saw no
        // Monaco squiggles at all on broken files.
        var source = new Lint.LintSource(FileContent ?? string.Empty);
        Diagnostics.AddRange(Lint.VhdlLinter.Run(source));

        // Normalize content but keep original 0-based line indices — the
        // tokenizer's error formatter renders them as 1-based "Line N", so
        // we pass the index (i) not the human number (i+1). The lines come
        // without their line comment (string-aware), so a trailing comment on
        // a structural line (`end architecture X;  -- note`) can't hide the
        // ';' the scanner keys on.
        var codeLines = source.Code;
        // Where each line starts in the code text, for the context clause before a unit (v3.2.7 C8).
        string code = string.Join('\n', codeLines);
        var lineStarts = new int[codeLines.Count + 1];
        for (int i = 0; i < codeLines.Count; i++) lineStarts[i + 1] = lineStarts[i] + codeLines[i].Length + 1;
        // What a unit that starts at `start` and has the lines `unit` sees: its context clause and the use clauses in it,
        // after `outer` (its entity's, for an architecture); an elaborated text also sees its inlined units' clauses.
        // (`start` is an offset in the code text.)
        Visibility UnitVisibility(Visibility? outer, int start, List<(int line, string text)> unit)
        {
            var seen = (outer ?? (KnowsContext ? Visibility.OfContext(null) : Visibility.Unknown))
                .Then(Visibility.ContextBefore(code, start))
                .Then(string.Join('\n', unit.Select(l => l.text)));
            if (!KnowsContext) seen = seen.Then(Visibility.Unknown);
            return Design.Packages.InlinedUses is { } inlined ? seen.Then(inlined) : seen;
        }
        int unitStart = 0;
        var content = new List<(int lineNo, int column, string text)>(codeLines.Count);
        for (int i = 0; i < codeLines.Count; i++)
        {
            foreach (var (column, text) in UnitPieces(codeLines[i]))
                content.Add((i, column, text));
        }

        List<(int line, string text)> rawEntity = new();
        int it = 0;  // State: 0=default, 1=in entity, 2=in architecture
        var configurations = new ConfigurationLineSkipper();
        string currentArchName = string.Empty;
        string currentEntityArchName = string.Empty;
        // Where the current architecture names its entity: an unknown entity is reported there, as GHDL does.
        (int Line, int Column) entityNameAt = (0, 1);
        // Track nested function/procedure depth so `end <name>;` lines for
        // local helpers don't get mis-detected as the architecture's end.
        int funcProcDepth = 0;

        foreach (var entry in content)
        {
            var item = entry.text;
            string comparer = item.ToLowerInvariant();

            // A configuration declaration (G20) is a design unit of its own: the
            // elaborator applies it; the structural scan skips it.
            if (it == 0 && configurations.Consume(comparer)) continue;

            // Detect start of entity block
            if (comparer.StartsWith("entity", StringComparison.Ordinal))
            {
                if (it == 0) unitStart = lineStarts[entry.lineNo] + entry.column;
                it = 1;
            }
            // Detect start of architecture block and extract associated entity name
            else if (comparer.StartsWith("architecture", StringComparison.Ordinal))
            {
                // Format: "architecture ArchName of EntityName is"
                // Index:       0           1      2      3       4
                var archParts = item.Split(' ');
                currentArchName = archParts.Length > 1 ? archParts[1] : string.Empty;
                currentEntityArchName = archParts.Length > 3 ? archParts[3] : string.Empty;
                entityNameAt = (entry.lineNo, entry.column + Math.Max(1, item.IndexOf(" of ", StringComparison.OrdinalIgnoreCase) + 5));
                if (it == 0) unitStart = lineStarts[entry.lineNo] + entry.column;
                it = 2;
                funcProcDepth = 0;
            }

            // State 1: Collecting entity lines
            if (it == 1)
            {
                // Check for entity end: "end EntityName;" or "end entity;"
                // Exclude "end if;", "end when;", "end process;"
                // One-line entity (`entity X is port (...); end entity X;`): the
                // whole declaration, including its closing `end`, is on the same
                // line that opened it. An entity declarative region has no nested
                // `end`, so a standalone `end` word on an `entity …;` line always
                // closes it — fix the scanner rather than demand a line layout.
                // Also the `end [entity] [X];` that closes the last clause's line (`y : out bit); end ci;`).
                bool inlineEntityEnd = comparer.EndsWith(";", StringComparison.Ordinal) && !_excludedEnds.Any(e => comparer.EndsWith(e, StringComparison.Ordinal))
                    && (comparer.StartsWith("entity", StringComparison.Ordinal) && System.Text.RegularExpressions.Regex.IsMatch(comparer, @"\bend\b")
                        || System.Text.RegularExpressions.Regex.IsMatch(comparer, @"[;)]\s*end(?:\s+entity)?(?:\s+\w+)?\s*;$"));
                if (((comparer.StartsWith("end ", StringComparison.Ordinal) || comparer == "end;") && comparer.EndsWith(";", StringComparison.Ordinal) && !_excludedEnds.Any(e => comparer.EndsWith(e, StringComparison.Ordinal)))
                    || inlineEntityEnd)
                {
                    rawEntity.Add((entry.lineNo, item.Trim()));
                    var entity = new Entity(Design) { Visibility = UnitVisibility(null, unitStart, rawEntity) };
                    // F-G-08 pass 4: use the tuple-list + ct overload so wall-timeout can break out.
                    entity.Syntetize(rawEntity, cancellationToken);
                    Entities.Add(entity);
                    rawEntity = new();
                    it = 0;
                }
                else
                {
                    rawEntity.Add((entry.lineNo, item));
                }
            }
            // State 2: Collecting architecture lines
            else if (it == 2)
            {
                rawEntity.Add((entry.lineNo, item));

                // One-line architecture: `architecture X of Y is begin … end
                // [architecture] [X];` — opened and closed on the same line, so
                // the `end`-keyed detection below (which needs a line STARTING
                // with 'end') never fires. The declaration is self-contained, so
                // synthesize it now. (Fix Kmila, don't require a line layout.)
                if (comparer.StartsWith("architecture", StringComparison.Ordinal) && comparer.EndsWith(";", StringComparison.Ordinal)
                    && System.Text.RegularExpressions.Regex.IsMatch(comparer, @"\bbegin\b")
                    && System.Text.RegularExpressions.Regex.IsMatch(comparer, @"\bend\b"))
                {
                    Entity oneLineEntity = Entities.FirstOrDefault(p => p.Name.Equals(currentEntityArchName, StringComparison.OrdinalIgnoreCase)) ?? default!;
                    if (oneLineEntity == null) throw EntityNotFound(currentEntityArchName, entityNameAt.Line, entityNameAt.Column);
                    Architecture oneLineArch = new(Design, oneLineEntity.Ports, oneLineEntity.Generics)
                        { EntityDeclarations = oneLineEntity.Declarations, Visibility = UnitVisibility(oneLineEntity.Visibility, unitStart, rawEntity) };
                    oneLineArch.Syntetize(rawEntity, cancellationToken);
                    oneLineEntity.SetArchitecture(oneLineArch);
                    rawEntity = new();
                    it = 0;
                    continue;
                }

                // Track function/procedure nesting so `end Adder;` inside the
                // arch declarative region doesn't end the whole architecture.
                if (global::Parser.Models.VhdlText.OpensSubprogramBody(comparer))
                {
                    funcProcDepth++;
                    continue;
                }

                if ((comparer.StartsWith("end ", StringComparison.Ordinal) || comparer == "end;") && comparer.EndsWith(";", StringComparison.Ordinal))
                {
                    var parts = comparer.Split(' ');
                    string endName = parts.Length >= 2 ? parts[1].TrimEnd(';') : string.Empty;

                    // Inside a function/procedure: `end function;` or `end <fn_name>;`
                    // closes one nesting level. Don't treat as arch end yet.
                    if (funcProcDepth > 0)
                    {
                        if (endName == "function" || endName == "procedure" || !_excludedEnds.Contains(endName))
                        {
                            funcProcDepth--;
                        }
                        continue;
                    }

                    // A nested construct end (end if/process/generate/block/...).
                    // These always carry their keyword, so they're never the arch end.
                    if (_excludedEnds.Contains(endName))
                        continue;

                    bool shouldClose;
                    if (endName == "architecture")
                    {
                        // Explicit `end architecture [<label>];` — the keyword makes
                        // this unambiguously the architecture end. GHDL rejects a label that
                        // is not the architecture's; Kmila closes it anyway (rule 26).
                        string endLabel = parts.Length >= 3 ? parts[2].TrimEnd(';') : string.Empty;
                        bool labelOk =
                            string.IsNullOrEmpty(endLabel) ||
                            endLabel == currentArchName.ToLowerInvariant() ||
                            endLabel == currentEntityArchName.ToLowerInvariant();
                        if (!labelOk)
                            Design.Diagnostics.AddConformance("GHDL-END-LABEL", endLabel,
                                $"misspelling, \"{currentArchName}\" expected",
                                $"ignores the label and closes architecture \"{currentArchName}\"", entry.lineNo + 1);
                        shouldClose = true;
                    }
                    else
                    {
                        // Bare `end;` or `end <name>;`. Close only when it matches the
                        // arch/entity name (or is bare). A non-matching bare name may
                        // be an untracked function/procedure end (`function`/`procedure`
                        // aren't in _excludedEnds — they use funcProcDepth), so don't
                        // throw here: fall through and keep collecting as before.
                        shouldClose =
                            string.IsNullOrEmpty(endName) ||
                            endName == currentArchName.ToLowerInvariant() ||
                            endName == currentEntityArchName.ToLowerInvariant();
                    }

                    if (shouldClose)
                    {
                        Entity entity = Entities.FirstOrDefault(p => p.Name.Equals(currentEntityArchName, StringComparison.OrdinalIgnoreCase)) ?? default!;
                        if (entity == null) throw EntityNotFound(currentEntityArchName, entityNameAt.Line, entityNameAt.Column);

                        Architecture arch = new(Design, entity.Ports, entity.Generics)
                            { EntityDeclarations = entity.Declarations, Visibility = UnitVisibility(entity.Visibility, unitStart, rawEntity) };
                        // F-G-08 pass 4: use the tuple-list + ct overload so wall-timeout can break out.
                        arch.Syntetize(rawEntity, cancellationToken);
                        entity.SetArchitecture(arch);
                        rawEntity = new();
                        it = 0;
                    }
                }
            }
        }
    }

    /// <summary>
    /// <paramref name="line"/> without its outer blanks, cut where a design unit or a context clause follows another statement
    /// (<c>use ieee.std_logic_1164.all; entity x is</c>, M22): the scan looks for units at the start of a piece. Each piece comes with its
    /// 0-based column; a blank line has none.
    /// </summary>
    private static IEnumerable<(int Column, string Text)> UnitPieces(string line)
    {
        int start = 0;
        if (UnitAfterStatementRe.IsMatch(line))
            foreach (System.Text.RegularExpressions.Match cut in UnitAfterStatementRe.Matches(global::Parser.Models.VhdlText.MaskStringLiterals(line)))
            {
                if (Piece(start, cut.Index) is { } piece) yield return piece;
                start = cut.Index;
            }
        if (Piece(start, line.Length) is { } last) yield return last;

        (int, string)? Piece(int from, int to)
        {
            string text = line[from..to], trimmed = text.Trim();
            return trimmed.Length == 0 ? null : (from + text.IndexOf(trimmed, StringComparison.Ordinal), trimmed);
        }
    }

    private static readonly System.Text.RegularExpressions.Regex UnitAfterStatementRe = new(
        @"(?<=;)\s*\b(?:library|use|context|package|configuration|entity\s+\w+\s+is|architecture\s+\w+\s+of)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// An architecture whose entity is neither in this text nor among the
    /// entities seeded from the project's other files (G21); GHDL reports the
    /// unit at the architecture.
    /// </summary>
    private static global::Parser.Models.ParserException EntityNotFound(string entityName, int lineIndex, int column) =>
        new($"entity \"{entityName}\" not found", lineIndex + 1, column);
}
