using System.Text;
using System.Text.RegularExpressions;
using CodeCarver.Core.Util;
using CodeCarver.Core.Graph;
using CodeCarver.Core.Preprocess;
using TreeSitter;
using TsNode = TreeSitter.Node;

namespace CodeCarver.Frontend;

/// <summary>
/// Shared tree-sitter extraction for the C-family languages. Subclasses supply only the grammar and
/// the definition/call queries; everything else — file/#include structure, DefinedIn edges, direct
/// calls, conservative address-taken edges, macro expansion, name-based resolution — lives here.
///
/// A note on soundness by name resolution: call targets are resolved by unqualified name across the
/// whole input. That over-approximates (a call to <c>area()</c> keeps every <c>area</c> definition),
/// which is exactly what makes C++ virtual dispatch sound without building the class hierarchy —
/// calling a method keeps all its overrides. Over-keeping is the safe side of "must build".
/// </summary>
public abstract class TreeSitterFrontEnd : ICarveFrontEnd
{
    private const string IdentQuery = "(identifier) @id";
    // Scope nodes for ScopeIndex (the C++ grammar adds for_range_loop).
    private const string ScopeQueryC = "(compound_statement) @block (for_statement) @for (function_definition) @fn (storage_class_specifier) @storage (parameter_list) @params ";
    // Names a function declares for itself — parameters and locals (P3). An identifier inside the body that
    // refers to one of these is not a reference to a same-named function elsewhere.
    private const string LocalQuery = """
        (declaration declarator: (identifier) @local)
        (init_declarator declarator: (identifier) @local)
        (pointer_declarator declarator: (identifier) @local)
        (array_declarator declarator: (identifier) @local)
        (parameter_declaration declarator: (identifier) @local)
        """;

    /// <summary><c>#include "x"</c> or <c>#include &lt;x&gt;</c>, scanned from text (line-oriented) so it
    /// catches includes tree-sitter misses — e.g. inside an array initializer (the data-fragment case).</summary>
    private static readonly Regex IncludeLine = new(
        """^\s*#\s*include\s+(?:"([^"]+)"|<([^>]+)>)""", RegexOptions.Compiled);
    /// <summary><c>void h(void) __attribute__((weak, alias("target")))</c> — a GCC symbol alias (also weakref, ifunc). The
    /// aliasing name IS the target function, so without an edge to the target, dropping the target breaks
    /// the link. Ubiquitous in embedded startup, where every unused handler aliases a Default_Handler.</summary>
    private static readonly Regex AliasAttr = new(
        CodeCarver.Core.Frontend.Attributes.AliasAfterPattern,
        RegexOptions.Compiled);
    // The other ways C text makes one name an alias of another (pass 2b):
    //   __attribute__((alias("impl"))) void hook(void);     #pragma weak hook = impl     __asm__(".set hook, impl")
    private static readonly Regex AliasAttrBefore = new(
        CodeCarver.Core.Frontend.Attributes.AliasBeforePattern,
        RegexOptions.Compiled);
    private static readonly Regex PragmaWeakAlias = new(
        @"(?:^[ \t]*#[ \t]*pragma[ \t]+weak|\b_Pragma\s*\(\s*""\s*weak)[ \t]+(?<name>[A-Za-z_]\w*)[ \t]*=[ \t]*(?<target>[A-Za-z_]\w*)",
        RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex AsmSetAlias = new(
        @"\.(?:set|equ|equiv)\s+(?<name>[A-Za-z_]\w*)\s*,\s*(?<target>[A-Za-z_]\w*)", RegexOptions.Compiled);
    // Body (after the macro's "(") of an alias macro: `f) __attribute__((weak, alias(#f)))`.
    private static readonly Regex AliasMacroBody = new(@"^\s*(\w+)\s*\)[^\n]*\balias\s*\(\s*#\s*\1\b", RegexOptions.Compiled);
    private Regex? _aliasMacroUse;
    // Identity wrappers `#define EXPORT(n) n` / `(n)`, as used on a definition's name: `int EXPORT(f)(void) {`.
    private static readonly Regex IdentityBody = new(@"^\s*(\w+)\s*\)\s*\(?\s*\1\s*\)?\s*$", RegexOptions.Compiled);
    private NameScan? _wrapperUse;
    // After a wrapper's name and '(': the wrapped name, its ')', and the '(' of the parameters that follow.
    private static readonly Regex WrapperTail = new(@"\G\s*(?<name>[A-Za-z_]\w*)\s*\)(?=\s*\()", RegexOptions.Compiled);

    // Keep-attributes: symbols the runtime/linker keep regardless of any call — implicit roots a
    // from-main closure would silently drop (a self-registering `constructor`, an initcall-section entry).
    private static readonly Regex KeepKeyword = new(
        // An interrupt handler the compiler places in the vector table (msp430 `interrupt(V)`, AVR `signal`; review T1).
        @"\b(?:constructor|destructor|used|retain|interrupt|interrupt_handler|isr|signal)\b|section\s*\(\s*""\.(?:init_array|preinit_array|fini_array)"
        // A section named like a C identifier: the linker defines __start_/__stop_ for it, so code can walk every entry
        // without naming one (a registration table).
        + @"|section\s*\(\s*""[A-Za-z_]\w*""\s*\)",
        RegexOptions.Compiled);
    // A macro placing what it defines in such a section: a file using it registers something nobody names.
    private static readonly Regex IdentifierSection = new(@"section(?:__)?\s*\(\s*""[A-Za-z_]\w*""\s*\)", RegexOptions.Compiled);
    private HashSet<string> _registerMacros = new(StringComparer.Ordinal);
    private static readonly Regex CommentOrSpace = new(@"/\*.*?\*/|//.*|\s+", RegexOptions.Compiled | RegexOptions.Singleline);
    // Object-like macros defined as `extern` in one place and as nothing in another (the EXTERN-header idiom).
    private readonly HashSet<string> _condExternMacros = new(StringComparer.Ordinal);
    // Function-like macros whose bodies call nothing.
    private readonly HashSet<string> _callFreeMacros = new(StringComparer.Ordinal);
    private static readonly Regex CallInBody = new(@"[A-Za-z_]\w*\s*\(", RegexOptions.Compiled);
    // Variables a header defines (not just declares): defined in each translation unit that includes it.
    private readonly List<(NodeId Id, string Header, bool CondExtern)> _headerData = new();
    // C++ namespace-scope objects whose initialization may run code at start-up (review X1): the class whose
    // constructor would run, or "" when the initializer itself calls something.
    private readonly List<(NodeId Id, string Class)> _startupObjects = new();
    private readonly List<(NodeId Id, string Class)> _companions = new();
    private readonly List<(NodeId Id, string Class)> _methods = new();
    private readonly HashSet<string> _virtualNames = new(StringComparer.Ordinal);

    /// <summary>
    /// C++ operators, conversions and destructors with the class whose objects run them (review X2): <c>a + b</c>,
    /// <c>if (m)</c>, the end of a scope call no name. The CLI's constructor gate keeps each one when its class is
    /// instantiated in emitted code, as it does the class's constructors. A free operator is listed under each of its
    /// parameters' classes.
    /// </summary>
    public IReadOnlyList<(NodeId Id, string Class)> ClassCompanions => _companions;
    // Per object-like macro defined EMPTY, the names the #if conditions around that definition test; and, for the
    // EXTERN-style macros, all of them: the flags a unit #defines (or gets by -D) to turn EXTERN off.
    private readonly Dictionary<string, HashSet<string>> _emptyDefineConditions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _condExternFlags = new(StringComparer.Ordinal);
    // Translation units that #define one of those flags themselves, or get it from their compile command.
    private readonly HashSet<string> _definesExternFlag = new(StringComparer.Ordinal);
    private static readonly Regex ConditionalLine = new(@"^\s*#\s*(if|ifdef|ifndef|elif|elifdef|elifndef|else|endif)\b(.*)$", RegexOptions.Compiled);
    private static readonly Regex EmptyDefineLine = new(@"^\s*#\s*define\s+([A-Za-z_]\w*)\s*(?:/[*/].*)?$", RegexOptions.Compiled);
    private static readonly Regex DefineName = new(@"^\s*#\s*define\s+([A-Za-z_]\w*)", RegexOptions.Compiled);

    /// <summary>For each macro this text #defines as nothing, the identifiers of the #if conditions enclosing it
    /// (<c>#ifdef DEFINE_GLOBALS / #define EXTERN</c>: DEFINE_GLOBALS).</summary>
    private static List<(string Name, List<string> Flags)> EmptyDefineConditions(string text)
    {
        var found = new List<(string, List<string>)>();
        var stack = new List<List<string>>();
        foreach (var line in text.Split('\n'))
        {
            if (line.IndexOf('#') < 0) continue;
            if (ConditionalLine.Match(line) is { Success: true } c)
            {
                var ids = Identifier.Matches(c.Groups[2].Value).Select(m => m.Value).Where(v => v != "defined").ToList();
                switch (c.Groups[1].Value)
                {
                    case "if" or "ifdef" or "ifndef": stack.Add(ids); break;
                    case "elif" or "elifdef" or "elifndef" when stack.Count > 0: stack[^1].AddRange(ids); break;
                    case "endif" when stack.Count > 0: stack.RemoveAt(stack.Count - 1); break;
                }
                continue;
            }
            if (stack.Count == 0 || EmptyDefineLine.Match(line) is not { Success: true } d) continue;
            found.Add((d.Groups[1].Value, stack.SelectMany(frame => frame).ToList()));
        }
        return found;
    }

    private static readonly Regex AsmLabelDecl = new(
        @"\b(?<name>[A-Za-z_]\w*)\s*\([^(){};]*\)\s*(?:__asm__|__asm|asm)\s*\(\s*""(?<sym>[A-Za-z_.$][\w.$]*)""\s*\)", RegexOptions.Compiled);
    // `#pragma redefine_extname old new`: from the first declaration of old on, its symbol is new (an asm label by pragma).
    private static readonly Regex RedefineExtname = new(
        @"^[ \t]*#[ \t]*pragma[ \t]+redefine_extname[ \t]+(?<name>[A-Za-z_]\w*)[ \t]+(?<sym>[A-Za-z_.$][\w.$]*)", RegexOptions.Compiled | RegexOptions.Multiline);
    // Header functions that are C99 inline definitions (see C99Inline): the translation unit declaring one extern emits it.
    private readonly HashSet<string> _c99InlineFns = new(StringComparer.Ordinal);
    /// <summary>Header functions that are C99 inline definitions (no symbol of their own; verify reads this).</summary>
    public IReadOnlySet<string> C99InlineFunctions => _c99InlineFns;

    /// <summary>The build's command-line macros that rename what a file defines (see <see cref="CommandLineMacros"/>).</summary>
    public IReadOnlyDictionary<string, List<(List<string>? Params, string Body)>>? CommandLineMacros { get; set; }

    /// <summary>Every object-like value the build's -D flags give a name (<c>-DHDR=\"x.h\"</c>), for computed includes.</summary>
    public IReadOnlyDictionary<string, List<string>>? CommandLineValues { get; set; }

    /// <summary>The files a computed #include that names no header may be: the ones the traced build opened (tree-relative),
    /// or null for every file.</summary>
    public IReadOnlySet<string>? UnresolvedIncludeCandidates { get; set; }

    private readonly System.Collections.Concurrent.ConcurrentBag<string> _unresolvedIncludes = new();
    /// <summary>Files with a computed #include whose operand expands to no header name with what the carve knows: each is
    /// taken to include every candidate (<see cref="UnresolvedIncludeCandidates"/>).</summary>
    public IReadOnlyCollection<string> UnresolvedComputedIncludes => _unresolvedIncludes;
    private readonly System.Collections.Concurrent.ConcurrentBag<string> _unresolvedNowhere = new();
    /// <summary>Of <see cref="UnresolvedComputedIncludes"/>, those whose macro nothing the carve reads defines.</summary>
    public IReadOnlyCollection<string> UnresolvedComputedIncludesDefinedNowhere => _unresolvedNowhere;
    private static readonly Regex LeadingName = new(@"^[A-Za-z_]\w*", RegexOptions.Compiled);

    // `for (auto &x : range)`: a `:` (not `::`) inside the parentheses, with no `;`.
    private static readonly Regex RangeFor = new(@"\bfor\s*\((?:[^;()]|\([^;()]*\))*?(?<!:):(?!:)", RegexOptions.Compiled);
    // `auto [a, b] = p;`, `const auto &[k, v] : m`.
    private static readonly Regex StructuredBinding = new(@"\bauto\s*(?:&{1,2}\s*)?\[\s*[A-Za-z_]\w*\s*(?:,\s*[A-Za-z_]\w*\s*)*\]", RegexOptions.Compiled);
    private static readonly Regex AsmKeyword =new(@"\b(?:__asm__|__asm|asm)\b", RegexOptions.Compiled);
    private static readonly Regex Identifier = new(@"[A-Za-z_]\w*", RegexOptions.Compiled);

    // Function names used as DATA — global/array/struct initializers (vector tables, dispatch tables,
    // hooks structs, function-pointer registries). Structural on purpose (only initializer contexts) so
    // it never mistakes a prototype/extern declaration for a reference. For an @il list we scan its span
    // for identifiers, which also catches entries split across #if branches without an (illegal) nested
    // preproc query pattern.
    private const string InitRefQuery = """
        (initializer_list) @il
        (init_declarator value: (identifier) @ref)
        (init_declarator value: (call_expression) @il)
        (initializer_pair value: (identifier) @ref)
        (init_declarator value: [(pointer_expression) (cast_expression) (unary_expression) (binary_expression)
                                 (conditional_expression) (parenthesized_expression) (field_expression)
                                 (subscript_expression) (compound_literal_expression)] @il)
        """;
    // C++ only: `T obj(&handler);`, `= ns::fn`, `= new T(...)`.
    private const string InitRefQueryCpp = """
        (init_declarator value: [(argument_list) (qualified_identifier) (new_expression)] @il)
        """;

    // File-scope INITIALIZED ARRAY globals — lookup tables, S-boxes, string/dispatch tables. That is
    // where the size win lives, and restricting to arrays (not scalars) is a safety measure: it avoids
    // mistaking a scalar LOCAL of a mis-parsed function (e.g. `int exclusive = 0;` inside a function
    // whose macro-prefixed signature tree-sitter didn't recognise) for a prunable global. Only
    // initialized ones are captured; uninitialized/extern/tentative declarations are left untouched.
    // Control-flow / type keywords are never real definition names. In #ifdef-heavy code tree-sitter
    // can mis-parse `if (...)` / `while (...)` as a function_declarator named "if"/"while"; capturing
    // those creates phantom functions that steal call attribution and get wrongly pruned.
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "if", "else", "for", "while", "switch", "do", "return", "break", "continue", "goto", "case",
        "default", "sizeof", "typedef", "static", "const", "struct", "union", "enum", "void", "int",
        "char", "short", "long", "float", "double", "signed", "unsigned", "register", "volatile",
        "extern", "auto", "inline", "restrict", "_Static_assert", "static_assert",
    };

    // Every declarator of every declaration; GlobalName keeps the file-scope variable definitions among them.
    private const string GlobalQuery = """
        (declaration declarator: (_) @global)
        """;

    private readonly Language _lang;
    private readonly Query _defs;
    private readonly Query _calls;
    private readonly Query _idents;
    private readonly Query _initRefs;
    private readonly Query _globals;
    private readonly Query _locals;
    private readonly Query _scopes;
    // Functions with internal linkage (`static` at file scope in a .c/.cpp): only their own translation unit
    // can call them (P2). Filled while parsing, consulted when uses are resolved.
    private readonly HashSet<NodeId> _fileLocal = new();
    // A C file's static that no #if surrounds: every use of its name in that file is this one (C gives one
    // meaning per name in a translation unit), so the file's uses don't reach another file's global of the name.
    private readonly HashSet<NodeId> _shadowing = new();
    // One parser per thread of the parse loop: a native TSParser is cheap to re-use but not free to create/destroy,
    // and one is never used by two threads at once. The budgeted (large-file) path still uses its OWN parser on its
    // own thread. Lazily created; disposed with the front-end.
    private readonly ThreadLocal<Parser> _inlineParser;

    private readonly List<string> _warnings = new();
    // Files kept whole without extraction (fragment, parse timeout, symbol budget, extraction failure).
    private readonly HashSet<string> _unparsed = new(StringComparer.Ordinal);

    private int _recoveredByScan;
    /// <summary>Function definitions a parse with errors missed and the token-scanner backstop defined (pass 1d).</summary>
    public int DefinitionsRecoveredByScan => _recoveredByScan;
    // CODECARVER_TIMING: where the per-file parse time goes (Stopwatch ticks), and how many files parsed with errors.
    private long _tPrep, _tParse, _tScan, _tRead; private int _errorFiles;
    private int _filesSplit, _splitPieces;
    // The merge, one file at a time on the calling thread, and its waits for the next file in path order: when the parse
    // threads are idle, which of the two holds them up.
    private long _tMerge, _tWaitHead;
    // Each pass of ProcessFile after the parse (see PassNames): a big file's time was nearly all outside the parse.
    private readonly long[] _tPass = new long[PassNames.Length];
    private static readonly string[] PassNames =
    {
        "symbolBudget", "scopes", "definitions", "splitHeads", "errorScan", "definerMacros", "globals", "globalsBackstop",
        "includes", "templates", "aliases", "asmNames", "calls", "pasteUses", "bodyRefs", "fileScopeRefs", "normalize", "keepScans",
    };
    private readonly SortedDictionary<string, long> _timing = new(StringComparer.Ordinal);

    /// <summary>Where the last graph build's time went, in ms, plus the slow-file counts: numbers only, for summary.txt.</summary>
    public IReadOnlyDictionary<string, long> Timing => _timing;

    /// <summary>Files the front-end read but kept whole without extracting definitions or uses.</summary>
    public IReadOnlyCollection<string> UnparsedFiles => _unparsed;

    /// <summary>
    /// A file kept whole without extraction is still emitted whole, so whatever it uses must stay: every distinct
    /// identifier in it becomes a reference from its file node (resolved by name like any use; most match nothing).
    /// Before, such a file contributed no uses at all, and a function only it called was dropped while it was
    /// written — a carve that does not link.
    /// </summary>
    private static void KeptWholeRefs(FileWork w, string path, string text, NodeId fileNode, UseList pendingRefs, bool callShapedOnly = false)
    {
        w.Unparsed = true;
        IdentifierRefs(text, fileNode, pendingRefs, callShapedOnly);
    }

    private static readonly Regex CallShaped = new(@"\b([A-Za-z_]\w*)\s*\(", RegexOptions.Compiled);

    /// <summary>The "every name in this file is a use" rule shared by reference-only includes and files kept whole
    /// without extraction. <paramref name="callShapedOnly"/> limits it to names followed by '(' — calls and
    /// function-like macro uses — for a file over the symbol budget, whose hundreds of thousands of field and
    /// register names would otherwise flood the graph and keep every same-named function in the tree.</summary>
    private static void IdentifierRefs(string text, NodeId fileNode, UseList pendingRefs, bool callShapedOnly)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in callShapedOnly ? CallShaped.Matches(text) : Identifier.Matches(text))
        {
            var name = callShapedOnly ? m.Groups[1].Value : m.Value;
            if (seen.Add(name) && !Keywords.Contains(name)) pendingRefs.Add((fileNode, name));
        }
    }
    /// <inheritdoc/>
    public IReadOnlyList<string> Warnings => _warnings;

    private readonly List<string> _forceKeepFiles = new();
    private readonly HashSet<string> _forceKeepSet = new(StringComparer.Ordinal);
    private void ForceKeep(string path) { if (_forceKeepSet.Add(path)) _forceKeepFiles.Add(path); }
    private Func<string, string>? _read;
    // Headers with a definition whose name a macro computes (a template header: see TemplateInstances).
    private readonly HashSet<string> _macroNamedHeaders = new(StringComparer.Ordinal);
    /// <summary>Header text as TemplateInstances reads it (whole for a template header, directive lines otherwise), by path.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _includeDirectives = new(StringComparer.Ordinal);
    /// <summary>Files whose extraction threw and were skipped (kept whole rather than crashing the run) —
    /// the CLI roots these so their code is emitted intact, since we couldn't analyse them.</summary>
    public IReadOnlyList<string> ForceKeepFiles => _forceKeepFiles;

    private IReadOnlyList<(NodeId From, string Name)> _callSites = Array.Empty<(NodeId, string)>();
    /// <summary>Every call site found in the last build as (enclosing node, callee name), INCLUDING calls
    /// that didn't resolve to a defined function. The post-carve soundness gate uses these to check that
    /// no kept function calls an in-scope function that was carved out (which wouldn't link).</summary>
    public IReadOnlyList<(NodeId From, string Name)> CallSites => _callSites;

    /// <summary>Per-file parse budget (ms). A file whose parse exceeds it is kept whole (see
    /// <see cref="LooksLikeIncludeFragment"/>) — a backstop against tree-sitter's super-linear error
    /// recovery on invalid #include fragments stalling a whole run. Only applied to files big enough to
    /// plausibly stall (below that they parse near-instantly even when invalid). 0 disables the budget.</summary>
    public int ParseBudgetMs { get; set; } = 20_000;

    /// <summary>How many files are read and processed at once (one per core by default; CODECARVER_PARSE_THREADS
    /// overrides it, 1 for one at a time). The graph is the same whatever the number.</summary>
    public int ParseThreads { get; set; } =
        int.TryParse(Environment.GetEnvironmentVariable("CODECARVER_PARSE_THREADS"), out var t) && t > 0 ? t : Environment.ProcessorCount;
    // Text read ahead of the parses, at most, in chars (2 bytes each): enough to keep many reads in flight on a share.
    private const long ParseReadAheadChars = 32L << 20;
    // Parsed files held ahead of the merge, at most: a slow file holds up only the merge, and the other threads go on
    // parsing the files after it (handing out a file only once the oldest was done left them idle behind it). Past the
    // next one, only while what is held parsed from under ParseAheadBytes of text.
    private const int ParseAheadFiles = 8;
    private const long ParseAheadBytes = 16L << 20;
    // Files parsed first, biggest first, on threads of their own (as many as the parse has; the parse memory budget
    // still holds how many big ones run at once): those of at least EarlyMinChars, up to EarlyMaxChars
    // in all (each one's FileWork is held until the merge reaches it).
    private const int EarlyMinChars = 256 * 1024;
    private const long EarlyMaxChars = 64L << 20;
    private const int BudgetMinBytes = 256 * 1024;
    // A file of at least SplitMinChars ([advanced] splitParseChars; by default none) is parsed in pieces of about
    // SplitPieceChars, cut between top-level definitions (see SplitLines), at once on threads of their own: at work one
    // file was a parse of over a minute. On by default in 1.0.383-384, where work's build-graph took twice as long.
    // At most SplitMaxPieces pieces.
    public int SplitMinChars { get; set; } = int.MaxValue;
    internal int SplitPieceChars { get; set; } = 512 * 1024;
    private const int SplitMaxPieces = 16;
    // Threads a split file's pieces may take besides the one parsing the file: one fewer than the parse has.
    private SemaphoreSlim? _pieceSlots;

    /// <summary>Per-file SYMBOL budget: the max number of definitions (functions + macros + types +
    /// globals) a single file may mint into the graph. A file that would exceed it is kept WHOLE instead
    /// of exploded into nodes/edges. This is the shape-AGNOSTIC backstop behind the content-specific
    /// dense-header skip and the byte cap: whatever the generated shape — a register header of tens of
    /// thousands of <c>#define</c>s that slipped the density ratio, a giant enum/inline-fn/X-macro table —
    /// a file that mints this many symbols blows the graph's node/edge memory (the real eval-#14 ~20 GB
    /// cause was one node per <c>#define</c>). Keeping it whole is always sound: nothing it defines is
    /// dropped (a TU is force-rooted; a header rides #include-closure). Checked from the PARSED tree
    /// BEFORE any node is minted, so the blow-up allocation never happens. 0 disables the budget.</summary>
    public int PerFileSymbolBudget { get; set; } = 50_000;

    /// <summary>Where progress notes (slow/big file) go. The CLI points it at its error writer; nothing
    /// writes to the process console directly, so in-process callers and tests capture it (review RB12).</summary>
    public TextWriter Log { get; set; } = TextWriter.Null;

    private readonly List<(string Path, int Symbols)> _symbolBudgetKeptWhole = new();
    /// <summary>Files kept whole because their definition count exceeded <see cref="PerFileSymbolBudget"/>
    /// — surfaced so the CLI can report/diag them, distinct from parse-failure <see cref="ForceKeepFiles"/>.</summary>
    public IReadOnlyList<(string Path, int Symbols)> SymbolBudgetKeptWhole => _symbolBudgetKeptWhole;

    // Scope-opening macros (`FMT_BEGIN_NAMESPACE`, `PUGI_IMPL_NS_BEGIN` → `namespace fmt {` …). tree-sitter
    // can't see through them, so a file that opens its scope with one mis-parses entirely and NO function
    // is captured — the C++ library carve can't even find its roots. We expand ONLY these (not value
    // macros) and ONLY for parsing, on a single line so every node's LINE number still maps to the
    // original text the emitter prunes. Built once across all inputs (the #define is often in a header).
    private Dictionary<string, string> _scopeMacros = new(StringComparer.Ordinal);
    private NameScan? _scopeRegex;

    // A macro body that is PURELY function specifier(s) — a LEADING slot (`inline`/`static` before the
    // return type, e.g. pugixml's PUGI_IMPL_FN -> inline) or a TRAILING slot (`) <here> {`, e.g.
    // PUGIXML_NOEXCEPT_IF_NOT_COMPACT -> noexcept). tree-sitter can't tell an UNDEFINED-looking macro
    // token from a return type, so `PUGI_IMPL_FN xml_parse_result xml_document::load_file(...)` (macro +
    // NON-primitive return + qualified name) mis-parses and the function isn't captured — while a
    // void-returning one parses because `void` is a keyword. Blanking a specifier can never make a
    // definition un-parseable; it only drops the specifier from the PARSE copy (emit is untouched).
    private static readonly Regex SpecifierMacroBody = new(
        @"^(?:\s*(?:inline|__inline|__forceinline|static|constexpr|consteval|constinit|explicit|virtual|friend|extern|noexcept(?:\s*\([^()]*\))?|throw\s*\(\s*\)|const|volatile|override|final|mutable))+$",
        RegexOptions.Compiled);
    // Object-like macros that expand to a specifier or to nothing — blanked (length-preserving) for
    // PARSING only. tree-sitter can't see through them, so `foo() PUGIXML_NOEXCEPT_IF_NOT_COMPACT {`
    // mis-parses and the function (plus several after it, via error recovery) is never captured and so
    // can't be rooted — the pugixml load_file/load_string gap. Emitted output is untouched.
    private NameScan? _blankRegex;
    // The C grammar parses every file as C; the C++ grammar also reads .c files in a mixed tree. Implicit-int
    // recovery (ImplicitInt) applies to C only — C++ has no implicit int.
    private readonly bool _cGrammar;
    // FUNCTION-LIKE macro names (`#define NAME(...)`). A real function can't share a name with one (the
    // preprocessor would mangle its definition), so a "function" whose name is here is a misparse — a
    // macro invocation like fmt's `FMT_CATCH(...) {}` parsed as a definition. OBJECT-like rename macros
    // (`#define adler32 z_adler32`, zlib's Z_PREFIX) CAN coincide with a real function name, so those must
    // NOT reject the definition — doing so dropped adler32 and broke the link (caught by the map oracle).
    private HashSet<string> _funcLikeMacroNames = new(StringComparer.Ordinal);
    // Names the source writes for a symbol, by symbol: object-like rename macros (`#define summon_fn real_summon`:
    // real_summon <- summon_fn), asm labels and `#pragma redefine_extname` (surface_name <- hidden_name).
    private readonly Dictionary<string, HashSet<string>> _renamedFrom = new(StringComparer.Ordinal);
    // File-scope `words NAME(args);` statements: a registration when NAME is no function or macro (decided after the parse).
    private readonly List<(NodeId File, string Macro, List<string> Names)> _wordInvocations = new();
    // Every function-like #define's "params) body" by name, at most 8 per name.
    private Dictionary<string, (bool FnLike, List<string> Bodies)> _macroBodies = new(StringComparer.Ordinal);
    // Object-like macros the tree defines as a header name somewhere (`#define REG_HDR "kq_regs_a.h"`, often one per
    // #if/#elif branch), with every object-like body the tree gives them, for computed includes. Null: more bodies than
    // were kept (or ones from before the header body that were let go), so the name stays unresolved.
    private readonly Dictionary<string, List<string>?> _headerNameMacros = new(StringComparer.Ordinal);
    private const int HeaderNameMacroBodies = 32;
    private static readonly Regex HeaderNameBody = new(@"^(?:""[^""\r\n]+""|<[^<>\r\n]+>)$", RegexOptions.Compiled);
    // How many #define lines the pre-pass found (to size the graph before the parse).
    private long _defineSites;
    // Each non-empty file's length in chars, from the macro pre-pass: picks the files the parse starts first.
    private readonly Dictionary<string, int> _parseLengths = new(StringComparer.Ordinal);

    /// <summary>The definitions in the tree of function-like macro <paramref name="name"/>: parameters and body (comments
    /// blanked), or null when the tree does not define it so. For diagnostics (UseShape).</summary>
    public IReadOnlyList<(IReadOnlyList<string> Params, string Body)>? FunctionMacro(string name)
    {
        if (!_macroBodies.TryGetValue(name, out var b) || !b.FnLike) return null;
        var list = new List<(IReadOnlyList<string>, string)>();
        foreach (var raw in b.Bodies)
        {
            var flat = Regex.Replace(raw, @"\\\r?\n", " ");
            var close = flat.IndexOf(')');
            if (close < 0) continue;
            list.Add((flat[..close].Split(',').Select(p => p.Trim()).ToList(), SourceText.CodeOnly(flat[(close + 1)..]).Trim()));
        }
        return list;
    }
    // Whether some tree definition of a macro names its argument i (pass 3c): the same for every invocation, so it is
    // worked out once per (macro, argument) (review CPU C18).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string, int), bool> _argReferenced = new();
    private bool ArgReferenced(string macro, int i) => _argReferenced.GetOrAdd((macro, i), k =>
        (FunctionMacro(k.Item1) ?? Array.Empty<(IReadOnlyList<string> Params, string Body)>())
            .Any(d => FileScopeInvocations.UseOf(d.Body, FileScopeInvocations.ParamFor(d.Params, k.Item2)) == FileScopeInvocations.ParamUse.References));
    private static readonly Regex IdentifierOnly =new(@"^[A-Za-z_$][\w$]*$", RegexOptions.Compiled);
    // Spelled name -> the symbols it is renamed to (the inverse of _renamedFrom, chains followed).
    private readonly Dictionary<string, List<string>> _renamesTo = new(StringComparer.Ordinal);
    // `NAME(args)(params) {`: a head whose declarator is a function-like macro use (review B9).
    private static readonly Regex MacroDeclaratorHead = new(
        @"(?<![\w.>$])(?<m>[A-Za-z_]\w*)\s*\((?<a>[^()]*)\)\s*\((?:[^(){};]|\([^(){};]*\))*\)\s*\{", RegexOptions.Compiled);

    /// <summary>The names the source may write for linker symbol <paramref name="symbol"/>: through asm labels,
    /// <c>#pragma redefine_extname</c> and object-like rename
    /// macros (<c>#define summon_fn real_summon</c>: <c>real_summon</c> is written <c>summon_fn</c>), through chains of them.
    /// A run trace names symbols; the graph names what the source wrote.</summary>
    public IEnumerable<string> SourceNamesOf(string symbol)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { symbol };
        var work = new Queue<string>();
        work.Enqueue(symbol);
        while (work.Count > 0 && seen.Count < 64)
            if (_renamedFrom.TryGetValue(work.Dequeue(), out var from))
                foreach (var f in from) if (seen.Add(f)) work.Enqueue(f);
        seen.Remove(symbol);
        return seen;
    }
    // Macros whose body places a symbol in a section or marks it used/retained/constructor (directly or via
    // another such macro): `#define INITCALL(fn) static void (*__init_##fn)(void) __attribute__((section(".initcalls"),
    // used)) = fn`. A use of one registers something the linker keeps although nothing calls it (review R1).
    private HashSet<string> _keepMacros = new(StringComparer.Ordinal);
    // Function-like macros that define a symbol named after an argument (see DefinerMacros), and a regex of
    // their names for finding uses.
    private Dictionary<string, List<DefinerMacros.Template>> _definers = new(StringComparer.Ordinal);
    // What macros that paste their own parameters (`CAT(a, b) a##b`) build, through wrappers (see PasteMacros).
    private PasteMacros.Table _pasteTable = new();
    // The same with one-parameter pastes (`drv_##n`), for heads only (Pass 1d), and its use scan.
    private PasteMacros.Table _headPasteTable = new();
    private NameScan? _headPasteUse;
    private NameScan? _pasteUse;

    /// <summary>Lets go of what only the parse reads, once the graph is built: the paste tables and their scans, the
    /// rename map the parse follows, and the pre-pass's file lengths. What later steps ask for stays: the names a symbol
    /// is spelled as (SourceNamesOf), the macro bodies (FunctionMacro), DefinerSet and the C99 inline functions.
    /// The run's closure would otherwise hold these to the end (a heartbeat timer keeps it alive).</summary>
    public void ReleaseParseState()
    {
        _pasteTable = new();
        _headPasteTable = new();
        _pasteUse = null;
        _headPasteUse = null;
        _renamesTo.Clear();
        _renamesTo.TrimExcess();
        _parseLengths.Clear();
        _parseLengths.TrimExcess();
        _argReferenced.Clear();
    }

    private HashSet<string> _objectMacros = new(StringComparer.Ordinal);
    /// <summary>The tree's definer macros, for the emitted-tree check (null when there are none).</summary>
    public DefinerMacros.Set? DefinerSet { get; private set; }
    private NameScan? _definerUse;
    private HashSet<string> _keepMacrosFnLike = new(StringComparer.Ordinal);
    private NameScan? _keepMacroUse;
    private static readonly Regex KeepBody = new(
        @"(?:\b|__)section(?:__)?\s*\(|(?:\b|__)(?:used|retain|constructor|destructor)(?:__)?\b|\b__root\b|#\s*pragma\s+location|_Pragma\s*\(\s*""location"
        + @"|gnu::(?:used|section|retain|constructor|destructor)|__declspec\s*\(\s*allocate", RegexOptions.Compiled);
    /// <summary>The text has a word every <see cref="KeepBody"/> match contains ("structor": constructor, destructor).</summary>
    private static bool MayKeep(string s)
        => s.Contains("section", StringComparison.Ordinal) || s.Contains("used", StringComparison.Ordinal)
        || s.Contains("retain", StringComparison.Ordinal) || s.Contains("structor", StringComparison.Ordinal)
        || s.Contains("__root", StringComparison.Ordinal) || s.Contains("location", StringComparison.Ordinal)
        || s.Contains("allocate", StringComparison.Ordinal);

    /// <summary>
    /// Local <c>#include</c>d files with a non-source extension (<c>.inc</c>/<c>.def</c>/generated tables)
    /// that are textually part of a <c>.c</c>'s translation unit but which we do NOT parse as C. We scan
    /// them for identifiers and keep every symbol they name (over-approximation, like inline asm), so a
    /// function/global called ONLY from a generated table (LLVM-style <c>GenDisassemblerTables.inc</c>
    /// calling <c>DecodeARRegisterClass</c>) isn't dropped and left dangling when the emitter copies the
    /// include. The CLI supplies these; each gets a File node and an Includes edge from its includer, so
    /// keeping the includer keeps the table keeps everything it references. Empty by default.
    /// </summary>
    public IReadOnlyList<(string Path, string Text)> ReferenceOnlyIncludes { get; set; }
        = Array.Empty<(string, string)>();

    /// <summary>
    /// Optional per-file preprocessor config. Given a file's path, returns the <see cref="MacroTable"/> to
    /// resolve THAT file's <c>#ifdef</c>s against — used when a build log supplies defines that differ per
    /// translation unit. The CLI builds this so a macro defined in only SOME of a file's compile commands is
    /// treated as UNKNOWN for that file (both branches kept, sound), instead of unioning all TUs' defines and
    /// dropping the <c>#else</c> branch another TU actually compiles. Null (default) → the single global
    /// <c>defines</c> passed to <see cref="BuildGraph"/> is used for every file, as before.
    /// </summary>
    public Func<string, MacroTable?>? PerFileDefines { get; set; }

    /// <summary>Dead lines the build's own preprocessor decided for a file (see CompilerPreprocess), or null to use
    /// the conditional scanner. Takes precedence over <see cref="PerFileDefines"/>.</summary>
    public Func<string, string, bool[]?>? ExactDeadLines { get; set; }

    /// <summary>
    /// Optional parse-progress callback, invoked once per parsed file with (filesDone, filesTotal, bytesDone,
    /// bytesTotal). Parsing is the dominant, roughly byte-linear phase, so a caller can turn measured
    /// throughput (bytesDone / elapsed) plus the known bytesTotal into a live, self-calibrating ETA rather
    /// than a guess. Bytes exclude oversized/skipped files (they aren't parsed). Null (default) = no callback.
    /// </summary>
    public Action<int, int, long, long>? OnParseProgress { get; set; }

    protected TreeSitterFrontEnd(string grammarLib, string grammarFn, string defsQuery, string callsQuery)
    {
        _lang = new Language(grammarLib, grammarFn);
        _inlineParser = new ThreadLocal<Parser>(() => new Parser(_lang), trackAllValues: true);
        _cGrammar = grammarLib == "tree-sitter-c";
        _defs = new Query(_lang, defsQuery);
        _calls = new Query(_lang, callsQuery);
        _idents = new Query(_lang, IdentQuery);
        _initRefs = new Query(_lang, _cGrammar ? InitRefQuery : InitRefQuery + InitRefQueryCpp);
        _globals = new Query(_lang, GlobalQuery);
        _locals = new Query(_lang, LocalQuery);
        _scopes = new Query(_lang, _cGrammar ? ScopeQueryC : ScopeQueryC + "(for_range_loop) @for (lambda_expression) @fn");
    }

    /// <summary>
    /// Optional include search path for a file (review P1): the carve-relative directories its compile command
    /// passes with -I/-iquote/-isystem, in order, and whether they are EXACT for this file (its own command) or
    /// a union (a header, or a file with no command). Null = no build information: includes resolve beside the
    /// includer, else by basename.
    /// </summary>
    public Func<string, (IReadOnlyList<string> Dirs, bool Exact)?>? IncludeSearch { get; set; }

    /// <summary>
    /// Build the dependency graph for the given files. When <paramref name="defines"/> is supplied, the
    /// preprocessor conditionals are resolved against it and code in dead <c>#ifdef</c> branches is
    /// ignored — a config-specific (tighter) carve. With no defines, every branch is kept (safe).
    /// </summary>
    public CodeGraph BuildGraph(IEnumerable<(string Path, string Text)> files, MacroTable? defines = null,
                                bool closedWorldDefines = false)
    {
        // Compatibility overload: materialize the text once (a Dictionary) and hand the streaming core a
        // reader over it. Used by tests and small in-memory callers; holds all text (fine at that scale).
        var list = files as IReadOnlyCollection<(string Path, string Text)> ?? files.ToList();
        var paths = new List<string>(list.Count);
        var text = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (p, t) in list) { paths.Add(p); text.TryAdd(p, t); }
        return BuildGraph(paths, p => text.TryGetValue(p, out var t) ? t : "", defines, closedWorldDefines);
    }

    /// <summary>
    /// Streaming graph build: takes the file <paramref name="paths"/> and a <paramref name="read"/> callback
    /// invoked to fetch each file's text on demand (returning <c>""</c> for a skip/keep-whole/unreadable file).
    /// Each file's text is read, used, and released before the next — so peak memory is one file's text, not
    /// the whole tree's. <paramref name="read"/> may be called more than once per path (a scope-macro pre-pass
    /// then the parse pass); it must be idempotent and cheap to repeat (the OS file cache serves the re-read).
    /// </summary>
    public CodeGraph BuildGraph(IReadOnlyList<string> paths, Func<string, string> read, MacroTable? defines = null,
                                bool closedWorldDefines = false)
    {
        _warnings.Clear();
        _forceKeepFiles.Clear();
        _forceKeepSet.Clear();
        _read = read;
        _macroNamedHeaders.Clear();
        _headerNameMacros.Clear();
        _includeDirectives.Clear();
        _c99InlineFns.Clear();
        _renamedFrom.Clear();
        _wordInvocations.Clear();
        _fileLocal.Clear();
        _shadowing.Clear();
        _condExternMacros.Clear();
        _callFreeMacros.Clear();
        _headerData.Clear();
        _startupObjects.Clear();
        _companions.Clear();
        _methods.Clear();
        _virtualNames.Clear();
        _emptyDefineConditions.Clear();
        _condExternFlags.Clear();
        _definesExternFlag.Clear();
        _unparsed.Clear();
        _symbolBudgetKeptWhole.Clear();
        var graph = new CodeGraph();
        // CODECARVER_TIMING: sub-phases of the graph build (pre-pass, parse, resolution) to the log.
        // Always measured (summary.txt reports it); printed only with CODECARVER_TIMING.
        var logTiming = Environment.GetEnvironmentVariable("CODECARVER_TIMING") is not null;
        _timing.Clear();
        _tPrep = _tParse = _tScan = _tRead = 0;
        Array.Clear(_tPass);
        _errorFiles = 0;
        var phaseClock = System.Diagnostics.Stopwatch.StartNew();
        void Phase(string what)
        {
            _timing[what.Replace(' ', '-').Replace('+', '-')] = phaseClock.ElapsedMilliseconds;
            if (logTiming) Log.WriteLine($"  timing  :   {what,-14}{phaseClock.ElapsedMilliseconds,7} ms");
            phaseClock.Restart();
        }
        var (bytesTotal, filesTotal) = BuildScopeMacros(paths, read); // pre-pass: scope macros + parse work totals
        Phase("macro pre-pass");
        // Every #define becomes a node and every file one: the graph is sized for those before the parse adds them.
        graph.EnsureCapacity((int)Math.Min(int.MaxValue / 2, _defineSites + (long)filesTotal));

        var fileNodeByPath = new Dictionary<string, NodeId>(StringComparer.Ordinal);
        var pathsByBasename = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths.Concat(ReferenceOnlyIncludes.Select(r => r.Path))) // reference includes get File nodes
        {                                                                              // + basenames so #include resolves
            if (fileNodeByPath.ContainsKey(path)) continue;
            fileNodeByPath[path] = graph.GetOrAddNode(NodeKind.File, path);
            var bas = BaseName(path);
            if (!pathsByBasename.TryGetValue(bas, out var list2))
                pathsByBasename[bas] = list2 = new List<string>();
            list2.Add(path);
        }

        var functionsByName = new Dictionary<string, List<NodeId>>(StringComparer.Ordinal);
        var macrosByName = new Dictionary<string, List<NodeId>>(StringComparer.Ordinal);
        var globalsByName = new Dictionary<string, List<NodeId>>(StringComparer.Ordinal);
        var namePool = new CodeCarver.Core.Util.NamePool();   // one string per distinct name (RB2)
        var pendingCalls = new UseList(namePool);
        var pendingRefs = new UseList(namePool);
        var pendingMacroRefs = new UseList(namePool);
        var pendingPastes = new List<(NodeId Macro, PasteKind Kind, string Frag)>();

        var keepNames = new HashSet<string>(StringComparer.Ordinal);
        var keepAt = new List<(string Name, string Path)>();   // where each keep attribute sits (translation units)
        var timeFiles = logTiming;
        long slowestMs = 0, slowestBytes = 0, slowMsTotal = 0, parsedBytes = 0, largestBytes = 0;
        int slowFiles = 0, verySlowFiles = 0, parsedFiles = 0, filesOver1MB = 0;

        long bytesDone = 0; var filesDone = 0;

        // Files are read and processed on ParseThreads threads at once, each into its own FileWork, and merged here one
        // at a time in path order: the graph is the one a one-file-at-a-time parse builds, in a fraction of the time.
        var threads = ParseThreads;
        _pieceSlots = new SemaphoreSlim(Math.Max(0, threads - 1));
        var tDone = System.Diagnostics.Stopwatch.GetTimestamp();
        // The files are read ahead on their own threads, many at once, and each parse thread takes its text as it frees
        // up: reading inside the parse threads kept only one read per core in flight, and on a share the cores sat
        // waiting on them. At most ParseReadAheadChars of text is held ahead of the parses.
        var streamWaits = new CodeCarver.Core.Util.ReadAhead.StreamWaits();
        CodeCarver.Core.Util.Activity.Expect(paths.Count);
        string TimedRead(string p)
        {
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var text = read(p);
            Interlocked.Add(ref _tRead, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            return text;
        }
        // The biggest files are parsed first, on their own threads, and merged when the path order reaches them: one
        // file can take a minute, and when it came up in its turn the merge waited on it while the threads that had
        // parsed the files after it sat idle (at work 32 threads waited 262 s each of a 330 s parse).
        var early = new Dictionary<string, int>(StringComparer.Ordinal);   // path -> its place in earlyOrder; not changed once built
        var earlyOrder = new List<string>();
        long earlyChars = 0;
        foreach (var p in paths.Where(p => _parseLengths.TryGetValue(p, out var n) && n >= EarlyMinChars)
                               .OrderByDescending(p => _parseLengths[p]).ThenBy(p => p, StringComparer.Ordinal))
        {
            var n = _parseLengths[p];
            if (earlyChars + n > EarlyMaxChars) continue;
            if (!early.TryAdd(p, earlyOrder.Count)) continue;
            earlyOrder.Add(p); earlyChars += n;
        }
        // Each let go once merged, so a big file's FileWork is held only from its parse to its turn.
        var earlyDone = earlyOrder.Select(_ => new TaskCompletionSource<FileWork>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray<TaskCompletionSource<FileWork>?>();
        var earlyNext = -1;
        var earlyStop = false;
        void EarlyWork()
        {
            int k;
            while (!Volatile.Read(ref earlyStop) && (k = Interlocked.Increment(ref earlyNext)) < earlyOrder.Count)
            {
                var p = earlyOrder[k];
                var done = earlyDone[k]!;
                try { done.SetResult(ParseOne(p, TimedRead, fileNodeByPath, pathsByBasename, defines, closedWorldDefines)); }
                catch (Exception ex) { done.SetException(ex); }
            }
        }
        var earlyTasks = Enumerable.Range(0, earlyOrder.Count == 0 ? 0 : Math.Clamp(threads, 1, earlyOrder.Count))
                                   .Select(_ => Task.Factory.StartNew(EarlyWork, TaskCreationOptions.LongRunning)).ToArray();
        long tWaitEarly = 0;
        try
        {
            foreach (var (file, parsed) in CodeCarver.Core.Util.ReadAhead.OrderedStream(
                         CodeCarver.Core.Util.ReadAhead.Prefetch(paths, p => early.ContainsKey(p) ? "" : TimedRead(p), t => t.Length, ParseReadAheadChars),
                         x => ParseOne(x.Item, _ => x.Value, fileNodeByPath, pathsByBasename, defines, closedWorldDefines), threads,
                         ParseAheadFiles * threads, fw => fw.Length, ParseAheadBytes, streamWaits))
            {
                var w = parsed;
                var path = file.Item;
                if (early.TryGetValue(path, out var ek))
                {
                    var e0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    w = earlyDone[ek]!.Task.GetAwaiter().GetResult();
                    earlyDone[ek] = null;
                    tWaitEarly += System.Diagnostics.Stopwatch.GetTimestamp() - e0;
                }
                var tGot = System.Diagnostics.Stopwatch.GetTimestamp();
                _tWaitHead += tGot - tDone;
                tDone = tGot;
                if (w.Length == 0) continue; // oversized/empty file: File node already registered; nothing to parse
                MergeFile(path, w, graph, functionsByName, macrosByName, globalsByName, pendingCalls, pendingRefs,
                          pendingMacroRefs, pendingPastes, keepNames, keepAt);
                tDone = System.Diagnostics.Stopwatch.GetTimestamp();
                _tMerge += tDone - tGot;
                var fileMs = w.Ms;
                var length = w.Length;
                if (timeFiles && fileMs >= 300)
                    lock (Log) Log.WriteLine($"  slowfile: {fileMs,6} ms  {path} ({length:N0} B)");
                parsedFiles++; parsedBytes += length;
                largestBytes = Math.Max(largestBytes, length);
                if (length >= 1 << 20) filesOver1MB++;
                if (fileMs >= 1000) { slowFiles++; slowMsTotal += fileMs; }
                if (fileMs >= 10_000) verySlowFiles++;
                if (fileMs > slowestMs) { slowestMs = fileMs; slowestBytes = length; }

                bytesDone += length; filesDone++;
                OnParseProgress?.Invoke(filesDone, filesTotal, bytesDone, bytesTotal);
            }
        }
        finally
        {
            Volatile.Write(ref earlyStop, true);
            Task.WaitAll(earlyTasks);
        }

        // Reference-only includes (.inc/.def generated tables): not parsed as a TU, but every symbol they
        // name is kept (attributed to the include's file node, reached via the includer's Includes edge).
        foreach (var (path, text) in ReferenceOnlyIncludes)
        {
            if (text.Length == 0 || !fileNodeByPath.TryGetValue(path, out var incNode)) continue;
            IdentifierRefs(text, incNode, pendingRefs, callShapedOnly: false);
        }

        Phase("parse files");
        static long Ms(long ticks) => ticks * 1000 / System.Diagnostics.Stopwatch.Frequency;
        _timing["parse-files.rewrites"] = Ms(_tPrep);
        for (var k = 0; k < PassNames.Length; k++) _timing[$"parse-files.pass.{PassNames[k]}"] = Ms(_tPass[k]);
        _timing["parse-files.tree-sitter"] = Ms(_tParse);
        _timing["parse-files.scan"] = Ms(_tScan);
        _timing["parse-files.read"] = Ms(_tRead);
        _timing["parse-files.merge"] = Ms(_tMerge);
        _timing["parse-files.waitHead"] = Ms(_tWaitHead);
        _timing["parse-files.waitEarly"] = Ms(tWaitEarly);
        _timing["files.parsedEarly"] = earlyOrder.Count;
        _timing["files.parsedEarlyBytes"] = earlyChars;
        _timing["files.parsedSplit"] = _filesSplit;
        _timing["files.splitPieces"] = _splitPieces;
        _timing["parse-files.waitText"] = Ms(streamWaits.TakeTicks);
        _timing["parse-files.waitAhead"] = Ms(streamWaits.AheadTicks);
        _timing["files.parseThreads"] = threads;
        _timing["parse-files.memoryWait"] = Ms(s_parseMemory.Value.WaitTicks);
        _timing["files.parseMemoryWaits"] = s_parseMemory.Value.Waits;
        _timing["files.parseMemoryBudgetMb"] = s_parseMemory.Value.Budget >> 20;
        _timing["files.parsed"] = parsedFiles;
        _timing["files.parsedBytes"] = parsedBytes;
        _timing["files.largestBytes"] = largestBytes;
        _timing["files.over1MB"] = filesOver1MB;
        _timing["files.withParseErrors"] = _errorFiles;
        _timing["files.slowOver1s"] = slowFiles;
        _timing["files.slowOver10s"] = verySlowFiles;
        _timing["files.slowOver1sTotalMs"] = slowMsTotal;
        _timing["files.slowestMs"] = slowestMs;
        _timing["files.slowestBytes"] = slowestBytes;
        if (logTiming)
        {
            Log.WriteLine($"  timing  :     rewrites    {Ms(_tPrep),7} ms");
            Log.WriteLine($"  timing  :     tree-sitter {Ms(_tParse),7} ms");
            Log.WriteLine($"  timing  :     scan 1d     {Ms(_tScan),7} ms  ({_errorFiles:N0} files with parse errors, {_recoveredByScan:N0} recovered)");
            Log.WriteLine($"  timing  :     read        {Ms(_tRead),7} ms");
        }
        // P2: a file that is #included by another (unity build, "#include the .c") shares its statics with the
        // includer, so its statics are not restricted.
        var includedFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in graph.Nodes)
            if (n.Kind == NodeKind.File)
                foreach (var e in graph.OutEdges(n.Id))
                    if (e.Kind == EdgeKind.Includes) includedFiles.Add(graph.GetNode(e.To).Name);
        HeaderData(graph, fileNodeByPath, globalsByName);
        bool Visible(NodeId from, NodeId target)
        {
            if (!_fileLocal.Contains(target)) return true;
            var tf = graph.GetNode(target).FilePath;
            var ff = graph.GetNode(from).FilePath;
            // Only a use from ANOTHER translation unit is ruled out; a header or table can be included into the
            // static's own TU, and an included .c is part of its includer.
            return ff is null || tf is null || ff == tf || !IsTranslationUnit(ff) || includedFiles.Contains(tf);
        }
        bool Shadows(NodeId from, NodeId target) =>
            _shadowing.Contains(target) && graph.GetNode(from).FilePath is { } ff && ff == graph.GetNode(target).FilePath;
        foreach (var (from, name) in pendingCalls)
            ResolveUse(graph, from, name, functionsByName, macrosByName, globalsByName, EdgeKind.Calls, Visible, Shadows);
        // `static REGISTER(fn);`: words before the call. A prototype looks the same (`static int f(int x);`), so the call
        // counts only when nothing in the tree is a function or macro of that name (see FileScopeInvocations).
        foreach (var (from, macro, names) in _wordInvocations)
            if (!functionsByName.ContainsKey(macro) && !macrosByName.ContainsKey(macro) && !_funcLikeMacroNames.Contains(macro))
                foreach (var name in names) pendingRefs.Add((from, name));
        _wordInvocations.Clear();
        foreach (var (from, name) in pendingRefs)
            ResolveUse(graph, from, name, functionsByName, macrosByName, globalsByName, EdgeKind.AddressTaken, Visible, Shadows);
        // A macro that expands to a call/another macro reaches those — so a function or global used ONLY
        // through a macro body (e.g. `#define getSBox(n) sbox[n]`) is not lost when its callers are pruned.
        foreach (var (from, name) in pendingMacroRefs)
            ResolveUse(graph, from, name, functionsByName, macrosByName, globalsByName, EdgeKind.Calls);

        // Token-paste (##): a macro that builds a name like `arg ## Suffix` generates functions we can't
        // see statically. Conservatively link the macro to every function whose name matches the literal
        // fragment, so a name-generating macro (dispatch/handler tables) keeps its generated targets.
        Phase("resolve uses");
        PasteIndex? fnIndex = null, globalIndex = null;   // built on the first paste that needs one
        foreach (var (macro, kind, frag) in pendingPastes)
        {
            if (frag.Length == 0) continue;
            // A paste in a definer's declarator slot (`n##_desc = ...`) DEFINES the name at each use (pass 1c),
            // it does not refer to every `*_desc` in the tree.
            if (_definers.TryGetValue(graph.GetNode(macro).Name, out var templates)
                && templates.Any(t => kind == PasteKind.Suffix ? t.Prefix.Length == 0 && t.Suffix == frag
                                    : kind == PasteKind.Prefix && t.Suffix.Length == 0 && t.Prefix == frag))
                continue;
            LinkPaste(graph, macro, kind, frag, functionsByName, fnIndex ??= new PasteIndex(functionsByName), EdgeKind.Calls);
            LinkPaste(graph, macro, kind, frag, globalsByName, globalIndex ??= new PasteIndex(globalsByName), EdgeKind.References);
        }

        _callSites = pendingCalls; // retained for the post-carve soundness self-check (--verify)

        // Keep-attributes → implicit roots. Mark every function/global whose declaration carries a
        // constructor/destructor/used/retain or init-array-section attribute, so AttributeRootProvider
        // seeds them: they run/are-kept by the runtime or linker, not by any call we could trace.
        foreach (var name in keepNames)
        {
            if (functionsByName.TryGetValue(name, out var fns)) foreach (var id in fns) graph.AddFlag(id, NodeFlags.Keep);
            if (globalsByName.TryGetValue(name, out var gs)) foreach (var id in gs) graph.AddFlag(id, NodeFlags.Keep);
        }
        // A kept symbol the parse made no node for in its file (an attribute between the declarator and its initializer):
        // its translation unit stays whole, so what it registers and what that references survive.
        foreach (var (name, kpath) in keepAt)
            if (!(functionsByName.TryGetValue(name, out var kf) && kf.Any(id => graph.GetNode(id).FilePath == kpath))
                && !(globalsByName.TryGetValue(name, out var kg) && kg.Any(id => graph.GetNode(id).FilePath == kpath))
                && !_forceKeepSet.Contains(kpath))
                ForceKeep(kpath);
        // A C++ object at namespace scope whose initialization runs code (review X1): a registrar, `static int r =
        // reg("x");`, `static auto x = []{...}();`. The linker keeps its unit and the runtime runs it before main, with
        // nothing in the program naming it, so it is a root like a constructor attribute. An object of a class only
        // counts when the class has a constructor in the tree: a library type's or an aggregate's registers nothing.
        // Review X3: a virtual function runs through its class's vtable (or from a library base class), never by a call
        // naming it here. A method whose name is declared virtual, override or final anywhere goes with its class, kept
        // when the class is instantiated in emitted code.
        if (_virtualNames.Count > 0)
            foreach (var (id, cls) in _methods)
                if (_virtualNames.Contains(graph.GetNode(id).Name)) _companions.Add((id, cls));
        if (_startupObjects.Count > 0)
        {
            var types = graph.Nodes.Where(n => n.Kind == NodeKind.Type).Select(n => n.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var (id, cls) in _startupObjects)
                if (cls.Length == 0 || (types.Contains(cls) && functionsByName.ContainsKey(cls)))
                {
                    graph.AddFlag(id, NodeFlags.Keep);
                    foreach (var e in graph.OutEdges(id).ToList())
                        if (e.Kind == EdgeKind.DefinedIn) graph.AddEdge(e.To, id, EdgeKind.References);
                }
        }

        Phase("pastes+rest");
        return graph;
    }

    /// <summary>
    /// Identifiers appearing inside inline-asm blocks (<c>asm("bl helper")</c>, <c>asm(".word my_isr")</c>).
    /// A symbol reached ONLY from inline asm has no C-level edge, so a from-main closure drops it and the
    /// link/behaviour breaks. Over-approximates (every identifier in the block, incl. mnemonics/registers);
    /// non-matching ones resolve to nothing and are harmless. Bounded: scans each asm parenthesis group.
    /// </summary>
    private static IEnumerable<string> ScanAsmIdentifiers(string text)
    {
        if (!text.Contains("asm")) yield break; // cheap guard: skip the regex on files with no inline asm
        foreach (Match m in AsmKeyword.Matches(text))
        {
            var i = m.Index + m.Length;
            while (i < text.Length && text[i] != '(' && text[i] != ';' && text[i] != '{' && text[i] != '}') i++;
            if (i >= text.Length || text[i] != '(') continue;
            var start = i;
            var depth = 0;
            for (; i < text.Length; i++)
            {
                if (text[i] == '(') depth++;
                else if (text[i] == ')' && --depth == 0) { i++; break; }
            }
            foreach (Match id in Identifier.Matches(text[start..i]))
                yield return id.Value;
        }
    }

    /// <summary>
    /// Uses of keep macros (see <see cref="_keepMacros"/>) outside preprocessor lines. A function-like use
    /// (<c>INITCALL(drv_init);</c>) roots its file and takes the address of every identifier in its arguments;
    /// either kind also keeps the symbol it decorates (<c>RAMFUNC void f(void)</c>), found like an attribute.
    /// </summary>
    private void ScanKeepMacroUses(FileWork w, string text, NodeId fileNode)
    {
        var graph = w.Graph;
        var keepNames = w.KeepNames;
        var pendingRefs = w.Refs;
        foreach (var m in _keepMacroUse!.Matches(text))
        {
            var lineStart = text.LastIndexOf('\n', Math.Max(0, m.Index - 1)) + 1;
            if (text.AsSpan(lineStart, m.Index - lineStart).TrimStart().StartsWith("#")) continue; // the #define itself
            var end = m.Index + m.Length;
            if (_keepMacrosFnLike.Contains(m.Name))
            {
                var i = end;
                while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
                if (i >= text.Length || text[i] != '(') continue;
                var depth = 0; var start = i;
                for (; i < text.Length; i++)
                {
                    if (text[i] == '(') depth++;
                    else if (text[i] == ')' && --depth == 0) { i++; break; }
                }
                graph.AddFlag(fileNode, NodeFlags.Keep);
                foreach (Match id in Identifier.Matches(text[start..i])) pendingRefs.Add((fileNode, id.Value));
                end = i;
            }
            // A registration nobody names (`RITE(1)` placing a static's pointer in a walked section): the
            // translation unit stays whole.
            if (_registerMacros.Contains(m.Name) && IsTranslationUnit(graph.GetNode(fileNode).Name))
                w.ForceKeeps.Add(graph.GetNode(fileNode).Name);   // ForceKeep keeps each file once, at the merge
            var before = text.AsSpan(0, m.Index);
            if (CodeCarver.Core.Frontend.Attributes.NameBeforeAt((before.Length > 200 ? before[^200..] : before).ToString()) is { } bn && !_keepMacros.Contains(bn))
                keepNames.Add(bn);
            var after = text.AsSpan(end);
            if (CodeCarver.Core.Frontend.Attributes.NameAfterAt((after.Length > 200 ? after[..200] : after).ToString()) is { } an) keepNames.Add(an);
        }
    }

    /// <summary>Names decorated with a keep-attribute (constructor/destructor/used/retain/init-array
    /// section), resolving the decorated symbol whether the attribute leads or trails the declaration.</summary>
    // Review T1: what other toolchains keep. Pragmas naming the symbol (TI `#pragma RETAIN(x)`, IAR `#pragma required=x`,
    // MSVC `#pragma comment(linker, "/include:x")`), or the next declaration (TI `#pragma RETAIN`, `#pragma vector=V`).
    private static readonly Regex ToolchainKeepPragma = new(
        @"^[ \t]*#[ \t]*pragma[ \t]+(?:RETAIN[ \t]*\([ \t]*(?<n>[A-Za-z_]\w*)|required[ \t]*=[ \t]*(?<n>[A-Za-z_]\w*)"
        + @"|comment[ \t]*\([ \t]*linker[ \t]*,[ \t]*""[^""\r\n]*?[/-](?i:include):(?<n>[A-Za-z_]\w*)|(?<next>RETAIN\b|vector[ \t]*=))",
        RegexOptions.Compiled | RegexOptions.Multiline);
    // Keywords and macros: IAR `__root` and `__interrupt` before the declaration, XC32 `__ISR(v, ipl) name(`, AVR
    // `ISR(vector) {` (the vector is the name), Keil C51 `name(void) interrupt 1`.
    private static readonly Regex ToolchainKeepWord = new(
        @"(?<![\w$])(?:(?<kw>__root|__interrupt)\b|(?<xc>__ISR(?:_AT_VECTOR)?)\s*\([^()]*\)|(?<avr>ISR)\s*\(\s*(?<vec>[A-Za-z_]\w*)[^()]*\)\s*(?:[A-Za-z_]\w*\s*)?\{)"
        + @"|(?<keil>\))\s*interrupt\s+\d+", RegexOptions.Compiled);

    /// <summary>Names a non-GNU toolchain keeps or places in a vector table (review T1).</summary>
    private static IEnumerable<string> ScanToolchainKeeps(string text)
    {
        if (text.Contains("pragma", StringComparison.Ordinal))
            foreach (Match m in ToolchainKeepPragma.Matches(text))
            {
                if (m.Groups["n"].Success)
                {
                    var n = m.Groups["n"].Value;
                    yield return n;
                    if (n.Length > 1 && n[0] == '_') yield return n[1..];   // x86 C decoration: /include:_x
                }
                else
                {
                    var eol = text.IndexOf('\n', m.Index);
                    if (eol < 0) continue;
                    var after = text.AsSpan(eol + 1);
                    if (CodeCarver.Core.Frontend.Attributes.NameAfterAt((after.Length > 200 ? after[..200] : after).ToString()) is { } an) yield return an;
                }
            }
        if (!text.Contains("__root", StringComparison.Ordinal) && !text.Contains("ISR", StringComparison.Ordinal)
            && !text.Contains("interrupt", StringComparison.Ordinal)) yield break;
        var code = SourceText.CodeOnly(text);
        foreach (Match m in ToolchainKeepWord.Matches(code))
        {
            if (m.Groups["avr"].Success) { yield return m.Groups["vec"].Value; continue; }
            if (m.Groups["keil"].Success)
            {
                var before = code.AsSpan(0, m.Index + 1);
                if (CodeCarver.Core.Frontend.Attributes.NameBeforeAt((before.Length > 200 ? before[^200..] : before).ToString()) is { } bn) yield return bn;
                continue;
            }
            var rest = code.AsSpan(m.Index + m.Length);
            if (CodeCarver.Core.Frontend.Attributes.NameAfterAt((rest.Length > 200 ? rest[..200] : rest).ToString()) is { } name) yield return name;
        }
    }

    private static IEnumerable<string> ScanKeepAttributes(string text)
    {
        if (!text.Contains("__attribute") && !text.Contains("[[")) yield break; // cheap guard: no attributes -> skip the regex
        foreach (var b in CodeCarver.Core.Frontend.Attributes.Blocks(text))
            if (KeepKeyword.IsMatch(b.Body) && CodeCarver.Core.Frontend.Attributes.DecoratedName(text, b.Index, b.Index + b.Length) is { } name)
                yield return name;
    }

    /// <summary>
    /// Parse <paramref name="text"/>, but for a file big enough to plausibly trigger tree-sitter's
    /// super-linear error recovery, do the parse on a throwaway background thread and abandon it if it
    /// blows <see cref="ParseBudgetMs"/>. Only the parse runs on the worker (no shared state), so an
    /// abandoned thread — stuck in native error recovery until the process exits — can never corrupt the
    /// graph. Small files (the vast majority) parse inline; they finish near-instantly even when invalid.
    /// </summary>
    /// <summary>Collect object-like macros whose replacement is scope-structural (opens/closes a
    /// namespace or brace scope), across ALL inputs (the #define is often in a header, the use in a .cc).
    /// Value macros (numbers, attributes) are deliberately left alone — expanding them risks changing a
    /// parse that already works. Multi-line (<c>\</c>-continued) replacements are flattened to one line so
    /// expansion never shifts line numbers.</summary>
    private (long BytesTotal, int FilesTotal) BuildScopeMacros(IReadOnlyList<string> paths, Func<string, string> read)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var defs = new Dictionary<string, string>(StringComparer.Ordinal);
        var fnLike = new HashSet<string>(StringComparer.Ordinal);
        var bodies = new Dictionary<string, (bool FnLike, List<string> Bodies)>(StringComparer.Ordinal);
        long bytesTotal = 0; var filesTotal = 0;
        _defineSites = 0;
        _filesSplit = 0; _splitPieces = 0;
        _parseLengths.Clear();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long readTicks = 0;

        // One streaming pass: each file is read once and every collector run on it, so the whole tree's text is never
        // resident at once. Files are scanned on several threads (ScanMacros: text in, what it defines out) and merged
        // here in path order, so what the pass finds - and which definition of a name comes first - is the same as
        // scanning them one by one. Also tallies the parse work totals (non-empty files/bytes) for the ETA.
        // Symbols the source writes under another name, wherever the label is (often a header): see SourceNamesOf.
        void Renamed(string cname, string sym)
        {
            if (!_renamedFrom.TryGetValue(sym, out var from)) _renamedFrom[sym] = from = new HashSet<string>(StringComparer.Ordinal);
            from.Add(cname);
        }
        foreach (var (i, f) in CodeCarver.Core.Util.ReadAhead.Ordered(paths, p => ScanMacros(p, read), 2 * CodeCarver.Core.Util.ReadAhead.Window))
        {
            readTicks += f.ReadTicks;
            if (f.Length == 0) continue;
            var path = paths[i];
            bytesTotal += f.Length; filesTotal++;
            _parseLengths[path] = f.Length;
            if (f.MacroNamedHead) _macroNamedHeaders.Add(path);
            if (f.C99Inline is not null) _c99InlineFns.UnionWith(f.C99Inline);
            foreach (var (cname, sym) in f.Renamed) Renamed(cname, sym);

            foreach (var (name, repl) in f.Objects)
            {
                if (!defs.ContainsKey(name)) defs[name] = repl;
                if (IdentifierOnly.IsMatch(repl))
                {
                    if (!_renamedFrom.TryGetValue(repl, out var from)) _renamedFrom[repl] = from = new HashSet<string>(StringComparer.Ordinal);
                    from.Add(name);
                }
                if (map.ContainsKey(name)) continue;
                if (repl.Length == 0 || repl.Length > 200) continue;
                // Scope OPENERS/CLOSERS only: an unbalanced net brace count (`namespace fmt {` = +2, `}}` =
                // -2) or the `namespace` keyword. A brace-BALANCED replacement is a value macro — a
                // compound literal like wren's `((Value){ VAL_NULL, { 0 } })` — and expanding it would
                // corrupt a parse that already works. Those must be left alone.
                var net = 0;
                foreach (var c in repl) { if (c == '{') net++; else if (c == '}') net--; }
                if (net == 0 && !repl.Contains("namespace")) continue;
                map[name] = repl;
            }
            foreach (var n in f.Valueless)
                if (!defs.ContainsKey(n)) defs[n] = "";
            fnLike.UnionWith(f.FnLike);
            _defineSites += f.Defines.Count;
            foreach (var (name, fn, body) in f.Defines)
            {
                if (!bodies.TryGetValue(name, out var b)) bodies[name] = b = (fn, new List<string>());
                var before = b.Bodies.Count;
                if (b.Bodies.Count < 8) b.Bodies.Add(body);
                if (fn) continue;
                var value = PreprocessorScanner.StripComments(body).Trim();
                if (_headerNameMacros.TryGetValue(name, out var hv))
                {
                    if (hv is null || hv.Contains(value)) continue;
                    if (hv.Count == HeaderNameMacroBodies) _headerNameMacros[name] = null;
                    else hv.Add(value);
                }
                else if (HeaderNameBody.IsMatch(value))
                    // The bodies before this one are those kept in `bodies`, unless it was already full: then some were let go.
                    _headerNameMacros[name] = before >= 8 ? null
                        : b.Bodies.Select(x => PreprocessorScanner.StripComments(x).Trim()).Distinct(StringComparer.Ordinal).ToList();
            }
            foreach (var (name, flags) in f.EmptyDefines)
            {
                if (!_emptyDefineConditions.TryGetValue(name, out var set))
                    _emptyDefineConditions[name] = set = new HashSet<string>(StringComparer.Ordinal);
                set.UnionWith(flags);
            }
        }

        // Summary time.build-graph.macro-pre-pass.*: reading and scanning the files (read: summed over the threads), then
        // the tables built from what they define.
        _timing["macro-pre-pass.files"] = clock.ElapsedMilliseconds;
        _timing["macro-pre-pass.read"] = readTicks * 1000 / System.Diagnostics.Stopwatch.Frequency;
        clock.Restart();

        // Keep macros: a keep construct in the body, or (transitively) a use of another keep macro. Register macros the
        // same, from a section named by an identifier. One look at every macro's bodies (on several threads) finds the
        // seeds and the other macros each body names; the closure then walks from the seeds to the macros that use them.
        var keepBodies = WithExternalMacros(bodies);
        var entries = keepBodies.ToList();
        var macroNames = new CodeCarver.Core.Util.NameSet(keepBodies.Keys);
        string[] UsesOf(string name, List<string> list)
        {
            List<string>? uses = null;
            foreach (var b in list)
                foreach (var (start, end) in CodeCarver.Core.Util.CodeTokens.Names(b))
                    // Most bodies name few macros: a list is the cheaper set, until it isn't.
                    if (macroNames.Find(b.AsSpan(start, end - start)) is { } id && id != name && !(uses?.Count <= 16 && uses.Contains(id)))
                        (uses ??= new List<string>()).Add(id);
            return uses is null ? Array.Empty<string>() : uses.Count <= 16 ? uses.ToArray() : uses.Distinct(StringComparer.Ordinal).ToArray();
        }
        // A word each pattern needs comes first: one Regex object on many threads makes a new matcher (and its stacks)
        // for nearly every call, and almost no body has the word.
        static bool AnyMatch(List<string> bodies, Regex re, Func<string, bool> may)
        {
            foreach (var b in bodies) if (may(b) && re.IsMatch(b)) return true;
            return false;
        }
        var looked = CodeCarver.Core.Util.ReadAhead.Each(entries, kv => (
            Keep: AnyMatch(kv.Value.Bodies, KeepBody, MayKeep),
            Register: AnyMatch(kv.Value.Bodies, IdentifierSection, b => b.Contains("section", StringComparison.Ordinal)),
            Uses: UsesOf(kv.Key, kv.Value.Bodies)));
        var keep = new HashSet<string>(StringComparer.Ordinal);
        var register = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < entries.Count; i++)
        {
            if (looked[i].Keep) keep.Add(entries[i].Key);
            if (looked[i].Register) register.Add(entries[i].Key);
        }
        if (keep.Count > 0 || register.Count > 0)
        {
            var usedBy = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            for (var i = 0; i < entries.Count; i++)
                foreach (var id in looked[i].Uses)
                {
                    if (!usedBy.TryGetValue(id, out var by)) usedBy[id] = by = new List<string>();
                    by.Add(entries[i].Key);
                }
            void Close(HashSet<string> set)
            {
                var queue = new Queue<string>(set);
                while (queue.TryDequeue(out var name))
                    if (usedBy.TryGetValue(name, out var by))
                        foreach (var user in by)
                            if (set.Add(user)) queue.Enqueue(user);
            }
            Close(keep);
            Close(register);
        }
        _keepMacros = keep;
        _registerMacros = register;
        // `#ifdef DEFINE_GLOBALS / #define EXTERN / #else / #define EXTERN extern`: a header's `EXTERN int g;` is a
        // definition in the unit that turns it off (see HeaderData).
        foreach (var kv in bodies)
        {
            if (kv.Value.FnLike)
            {
                // `#define BIT(n) (1u << (n))`: using it calls nothing (see HasCall).
                if (kv.Value.Bodies.All(b => !CallInBody.IsMatch(b))) _callFreeMacros.Add(kv.Key);
                continue;
            }
            if (kv.Value.Bodies.Count < 2) continue;   // needs a body that is `extern` and one that is empty
            var forms = kv.Value.Bodies.Select(b => CommentOrSpace.Replace(b, "")).ToList();
            if (!forms.Contains("extern") || !forms.Contains("")) continue;
            _condExternMacros.Add(kv.Key);
            if (_emptyDefineConditions.TryGetValue(kv.Key, out var flags)) _condExternFlags.UnionWith(flags);
        }
        _keepMacrosFnLike = new HashSet<string>(keep.Where(k => keepBodies[k].FnLike), StringComparer.Ordinal);
        _keepMacroUse = keep.Count == 0 ? null : new NameScan(keep, NameScan.Shape.Word);

        var fnBodies = MacroBodies.Parse(bodies);
        _definers = DefinerMacros.Build(fnBodies);
        // Held for the run only for FunctionMacro, which answers function-like macros alone: the object-like ones (nearly
        // every #define of a register-map tree) are let go here.
        _macroBodies = bodies.Where(kv => kv.Value.FnLike).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        _argReferenced.Clear();
        _objectMacros = new HashSet<string>(defs.Keys, StringComparer.Ordinal);
        _pasteTable = PasteMacros.Build(fnBodies, _objectMacros.Contains);
        _headPasteTable = PasteMacros.Build(fnBodies, _objectMacros.Contains, minParams: 1);
        _headPasteUse = PasteMacros.UseScan(_headPasteTable);
        _pasteUse = PasteMacros.UseScan(_pasteTable);
        DefinerSet = DefinerMacros.MakeSet(_definers);
        _definerUse = DefinerSet?.Use;

        _scopeMacros = map;
        _scopeRegex = map.Count == 0 ? null : new NameScan(map.Keys, NameScan.Shape.Word);

        // Specifier/empty object-like macros to blank for parsing (see _blankRegex docs). `defs` holds ALL
        // object-like definitions (valued + valueless) gathered above; seed the blank set with those that are
        // empty or a pure specifier, then close transitively (a macro whose body is a single already-blankable
        // macro, e.g. PUGIXML_NOEXCEPT_IF_NOT_COMPACT -> PUGIXML_NOEXCEPT -> noexcept).
        var blank = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in defs)
            if (kv.Value.Length == 0 || SpecifierMacroBody.IsMatch(kv.Value)) blank.Add(kv.Key);
        for (var changed = true; changed;)   // transitive closure (bounded: the set only grows)
        {
            changed = false;
            foreach (var kv in defs)
                if (!blank.Contains(kv.Key) && blank.Contains(kv.Value)) { blank.Add(kv.Key); changed = true; }
        }
        // Never blank an occurrence followed by "(": a valueless #define NAME in one target must not erase calls
        // to another target's real function NAME (review N1).
        _blankRegex = blank.Count == 0 ? null : new NameScan(blank, NameScan.Shape.NotCall);

        _funcLikeMacroNames = fnLike;

        // Alias macros: `#define WEAK_ALIAS(f) __attribute__((weak, alias(#f)))`. A declarator followed by one is an
        // alias of the macro's argument (pass 2b).
        var aliasMacros = bodies.Where(kv => kv.Value.FnLike && kv.Value.Bodies.Any(b => AliasMacroBody.IsMatch(b)))
                                .Select(kv => kv.Key).ToList();
        var wrappers = bodies.Where(kv => kv.Value.FnLike && kv.Value.Bodies.Count > 0 && kv.Value.Bodies.All(b => IdentityBody.IsMatch(b)))
                             .Select(kv => kv.Key).ToList();
        _wrapperUse = wrappers.Count == 0 ? null : new NameScan(wrappers, NameScan.Shape.Call);
        _aliasMacroUse = aliasMacros.Count == 0 ? null
            : new Regex(@"\b(?<name>[A-Za-z_]\w*)\s*\([^(){};]*\)\s*(?:" + string.Join("|", aliasMacros.Select(Regex.Escape))
                        + @")\s*\(\s*(?<target>[A-Za-z_]\w*)\s*\)\s*;", RegexOptions.Compiled);
        // The other way round, through chains: the symbols a definition spelled `summon_fn` really defines (review B9).
        _renamesTo.Clear();
        foreach (var real in _renamedFrom.Keys)
            foreach (var spelled in SourceNamesOf(real))
            {
                if (!_renamesTo.TryGetValue(spelled, out var to)) _renamesTo[spelled] = to = new List<string>();
                to.Add(real);
            }
        _timing["macro-pre-pass.tables"] = clock.ElapsedMilliseconds;
        return (bytesTotal, filesTotal);
    }

    /// <summary>What one file adds to the macro pre-pass (BuildScopeMacros), in the order the file has it.</summary>
    private sealed class FileMacros
    {
        public int Length;
        public long ReadTicks;
        public bool MacroNamedHead;
        public List<string>? C99Inline;
        public readonly List<(string Name, string Symbol)> Renamed = new();
        public readonly List<(string Name, string Replacement)> Objects = new();   // flattened to one line
        public readonly List<string> Valueless = new();
        public readonly List<string> FnLike = new();
        public readonly List<(string Name, bool FnLike, string Body)> Defines = new();
        public List<(string Name, List<string> Flags)> EmptyDefines = new();
    }

    /// <summary>Text never shared between files: each file's scans run on their own thread. Bounded by memory like the
    /// parse: a run of huge headers waits rather than holding them all at once.</summary>
    /// <summary><c>#define</c> lines from outside the tree: the build's <c>-D</c> specs and the headers outside the root the
    /// carve read. Looked at only to find keep and register macros (review M1).</summary>
    public string? ExternalMacroText { get; set; }

    /// <summary>The tree's macro bodies plus those of <see cref="ExternalMacroText"/> the tree doesn't define.</summary>
    private Dictionary<string, (bool FnLike, List<string> Bodies)> WithExternalMacros(Dictionary<string, (bool FnLike, List<string> Bodies)> bodies)
    {
        if (ExternalMacroText is not { Length: > 0 } ext) return bodies;
        var x = new FileMacros();
        DefineLines.Scan(SourceText.Normalize(ext), x.Objects, x.Valueless, x.FnLike, x.Defines);
        var all = new Dictionary<string, (bool FnLike, List<string> Bodies)>(bodies, StringComparer.Ordinal);
        foreach (var (name, fn, body) in x.Defines)
        {
            if (bodies.ContainsKey(name)) continue;
            if (!all.TryGetValue(name, out var b)) all[name] = b = (fn, new List<string>());
            if (b.Bodies.Count < 8) b.Bodies.Add(body);
        }
        return all;
    }

    private static FileMacros ScanMacros(string path, Func<string, string> read)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var text = SourceText.Normalize(read(path));
        var f = new FileMacros { Length = text.Length, ReadTicks = System.Diagnostics.Stopwatch.GetTimestamp() - started };
        if (text.Length == 0) return f;
        using var lease = s_prePassMemory.Value.Acquire(text.Length);
        if (!IsTranslationUnit(path))
        {
            f.MacroNamedHead = TemplateInstances.HasMacroNamedHead(text);
            f.C99Inline = C99Inline.HeaderDefinitions(text).ToList();
        }
        if (text.Contains("asm", StringComparison.Ordinal))
            foreach (Match m in AsmLabelDecl.Matches(text)) f.Renamed.Add((m.Groups["name"].Value, m.Groups["sym"].Value));
        if (text.Contains("redefine_extname", StringComparison.Ordinal))
            foreach (Match m in RedefineExtname.Matches(text)) f.Renamed.Add((m.Groups["name"].Value, m.Groups["sym"].Value));
        var defines = text.Contains("define", StringComparison.Ordinal);
        DefineLines.Scan(text, f.Objects, f.Valueless, f.FnLike, defines ? f.Defines : null);
        if (defines && text.Contains("extern", StringComparison.Ordinal)) f.EmptyDefines = EmptyDefineConditions(text);
        return f;
    }

    // 16 bytes a character: the text, and what the scans find in it.
    private static readonly Lazy<CodeCarver.Core.Util.MemoryGate> s_prePassMemory = new(() =>
    {
        var total = CodeCarver.Core.Util.MemoryGate.BudgetBytes();
        return new CodeCarver.Core.Util.MemoryGate(total > 0 ? total / 8 : 2L << 30, 16, 256 * 1024);
    });

    /// <summary>`int EXPORT(name)(params)` where <c>#define EXPORT(n) n</c> (or <c>(n)</c>): the parser sees a call-shaped
    /// head named EXPORT. For parsing only, blank the wrapper and its parentheses so the head reads <c>int name(params)</c>.
    /// Length-preserving; #define lines are left alone.</summary>
    private string UnwrapNames(string text)
    {
        if (_wrapperUse is null) return text;
        StringBuilder? sb = null;
        foreach (var m in _wrapperUse.Matches(text))
        {
            var tail = WrapperTail.Match(text, m.Index + m.Length);
            if (!tail.Success) continue;
            var lineStart = text.LastIndexOf('\n', Math.Max(0, m.Index - 1)) + 1;
            if (text.AsSpan(lineStart, m.Index - lineStart).TrimStart().StartsWith("#")) continue;
            sb ??= new StringBuilder(text);
            var name = tail.Groups["name"];
            for (var k = m.Index; k < name.Index; k++) if (sb[k] != '\n') sb[k] = ' ';
            for (var k = name.Index + name.Length; k < tail.Index + tail.Length; k++) if (sb[k] != '\n') sb[k] = ' ';
        }
        return sb?.ToString() ?? text;
    }

    /// <summary>Replace scope-opening macros with their (single-line) expansion, for parsing only. Skips
    /// preprocessor lines (the #define itself, #if using the macro) and preserves the line count exactly,
    /// so a captured node's line numbers still index the original text the emitter reads.</summary>
    private string ExpandScopeMacros(string text)
    {
        if (_scopeRegex is null && _blankRegex is null) return text;
        // Line by line, each line's text copied only when it changes: most lines don't, and a copy of every file
        // (its lines, then the whole again) was the bulk of what this allocated.
        StringBuilder? sb = null;
        var copied = 0;   // text before here is in sb
        for (var start = 0; ; )
        {
            var end = text.IndexOf('\n', start);
            if (end < 0) end = text.Length;
            var k = start;
            while (k < end && char.IsWhiteSpace(text[k])) k++;
            if (k == end || text[k] != '#')
            {
                string? line = null;
                if (_scopeRegex is not null && _scopeRegex.IsMatch(text, start, end))
                    line = _scopeRegex.Replace(text.Substring(start, end - start), mm => _scopeMacros.TryGetValue(mm.Name, out var r) ? r : mm.Name);
                // Blank specifier/empty macros with equal-length spaces so LINE and COLUMN still map to the
                // original text the emitter reads (the token is on the same line as the function signature).
                if (_blankRegex is not null && (line is not null || _blankRegex.IsMatch(text, start, end)))
                    line = _blankRegex.Replace(line ?? text.Substring(start, end - start), mm => new string(' ', mm.Length));
                if (line is not null)
                {
                    (sb ??= new StringBuilder(text.Length + 128)).Append(text, copied, start - copied).Append(line);
                    copied = end;
                }
            }
            if (end == text.Length) break;
            start = end + 1;
        }
        return sb is null ? text : sb.Append(text, copied, text.Length - copied).ToString();
    }

    // Worker stack for the budgeted parse. A `new Thread(start)` gets .NET's DEFAULT ~1MB stack — much
    // smaller than the main thread's — and tree-sitter's deep native error-recovery on a large/degenerate
    // file overflows it, surfacing as a native AccessViolation (0xC0000005) that the CLR will NOT deliver
    // to a managed catch, so the process dies silently (real eval-#2 crash: ~3% of >=256KB worker parses;
    // never on the inline main-thread path). A large explicit stack lets the recursion fit.
    private const int WorkerStackBytes = 64 * 1024 * 1024;

    private Tree? ParseWithBudget(FileWork w, string text, string path, out bool timedOut)
    {
        timedOut = false;
        if (ParseBudgetMs <= 0 || text.Length < BudgetMinBytes)
            return _inlineParser.Value!.Parse(text);

        // Breadcrumb BEFORE the parse: an AV is a corrupted-state exception we can't catch, so this stderr
        // line (flushed) is the only way a crash is attributable to a file instead of reading as a CI flake.
        lock (Log)
        {
            Log.WriteLine($"  bigparse: {path} ({text.Length:N0} B, {ParseBudgetMs} ms budget) ...");
            Log.Flush();
        }

        Tree? result = null;
        Exception? failure = null;
        var sync = new object();
        bool done = false, abandoned = false;
        var lease = w.Lease;
        var worker = new Thread(() =>
        {
            // A managed parse error (not an AV) is captured and reported as keep-whole rather than propagated.
            try { var parser = new Parser(_lang); result = parser.Parse(text); parser.Dispose(); }
            catch (Exception ex) { failure = ex; }
            // Abandoned on timeout: the parse ran on, and its tree (gigabytes for a big file) is freed here, with its
            // share of the parse memory. It was left for the process's end, and a run with several held them all.
            lock (sync)
            {
                done = true;
                if (abandoned) { result?.Dispose(); lease?.Release(); }
            }
        }, WorkerStackBytes) { IsBackground = true, Name = "ts-parse-budget" };
        worker.Start();
        if (worker.Join(ParseBudgetMs)) // Join true => happens-before on `result`/`failure`
        {
            if (failure is not null) { w.Warnings.Add($"{path}: parse threw {failure.GetType().Name} — kept whole, not carved"); return null; }
            return result;
        }
        timedOut = true;
        lock (sync)
        {
            abandoned = true;
            if (done) result?.Dispose();          // finished just now: nothing left to hand over
            else w.LeaseHandedOff = true;         // the worker gives the memory back when its parse ends
        }
        return null;
    }

    /// <summary>
    /// Cheap, streaming heuristic for an #include DATA fragment: a file dominated by lines of bare
    /// numeric/char literals and separators (a byte table, an X-macro-free constant list) with no
    /// declaration or preprocessor structure. Such a file is not valid stand-alone C, so parsing it is
    /// both pointless (nothing to carve) and dangerous (error-recovery blowup). Conservative: needs a
    /// meaningful line count and a high data-line ratio, so ordinary code never trips it.
    /// </summary>
    internal static bool LooksLikeIncludeFragment(string text)
    {
        int total = 0, data = 0;
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i != text.Length && text[i] != '\n') continue;
            var line = text.AsSpan(start, i - start).Trim();
            start = i + 1;
            if (line.Length == 0) continue;
            if (line[0] == '#') return false;                    // any preprocessor line => real header
            if (line.StartsWith("//") || line.StartsWith("/*") || line[0] == '*') continue; // comment
            total++;
            if (IsDataLine(line)) data++;
        }
        return total >= 50 && data >= total * 0.9;
    }

    /// <summary>`static` on a function DEFINITION at file scope (not a class member, not inside a namespace
    /// block where it could still be a member) — internal linkage.</summary>
    /// <summary>The file being processed on this thread, when it is big enough for tree-sitter's parent step to be slow
    /// (see ParentFinder); null otherwise, and then <see cref="Up"/> is tree-sitter's own step.</summary>
    [ThreadStatic] private static ParentFinder? t_parents;

    /// <summary>Files at least this long find parents by <see cref="ParentFinder"/>. Settable for tests.</summary>
    internal static int ParentFinderMinChars = 64 * 1024;

    private static TsNode? Up(TsNode n) => t_parents is { } f ? f.ParentOf(n) : n.Parent;

    /// <summary>The name heads a call-shaped declarator that is itself called: <c>CAT(TNAME, get)(void)</c>.</summary>
    private static bool ComputedName(TsNode nameNode)
        => Up(nameNode) is { Type: "function_declarator" } p && Up(p) is { Type: "function_declarator" };

    private static bool IsFileScopeStatic(TsNode nameNode)
    {
        TsNode? def = nameNode;
        for (var i = 0; i < 12 && def is not null && def.Type != "function_definition"; i++)
        {
            if (def.Type is "qualified_identifier" or "field_identifier") return false;   // Class::method
            def = Up(def);
        }
        if (def is null || def.Type != "function_definition") return false;
        if (Up(def)?.Type is not ("translation_unit" or "preproc_if" or "preproc_ifdef" or "preproc_else" or "preproc_elif"))
            return false;
        foreach (var ch in NodeKids.All(def))
            if (ch.Type == "storage_class_specifier" && ch.Text == "static") return true;
        return false;
    }

    /// <summary>Resolve an #include the way the compiler would (P1). Quoted: beside the includer first (gcc's
    /// rule, exact even without a build log). Then the file's -I directories: for a TU with its own command the
    /// FIRST hit is what the compiler opens; with a union of directories every hit is kept (sound).</summary>
    private static readonly Regex ComputedIncludeLine = new(@"^\s*#\s*include(?:_next)?\s+(?<op>[A-Za-z_].*?)\s*(?://.*|/\*.*)?$", RegexOptions.Compiled);
    private static readonly Regex DefineLine = new(@"^[ \t]*#[ \t]*define[ \t]+(?<n>[A-Za-z_]\w*)(?<p>\([^)]*\))?[ \t]*(?<b>.*?)[ \t]*\r?$",
                                                   RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>The files a computed <c>#include OPERAND</c> in <paramref name="includer"/> may name (review E3): its operand
    /// expanded through the file's own #defines, the build's -D macros and the tree's function-like macros. A tree macro
    /// whose value isn't followed matches any text, so every file it could be is included (sound, may over-keep).</summary>
    private List<string> ComputedIncludeTargets(string includer, string text, string operand, Dictionary<string, NodeId> files)
    {
        var local = new Dictionary<string, List<(IReadOnlyList<string>? Params, string Body)>>(StringComparer.Ordinal);
        foreach (Match d in DefineLine.Matches(text))
        {
            if (!local.TryGetValue(d.Groups["n"].Value, out var l)) local[d.Groups["n"].Value] = l = new();
            IReadOnlyList<string>? ps = d.Groups["p"].Success
                ? d.Groups["p"].Value.Trim('(', ')').Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                : null;
            l.Add((ps, PreprocessorScanner.StripComments(d.Groups["b"].Value).Trim()));   // `"a.h" /* board A */`: the comment isn't the value
        }
        List<(IReadOnlyList<string>? Params, string Body)>? Defs(string n)
        {
            if (local.TryGetValue(n, out var l)) return l.ToList();
            var r = new List<(IReadOnlyList<string>? Params, string Body)>();
            if (CommandLineMacros is { } clm && clm.TryGetValue(n, out var c)) r.AddRange(c.Select(v => ((IReadOnlyList<string>?)v.Params, v.Body)));
            if (CommandLineValues is { } clv && clv.TryGetValue(n, out var vs))
                foreach (var v in vs) if (!r.Any(x => x.Params is null && x.Body == v)) r.Add((null, v));
            // The tree's own `#define NAME "header.h"` (every value it gives NAME, each #if branch's): all may be what a compile used.
            if (_headerNameMacros.TryGetValue(n, out var hv) && hv is not null)
                foreach (var v in hv) if (!r.Any(x => x.Params is null && x.Body == v)) r.Add((null, v));
            if (r.Count > 0) return r;
            return FunctionMacro(n)?.Select(f => ((IReadOnlyList<string>?)f.Params, f.Body)).ToList();
        }
        bool Unknown(string n) => _objectMacros.Contains(n) || _funcLikeMacroNames.Contains(n);

        // A macro with several values (different -D across compiles) may be any of them: try each, and take every header
        // they name. A value that names no header can't be what a compile that included it used, so it adds nothing.
        var targets = new HashSet<string>(StringComparer.Ordinal);
        var named = false;
        var pending = new Queue<Dictionary<string, int>>();
        pending.Enqueue(new Dictionary<string, int>(StringComparer.Ordinal));
        for (var tries = 0; pending.Count > 0; tries++)
        {
            if (tries == 64) { named = false; break; }   // too many combinations to try: unresolved (sound)
            var pick = pending.Dequeue();
            string? open = null;
            var name = ComputedInclude.Expand(operand, n =>
            {
                var d = Defs(n);
                if (d is not { Count: > 1 }) return d;
                if (pick.TryGetValue(n, out var k)) return new[] { d[k] };
                open ??= n;
                return new[] { d[0] };
            }, Unknown);
            if (open is not null)
            {
                for (var k = 0; k < Defs(open)!.Count; k++) pending.Enqueue(new Dictionary<string, int>(pick, StringComparer.Ordinal) { [open] = k });
                continue;
            }
            if (string.IsNullOrWhiteSpace(name)) continue;
            named = true;
            if (!name.Contains(ComputedInclude.Unknown) && ResolveInclude(includer, name, true, files) is { Count: > 0 } exact) { targets.UnionWith(exact); continue; }
            var pattern = ComputedInclude.PathPattern(name);
            targets.UnionWith(files.Keys.Where(k => pattern.IsMatch(k)));
        }
        if (named) return targets.ToList();
        // It names no header with what the carve knows (a macro from a forced include, the toolchain, a flag the log
        // doesn't show): the file may be any the build could open. Dropping the include instead cut a header a build needed.
        _unresolvedIncludes.Add(includer);
        // A macro nothing the carve reads defines: the include is in a branch no compile takes, or the name comes from outside
        // the tree (a toolchain header). Counted apart from macros the tree defines in a way not followed.
        if (LeadingName.Match(operand) is { Success: true } lead && Defs(lead.Value) is null && !Unknown(lead.Value) && !_headerNameMacros.ContainsKey(lead.Value))
            _unresolvedNowhere.Add(includer);
        return UnresolvedIncludeCandidates is { } cands ? files.Keys.Where(cands.Contains).ToList() : files.Keys.ToList();
    }

    private List<string> ResolveInclude(string includer, string raw, bool quoted, Dictionary<string, NodeId> files)
    {
        var hits = new List<string>();
        var inc = raw.Replace('\\', '/');
        if (quoted)
        {
            var dir = includer.Contains('/') ? includer[..includer.LastIndexOf('/')] : "";
            if (NormRel(dir.Length == 0 ? inc : dir + "/" + inc) is { } beside && files.ContainsKey(beside)) { hits.Add(beside); return hits; }
        }
        if (IncludeSearch?.Invoke(includer) is not { } search) return hits;
        foreach (var d in search.Dirs)
        {
            if (NormRel(d.Length == 0 ? inc : d.TrimEnd('/') + "/" + inc) is not { } cand || !files.ContainsKey(cand)) continue;
            if (!hits.Contains(cand)) hits.Add(cand);
            if (search.Exact && IsTranslationUnit(includer)) break;
        }
        return hits;
    }

    private static string? NormRel(string rel)
    {
        var parts = new List<string>();
        foreach (var seg in rel.Split('/'))
        {
            if (seg.Length == 0 || seg == ".") continue;
            if (seg == "..") { if (parts.Count == 0) return null; parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(seg);
        }
        return string.Join('/', parts);
    }

    /// <summary>Parameters and locals by name, each with where its scope starts (the declaration) and ends
    /// (the enclosing block, or the whole function for a parameter).</summary>
    /// <summary>
    /// The scopes of one parsed file, by byte range: function definitions, blocks, <c>for</c> loops, and block-scope
    /// <c>extern</c> declarations. Answers "inside a function body?" and "innermost scope" by binary search over the
    /// (properly nested) ranges. Tree-sitter's <c>Node.Parent</c> re-walks from the root on every call, so the
    /// ancestor walks this replaces cost O(depth^2) per identifier — 48 s of a 150 s carve of the death corpus.
    /// </summary>
    private sealed class ScopeIndex
    {
        private const byte Block = 0, For = 1, Function = 2, Params = 3;
        private readonly int[] _start, _end, _parent;
        private readonly byte[] _kind;
        private readonly List<(int Start, int End)> _externs = new();

        public ScopeIndex(Query query, TsNode root)
        {
            var list = new List<(int S, int E, byte K)>();
            using (var qc = query.Execute(root)) foreach (var cap in qc.Captures)
            {
                var n = cap.Node;
                switch (cap.Name)
                {
                    case "block": list.Add((n.StartIndex, n.EndIndex, Block)); break;
                    case "for": list.Add((n.StartIndex, n.EndIndex, For)); break;
                    case "fn": list.Add((n.StartIndex, n.EndIndex, Function)); break;
                    case "params": list.Add((n.StartIndex, n.EndIndex, Params)); break;
                    case "storage":
                        if (n.Text == "extern" && Up(n) is { Type: "declaration" } d) _externs.Add((d.StartIndex, d.EndIndex));
                        break;
                }
            }
            list.Sort((a, b) => a.S != b.S ? a.S.CompareTo(b.S) : b.E.CompareTo(a.E));   // outer before inner
            _start = new int[list.Count]; _end = new int[list.Count]; _kind = new byte[list.Count]; _parent = new int[list.Count];
            var open = new Stack<int>();
            for (var i = 0; i < list.Count; i++)
            {
                (_start[i], _end[i], _kind[i]) = list[i];
                while (open.Count > 0 && _end[open.Peek()] <= _start[i]) open.Pop();
                _parent[i] = open.Count > 0 ? open.Peek() : -1;
                open.Push(i);
            }
        }

        /// <summary>The innermost scope containing byte <paramref name="pos"/>, or -1. The last scope starting at
        /// or before it is the container or a descendant of it, so its parent chain reaches the container.</summary>
        private int Innermost(int pos)
        {
            int lo = 0, hi = _start.Length - 1, idx = -1;
            while (lo <= hi) { var mid = (lo + hi) >> 1; if (_start[mid] <= pos) { idx = mid; lo = mid + 1; } else hi = mid - 1; }
            while (idx >= 0 && _end[idx] <= pos) idx = _parent[idx];
            return idx;
        }

        /// <summary>Inside a function body or block (what <c>InsideFunctionBody</c> answers by walking up).</summary>
        public bool InBody(int pos)
        {
            for (var i = Innermost(pos); i >= 0; i = _parent[i])
                if (_kind[i] is Block or Function) return true;
            return false;
        }

        /// <summary>The end of the innermost block / for / function scope containing <paramref name="pos"/>.</summary>
        public int? ScopeEnd(int pos)
        {
            var i = Innermost(pos);
            while (i >= 0 && _kind[i] == Params) i = _parent[i];
            return i >= 0 ? _end[i] : null;
        }

        /// <summary>For a name declared in a parameter list: where its scope ends. The body of the function or lambda
        /// the list belongs to; else (a function-pointer declarator, a prototype, a parameter of a parameter) the list
        /// itself, so it hides nothing after it (review X6). Null when <paramref name="pos"/> is in no parameter list.</summary>
        public int? ParameterScopeEnd(int pos)
        {
            var i = Innermost(pos);
            if (i < 0 || _kind[i] != Params) return null;
            var owner = _parent[i];
            return owner >= 0 && _kind[owner] == Function ? _end[owner] : _end[i];
        }

        /// <summary>The end of the innermost function definition containing <paramref name="pos"/>.</summary>
        public int? FunctionEnd(int pos)
        {
            for (var i = Innermost(pos); i >= 0; i = _parent[i])
                if (_kind[i] == Function) return _end[i];
            return null;
        }

        public bool InExternDeclaration(int pos) => _externs.Any(e => e.Start <= pos && pos < e.End);
    }

    private Dictionary<string, List<(int From, int To)>> CollectLocals(TsNode root, ScopeIndex scopes)
    {
        var r = new Dictionary<string, List<(int, int)>>(StringComparer.Ordinal);
        if (!LeanCaptures.Usable(_locals)) using (var qc = _locals.Execute(root)) foreach (var cap in qc.Captures)
            Local(cap.Node.StartIndex, cap.Node.EndIndex);
        else foreach (var c in LeanCaptures.Of(_locals, root.Tree)) Local(c.Start, c.End);
        // For IsLocalUse's binary search: by start, each end raised to the furthest end so far (review CPU C5).
        foreach (var l in r.Values)
        {
            l.Sort((a, b) => a.Item1.CompareTo(b.Item1));
            for (var i = 1; i < l.Count; i++) if (l[i].Item2 < l[i - 1].Item2) l[i] = (l[i].Item1, l[i - 1].Item2);
        }
        return r;

        void Local(int at, int endAt)
        {
            int? scopeEnd;
            if (scopes.ParameterScopeEnd(at) is { } paramEnd) scopeEnd = paramEnd;
            else if (scopes.InBody(at))
            {
                // A block-scope `extern int g;` names the GLOBAL g — its uses are references, not locals.
                if (scopes.InExternDeclaration(at)) return;
                scopeEnd = scopes.ScopeEnd(at);
            }
            else
                // A parameter of a function DEFINITION: in scope for that function's body (a prototype's parameter
                // is in no function definition).
                scopeEnd = scopes.FunctionEnd(at);
            if (scopeEnd is not { } end) return;
            var name = root.Tree.GetText(at, endAt);
            if (!r.TryGetValue(name, out var l)) r[name] = l = new List<(int, int)>();
            l.Add((at, end));
        }
    }

    private static bool IsLocalUse(Dictionary<string, List<(int From, int To)>> locals, string name, int pos)
    {
        // In a scope from a declaration (the declaration itself, and every use after it) to its scope's end. The list is
        // sorted by start with each end the furthest so far, so the last start at or before pos answers: one search
        // where every same-name declaration in the file was tried per use (review CPU C5).
        if (!locals.TryGetValue(name, out var l)) return false;
        int lo = 0, hi = l.Count - 1, last = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >> 1;
            if (l[mid].From <= pos) { last = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return last >= 0 && pos < l[last].To;
    }

    /// <summary>
    /// Bodies whose function head is split across preprocessor branches (see pass 1a): a bare file- or
    /// namespace-scope compound_statement preceded by a function head that tree-sitter read as a declaration
    /// with a MISSING ';' — directly, or as the last thing in each branch of an #if/#ifdef chain. Yields the
    /// head's name node(s), the node the construct starts at, the body, and whether the construct is exactly
    /// heads + body (so the whole span can be removed safely).
    /// </summary>
    private static IEnumerable<(List<TsNode> Names, TsNode Start, TsNode Body, bool Clean)> SplitHeadDefinitions(TsNode root)
    {
        if (!root.HasError) yield break;   // every split head carries a MISSING ';'
        var scopes = new Stack<TsNode>();
        scopes.Push(root);
        while (scopes.Count > 0)
        {
            var scope = scopes.Pop();
            TsNode? prev = null;
            foreach (var child in NodeKids.Named(scope))
            {
                if (child.Type == "comment") continue;
                if (child.Type is "namespace_definition" or "linkage_specification"
                    && child.GetChildForField("body") is { } nested)
                    scopes.Push(nested);
                if (child.Type == "compound_statement" && prev is not null)
                {
                    var names = new List<TsNode>();
                    var clean = CollectSplitHeads(prev, names);
                    if (names.Count > 0) yield return (names, prev, child, clean);
                }
                prev = child;
            }
        }
    }

    /// <summary>Adds the function names of the MISSING-';' heads in <paramref name="n"/> (a declaration or an
    /// #if chain) and returns true when it holds nothing else.</summary>
    private static bool CollectSplitHeads(TsNode n, List<TsNode> names)
    {
        if (n.Type == "declaration")
        {
            if (!NodeKids.All(n).Any(c => c.IsMissing) || HeadName(n) is not { } name) return false;
            names.Add(name);
            return true;
        }
        if (n.Type is not ("preproc_if" or "preproc_ifdef" or "preproc_elif" or "preproc_elifdef" or "preproc_else"))
            return false;
        var cond = n.GetChildForField("condition") ?? n.GetChildForField("name");
        var alt = n.GetChildForField("alternative");
        var clean = true;
        var content = 0;
        foreach (var c in NodeKids.Named(n))
        {
            if (c.Type == "comment" || (cond is not null && c.Id == cond.Id) || (alt is not null && c.Id == alt.Id)) continue;
            content++;
            if (!CollectSplitHeads(c, names)) clean = false;
        }
        if (content != 1) clean = false;
        if (alt is not null && !CollectSplitHeads(alt, names)) clean = false;
        return clean;
    }

    /// <summary>
    /// The name node of a file-scope variable definition that becomes a graph node, or null. Another file can link
    /// only to a non-static variable of a translation unit: that is what must keep its file. Arrays (tables) are nodes
    /// everywhere, so an unused one can be pruned. A static or header scalar stays text kept with its file: a product
    /// tree has millions (padding, constants), and as nodes they would only cost graph size. An <c>extern</c> without
    /// initializer only declares. A declaration with a parse error is often not one at all (comment words after a
    /// spliced <c>*\</c>+<c>/</c> read as <c>this comment ends at ...</c>): it mints nothing.
    /// </summary>
    /// <param name="headerDefinition">A header variable every including unit defines (see <see cref="HeaderData"/>).</param>
    private TsNode? MintedGlobal(TsNode decl, string path, TextLines lines, out bool isStatic, out bool condExtern, out bool headerDefinition)
    {
        isStatic = false;
        condExtern = false;
        headerDefinition = false;
        if (Up(decl) is not { Type: "declaration" } declaration || declaration.HasError) return null;
        var storage = NodeKids.All(declaration).Where(c => c.Type == "storage_class_specifier").Select(c => c.Text).ToList();
        if (storage.Contains("extern") && decl.Type != "init_declarator") return null;
        isStatic = storage.Contains("static");
        headerDefinition = !isStatic && !IsTranslationUnit(path) && HeaderDefines(declaration, decl, storage, lines, out condExtern);
        if (!HasArrayDeclarator(decl) && (isStatic || (!IsTranslationUnit(path) && !headerDefinition)))
            return null;
        return GlobalName(decl) is { IsMissing: false, Text.Length: > 0 } node ? node : null;
    }

    private static readonly Regex LeadingWord = new(@"^\s*([A-Za-z_]\w*)", RegexOptions.Compiled);

    /// <summary>A header scalar that is a definition in every unit including it: initialized and not extern, or
    /// introduced by an EXTERN-style macro (see <see cref="HeaderData"/>). C++ <c>const</c>/<c>constexpr</c>/<c>inline</c>
    /// variables and template members are each unit's own (or merged), so not.</summary>
    private bool HeaderDefines(TsNode declaration, TsNode decl, List<string> storage, TextLines lines, out bool condExtern)
    {
        condExtern = false;
        if (storage.Contains("extern") || storage.Contains("inline") || Up(declaration)?.Type == "template_declaration") return false;
        if (!_cGrammar && NodeKids.All(declaration).Any(c => c.Type is "type_qualifier" && c.Text is "const" or "constexpr" or "constinit")) return false;
        var row = declaration.StartPosition.Row;
        if (_condExternMacros.Count > 0 && row < lines.Length && LeadingWord.Match(lines[row]) is { Success: true } w
            && _condExternMacros.Contains(w.Groups[1].Value))
            return condExtern = true;
        return decl.Type == "init_declarator";
    }

    /// <summary>
    /// A variable a header DEFINES (<c>int g = 1;</c>, or <c>EXTERN int g;</c> with EXTERN empty in one unit) is defined
    /// in the translation units that include it, not in the header: keeping the header alone links nothing. Each such
    /// node references those units, so a use keeps one that compiles it. For the EXTERN idiom only the units that
    /// define a flag the #if around the empty EXTERN tests (by #define or -D) are linked; when none does, all are
    /// (sound). Skipped when a translation unit defines the name itself with external linkage.
    /// </summary>
    private void HeaderData(CodeGraph graph, Dictionary<string, NodeId> fileNodeByPath,
                            Dictionary<string, List<NodeId>> globalsByName)
    {
        if (_headerData.Count == 0) return;
        var includers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var n in graph.Nodes)
            if (n.Kind == NodeKind.File)
                foreach (var e in graph.OutEdges(n.Id))
                    if (e.Kind == EdgeKind.Includes)
                    {
                        var h = graph.GetNode(e.To).Name;
                        if (!includers.TryGetValue(h, out var l)) includers[h] = l = new List<string>();
                        l.Add(n.Name);
                    }
        var unitsOf = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string> Units(string header)
        {
            if (unitsOf.TryGetValue(header, out var have)) return have;
            var units = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal) { header };
            var work = new Queue<string>();
            work.Enqueue(header);
            while (work.Count > 0)
                foreach (var f in includers.GetValueOrDefault(work.Dequeue()) ?? new List<string>())
                {
                    if (!seen.Add(f)) continue;
                    if (IsTranslationUnit(f)) units.Add(f);
                    else work.Enqueue(f);
                }
            units.Sort(StringComparer.Ordinal);
            return unitsOf[header] = units;
        }
        foreach (var (id, header, condExtern) in _headerData)
        {
            var name = graph.GetNode(id).Name;
            // A unit that defines it itself, with external linkage (a same-named static elsewhere is another variable).
            if (globalsByName.TryGetValue(name, out var defs)
                && defs.Any(d => graph.GetNode(d) is { FilePath: { } p } dn && IsTranslationUnit(p) && (dn.Flags & NodeFlags.FileLocal) == 0))
                continue;
            var units = Units(header);
            if (condExtern && units.Where(_definesExternFlag.Contains).ToList() is { Count: > 0 } off) units = off;
            foreach (var u in units)
                if (fileNodeByPath.TryGetValue(u, out var un)) graph.AddEdge(id, un, EdgeKind.References);
        }
    }

    /// <summary>A declaration whose type specifier has a body and a tag other code can name: <c>struct cfg { int a; } g;</c>,
    /// <c>enum m {A} g;</c>. An anonymous one (<c>static const struct { ... } cmds[]</c>) is nameable nowhere else.</summary>
    private static bool DefinesType(TsNode declaration)
        => declaration.GetChildForField("type") is { Type: "struct_specifier" or "union_specifier" or "enum_specifier" or "class_specifier" } t
           && t.GetChildForField("body") is not null && t.GetChildForField("name") is not null;

    /// <summary>A C++ variable whose construction can run code: one whose initializer calls a function (not a macro),
    /// or an object of a non-builtin type (not through a pointer) that isn't brace-initialized — a table of aggregates
    /// (<c>Entry t[] = {{...}}</c>) runs nothing.</summary>
    private bool CppObject(TsNode declaration, TsNode decl, string path) =>
        StartupClass(declaration, decl, path, out var braced) is not null && !braced;

    /// <summary>
    /// Can initializing this C++ namespace-scope object run code at start-up? Null: no. "": its initializer calls
    /// something (a function, <c>new</c>, a lambda). Otherwise the class whose constructor would run
    /// (<c>Registrar r("x");</c>, <c>Registrar r{"x"};</c>, <c>static Registrar r;</c>) — "?" when the type has no
    /// readable name. <paramref name="braced"/>: the initializer is a brace list, which runs code only when the
    /// class has a constructor (an aggregate's doesn't).
    /// </summary>
    private string? StartupClass(TsNode declaration, TsNode decl, string path, out bool braced)
    {
        braced = false;
        if (_cGrammar || path.EndsWith(".c", StringComparison.OrdinalIgnoreCase)) return null;
        if (decl.Type != "init_declarator" && NodeKids.All(declaration).Any(c => c.Type == "storage_class_specifier" && c.Text == "extern"))
            return null;
        var value = decl.Type == "init_declarator" ? decl.GetChildForField("value") : null;
        if (value is not null && HasCall(value)) return "";
        var type = declaration.GetChildForField("type");
        if (type?.Type is "primitive_type" or "sized_type_specifier" or "enum_specifier") return null;
        for (var d = decl; d is not null; d = d.GetChildForField("declarator"))
            if (d.Type is "pointer_declarator" or "reference_declarator" or "function_declarator") return null;
        if (value?.Type == "compound_literal_expression") type = value.GetChildForField("type");   // auto r = T{...};
        braced = value?.Type == "initializer_list";
        return ClassName(type) ?? "?";
    }

    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex VirtualHead = new(@"\bvirtual\b[^;{}()]*?\b(?<name>[A-Za-z_]\w*)\s*\(", RegexOptions.Compiled);
    private static readonly Regex OverrideTail = new(
        @"\b(?<name>[A-Za-z_]\w*)\s*\((?:[^;{}()]|\([^;{}()]*\))*\)\s*(?:const\s*)?(?:volatile\s*)?(?:&&?\s*)?(?:noexcept\s*(?:\([^()]*\)\s*)?)?(?:override|final)\b",
        RegexOptions.Compiled);
    private static readonly Regex DefaultedOutOfLine = new(
        @"(?<!\w)(?<cls>[A-Za-z_]\w*)\s*::\s*(?<tilde>~\s*)?\k<cls>\s*\([^;{}()]*\)\s*(?:noexcept\s*)?=\s*default\s*;",
        RegexOptions.Compiled);
    private static readonly Regex OperatorSymbol = new(@"^operator\s*(?=[^\w\s])", RegexOptions.Compiled);

    /// <summary>The node name of an operator, conversion or destructor definition: <c>operator+</c>,
    /// <c>operator new</c>, <c>operator double</c>, <c>~Vec</c>.</summary>
    private static string OperatorName(TsNode n) => n.Type switch
    {
        "operator_cast" => "operator " + Spaces.Replace(n.GetChildForField("type")?.Text ?? "", " "),
        "destructor_name" => Spaces.Replace(n.Text, ""),
        _ => OperatorSymbol.Replace(Spaces.Replace(n.Text, " "), "operator"),
    };

    /// <summary>
    /// The classes whose objects run an operator, conversion or destructor without naming it: the destructor's
    /// class, the class it is a member of (qualified out of line, or defined in the class body), or for a free
    /// operator each parameter's class. Empty: no class at all (a replacement <c>operator new</c>).
    /// </summary>
    private static List<string> OperatorClasses(TsNode nameNode)
    {
        var classes = new List<string>();
        if (nameNode.Type == "destructor_name")
        {
            classes.Add(Spaces.Replace(nameNode.Text, "").TrimStart('~'));
            return classes;
        }
        if (MemberOf(nameNode, out var qualified) is { } owner) classes.Add(owner);
        else if (!qualified && Up(nameNode) is { Type: "function_declarator" } fd && fd.GetChildForField("parameters") is { } ps)
            foreach (var param in NodeKids.Named(ps))
                if (ClassName(param.GetChildForField("type")) is { } c && !classes.Contains(c)) classes.Add(c);
        return classes;
    }

    /// <summary>The class a function definition belongs to: the scope it is qualified with out of line
    /// (<c>Vec::norm</c>), or the class whose body it is defined in. Null for a free function.</summary>
    private static string? MemberOf(TsNode nameNode, out bool qualified)
    {
        qualified = false;
        if (Up(nameNode) is { Type: "qualified_identifier" } q && q.GetChildForField("scope") is { } scope)
        {
            qualified = true;
            return (scope.Type == "template_type" ? scope.GetChildForField("name")?.Text : scope.Text) is { Length: > 0 } s ? s : null;
        }
        for (var (p, i) = (Up(nameNode), 0); p is not null && i < 8; p = Up(p), i++)
        {
            if (p.Type is "class_specifier" or "struct_specifier" or "union_specifier")
                return p.GetChildForField("name") is { } cn ? ClassName(cn) ?? cn.Text : null;
            if (p.Type is "translation_unit" or "declaration_list" or "compound_statement") break;
        }
        return null;
    }

    /// <summary>The last name of a type: <c>Registrar</c>, <c>ns::Registrar</c> and <c>Registry&lt;int&gt;</c> name a class.</summary>
    private static string? ClassName(TsNode? type)
    {
        for (var i = 0; i < 8 && type is not null; i++)
            switch (type.Type)
            {
                case "type_identifier": return type.Text;
                case "qualified_identifier" or "template_type": type = type.GetChildForField("name"); break;
                default: return null;
            }
        return null;
    }

    /// <summary>A call, <c>new</c> or lambda anywhere in an initializer; a function-like macro whose body calls nothing
    /// (<c>BIT(1)</c>) isn't one.
    /// Iterative and bounded: a generated initializer can nest tens of thousands of levels deep, and past the budget
    /// the answer is yes (keep).</summary>
    private bool HasCall(TsNode n)
    {
        var stack = new Stack<TsNode>();
        stack.Push(n);
        for (var budget = 200_000; stack.Count > 0; budget--)
        {
            if (budget == 0) return true;
            var c = stack.Pop();
            if (c.Type is "new_expression" or "lambda_expression") return true;
            if (c.Type == "call_expression"
                && !(c.GetChildForField("function") is { Type: "identifier" } f && _callFreeMacros.Contains(f.Text)))
                return true;
            foreach (var k in NodeKids.Named(c)) stack.Push(k);
        }
        return false;
    }

    /// <summary>Does the declarator declare an array (<c>int t[4]</c>, <c>const char *names[] = {...}</c>)?</summary>
    private static bool HasArrayDeclarator(TsNode declarator)
    {
        var d = declarator;
        for (var i = 0; i < 12 && d is not null; i++)
        {
            if (d.Type == "array_declarator") return true;
            if (d.Type is "identifier" or "function_declarator") return false;
            d = d.Type == "parenthesized_declarator" ? NodeKids.Named(d).FirstOrDefault(c => c.Type != "comment")
                : d.GetChildForField("declarator") ?? NodeKids.Named(d).LastOrDefault();
        }
        return false;
    }

    /// <summary>The name a declaration's declarator defines when it is a variable (through initializers, pointers,
    /// arrays, parentheses and function-pointer declarators), or null for a prototype or anything unnamed.</summary>
    private static TsNode? GlobalName(TsNode declarator)
    {
        var d = declarator;
        for (var i = 0; i < 12 && d is not null; i++)
            switch (d.Type)
            {
                case "identifier": return d;
                case "qualified_identifier": return d.GetChildForField("name") is { Type: "identifier" } q ? q : null;
                case "init_declarator" or "array_declarator" or "attributed_declarator":
                    d = d.GetChildForField("declarator"); break;
                case "pointer_declarator" or "reference_declarator":
                    d = d.GetChildForField("declarator") ?? NodeKids.Named(d).LastOrDefault(); break;
                case "parenthesized_declarator":
                    d = NodeKids.Named(d).FirstOrDefault(c => c.Type != "comment"); break;
                case "function_declarator":
                    // `int (*hook)(int)` is a pointer variable; `int f(void)` and `int (f)(void)` are prototypes.
                    var inner = d.GetChildForField("declarator");
                    if (inner?.Type != "parenthesized_declarator"
                        || NodeKids.Named(inner).FirstOrDefault(c => c.Type != "comment")?.Type is not ("pointer_declarator" or "reference_declarator"))
                        return null;
                    d = inner; break;
                default: return null;
            }
        return null;
    }

    /// <summary>The name node of a declaration whose declarator is a function declarator, or null.</summary>
    private static TsNode? HeadName(TsNode declaration)
    {
        var d = declaration.GetChildForField("declarator");
        for (var i = 0; i < 8 && d is not null; i++)
        {
            if (d.Type == "function_declarator")
            {
                var name = d.GetChildForField("declarator");
                if (name?.Type == "parenthesized_declarator") name = NodeKids.Named(name).FirstOrDefault();
                if (name?.Type == "qualified_identifier") name = name.GetChildForField("name");
                return name?.Type is "identifier" or "field_identifier" ? name : null;
            }
            d = d.Type is "pointer_declarator" or "reference_declarator" ? d.GetChildForField("declarator") ?? NodeKids.Named(d).LastOrDefault() : null;
        }
        return null;
    }

    /// <summary>
    /// The text tree-sitter is given for a file: every parse-only, line-preserving rewrite. Spans, the dead-line map and
    /// the emitter all read the ORIGINAL text. <paramref name="blanked"/> is text removed for parsing whose names must
    /// still count as the file's uses; <paramref name="bareKAndR"/> are K&amp;R heads defined without a removable body.
    /// </summary>
    private string PrepareParseText(string path, string text, out List<(string Name, int Line, int EndLine)>? bareKAndR,
                                    out string blanked)
    {
        // Expand scope-opening macros, so a file that opens its namespace with `FMT_BEGIN_NAMESPACE` is structured
        // correctly and its functions are captured.
        var parseText = ExpandScopeMacros(Digraphs.Rewrite(CodeCarver.Core.Preprocess.PreprocessorScanner.BlankAlwaysDead(text)));
        parseText = UnwrapNames(parseText);
        bareKAndR = null;
        var cut = "";
        if (_cGrammar || path.EndsWith(".c", StringComparison.OrdinalIgnoreCase))
        {
            parseText = ImplicitInt.Rewrite(parseText, _funcLikeMacroNames.Contains, out _, out bareKAndR);
            // A mixed C/C++ tree reads .c files with the C++ grammar, which rejects K&R parameter lists.
            if (!_cGrammar) parseText = ImplicitInt.KAndRToPrototype(parseText, out _);
            // Heads the C grammar can't read (`int WINAPI f(void)`, AUTOSAR `FUNC(void, X) f(...)`, a #pragma before
            // the body).
            parseText = HeadNormalizer.Normalize(parseText, out cut);
        }
        // Alternative parameter sets (#if/#else inside a parameter list) parsed as the first one.
        parseText = ParamListConditionals.Blank(parseText, initializers: !_cGrammar, out var branches);
        parseText = NumberRuns.Blank(parseText);
        blanked = cut.Length == 0 ? branches : branches.Length == 0 ? cut : cut + "\n" + branches;
        return parseText;
    }

    /// <summary>
    /// Why a definition the link check found never became a graph node: fixed shape names, source-free, so a remote
    /// evaluation can report them as counts. <paramref name="line"/> is the 1-based line of the name in
    /// <paramref name="text"/>. Text features describe the head; parser features say what tree-sitter made of the
    /// name after the same parse-only rewrites the carve applied.
    /// </summary>
    public IReadOnlyList<string> DiagnoseDefinition(string path, string text, int line, string name)
    {
        var shapes = new List<string>();
        if (_unparsed.Contains(path)) { shapes.Add("fileNotParsed"); return shapes; }   // nothing the parser did applies
        if (_funcLikeMacroNames.Contains(name)) shapes.Add("nameIsAFunctionLikeMacro");
        shapes.AddRange(DefinitionHead.TextShapes(text, line, name));

        text = SourceText.Normalize(text);
        var parseText = PrepareParseText(path, text, out var bare, out _);
        if (bare is not null && bare.Any(b => b.Name == name && b.Line == line)) shapes.Add("bareKAndRHead");
        using var parser = new Parser(_lang);
        using var tree = parser.Parse(parseText);
        if (tree is null) { shapes.Add("parseFailed"); return shapes; }
        TsNode? hit = null;
        var row = line - 1;
        void Find(TsNode n)
        {
            if (hit is not null || n.StartPosition.Row > row || n.EndPosition.Row < row) return;
            if (n.StartPosition.Row == row && n.Text == name && n.Type is "identifier" or "type_identifier" or "field_identifier")
            {
                hit = n;
                return;
            }
            foreach (var c in n.Children) Find(c);
        }
        Find(tree.RootNode);
        if (hit is null) { shapes.Add("parserSawNoName"); return shapes; }
        if (hit.Type == "type_identifier") shapes.Add("nameReadAsType");
        var inError = false; var inDef = false; var inDecl = false; var inBody = false;
        var errorStart = int.MaxValue;
        for (var a = hit.Parent; a is not null; a = a.Parent)
        {
            switch (a.Type)
            {
                case "ERROR": inError = true; errorStart = Math.Min(errorStart, a.StartPosition.Row); break;
                case "function_definition": inDef = true; break;
                case "declaration": if (!inDef) inDecl = true; break;
                case "compound_statement": if (!inDef) inBody = true; break;
            }
        }
        if (inError) shapes.Add("insideParseError");
        // The error began well above this head: code before it (not the head) broke the parse and swallowed it.
        if (inError && errorStart < row - 2) shapes.Add("parseErrorStartsAbove");
        if (inBody) shapes.Add("insideABody");
        if (inDecl) shapes.Add("parsedAsDeclaration");
        if (inDef && !inError && !inBody && hit.Type != "type_identifier") shapes.Add("parsedAsDefinitionButRejected");
        // Otherwise: the grammar node the name ended up in (a fixed tree-sitter node name, so still source-free).
        if (!inError && !inBody && !inDecl && !inDef && hit.Parent is { } parent) shapes.Add("parsedAs_" + parent.Type);
        return shapes;
    }

    /// <summary>A .c/.cc/.cpp/.cxx/.c++ source file — a translation unit we must always parse.</summary>
    /// <summary>For each 1-based line, whether an #if/#ifdef/#ifndef block surrounds it.</summary>
    internal static bool[] ConditionalLines(string text)
    {
        var lines = text.Split('\n');
        var inside = new bool[lines.Length + 2];
        var depth = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            if (ConditionalLine.Match(lines[i]) is { Success: true } c)
            {
                var d = c.Groups[1].Value;
                if (d.StartsWith("if", StringComparison.Ordinal)) depth++;
                else if (d == "endif") depth = Math.Max(0, depth - 1);
            }
            inside[i + 1] = depth > 0;
        }
        return inside;
    }

    private static bool IsTranslationUnit(string path)
    {
        var dot = path.LastIndexOf('.');
        if (dot < 0) return false;
        var ext = path[dot..];
        return ext.Equals(".c", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".cc", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".cpp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".cxx", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".c++", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A line of only numeric/char literals + separators (no identifier, no <c>;</c>).</summary>
    private static bool IsDataLine(ReadOnlySpan<char> line)
    {
        var sawDigit = false;
        foreach (var c in line)
        {
            if (char.IsAsciiDigit(c)) { sawDigit = true; continue; }
            if (char.IsAsciiLetter(c))
            {
                if ("abcdefABCDEFxXuUlL".IndexOf(c) < 0) return false; // a real identifier char => not data
                continue;
            }
            if (c is ' ' or '\t' or ',' or '.' or '+' or '-' or '|' or '&' or '(' or ')'
                  or '<' or '>' or '{' or '}' or '\'' or '"' or '\\' or '~' or '^' or '*') continue;
            return false; // a `;`, `=`, `:` etc. — declaration/statement structure, not a bare data list
        }
        return sawDigit;
    }

    private static void ResolveUse(CodeGraph graph, NodeId from, string name,
                                   Dictionary<string, List<NodeId>> functionsByName,
                                   Dictionary<string, List<NodeId>> macrosByName,
                                   Dictionary<string, List<NodeId>> globalsByName,
                                   EdgeKind functionEdge, Func<NodeId, NodeId, bool>? visible = null,
                                   Func<NodeId, NodeId, bool>? shadows = null)
    {
        // The use's own file has a static of the name that no #if surrounds: the use is that one and no other.
        if (shadows is not null)
        {
            // A plain loop: this runs for every use, and almost none has a static of its name in its own file.
            List<NodeId>? own = null;
            if (functionsByName.TryGetValue(name, out var f1))
                foreach (var t in f1) if (shadows(from, t)) (own ??= new()).Add(t);
            if (globalsByName.TryGetValue(name, out var g1))
                foreach (var t in g1) if (shadows(from, t)) (own ??= new()).Add(t);
            if (own is not null)
            {
                foreach (var target in own)
                {
                    var fn = graph.GetNode(target).Kind == NodeKind.Function;
                    graph.AddEdge(from, target, fn ? functionEdge : EdgeKind.References);
                    if (fn && functionEdge == EdgeKind.AddressTaken) graph.AddFlag(target, NodeFlags.AddressTaken);
                }
                if (macrosByName.TryGetValue(name, out var m1))
                    foreach (var target in m1) graph.AddEdge(from, target, EdgeKind.Expands);
                return;
            }
        }
        // Link the name to EVERY kind that defines it. One tree holds many targets/configurations, so a name
        // can be a function in one place and a macro or a global in another; picking the first kind found
        // dropped the others (review N1).
        if (functionsByName.TryGetValue(name, out var fns))
        {
            foreach (var target in fns)
            {
                if (visible is not null && !visible(from, target)) continue;
                graph.AddEdge(from, target, functionEdge);
                if (functionEdge == EdgeKind.AddressTaken)
                    graph.AddFlag(target, NodeFlags.AddressTaken);
            }
        }
        if (macrosByName.TryGetValue(name, out var macros))
        {
            foreach (var target in macros)
                graph.AddEdge(from, target, EdgeKind.Expands);
        }
        if (globalsByName.TryGetValue(name, out var globals))
        {
            foreach (var target in globals)
                if (visible is null || visible(from, target))
                    graph.AddEdge(from, target, EdgeKind.References);
        }
    }

    /// <summary>
    /// What one file adds to the graph, built on a worker thread apart from every other file: its own small graph (with
    /// the nodes of the files it names), its names, its uses, and what it records outside the graph. Merged into the
    /// run's graph in file order (<see cref="MergeFile"/>), so ids and every list come out as a one-file-at-a-time
    /// parse made them.
    /// </summary>
    /// <summary>The parses of every front-end in the process share one memory budget.</summary>
    private static readonly Lazy<ParseMemory> s_parseMemory = new(ParseMemory.ForMachine);

    private sealed class FileWork
    {
        // This file's share of the parse memory; handed to the parse thread when the parse outlives its budget.
        public ParseMemory.Lease? Lease;
        public bool LeaseHandedOff;
        public readonly CodeGraph Graph = new();
        public readonly Dictionary<string, List<NodeId>> Functions = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<NodeId>> Macros = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<NodeId>> Globals = new(StringComparer.Ordinal);
        public readonly UseList Calls, Refs, MacroRefs;
        public readonly List<(NodeId Macro, PasteKind Kind, string Frag)> Pastes = new();
        public readonly HashSet<string> KeepNames = new(StringComparer.Ordinal);
        public readonly List<(string Name, string Path)> KeepAt = new();
        public readonly List<string> Warnings = new();
        public readonly List<string> ForceKeeps = new();
        public readonly List<NodeId> FileLocal = new();
        public readonly List<NodeId> Shadowing = new();
        public readonly List<(NodeId Id, string Header, bool CondExtern)> HeaderData = new();
        public readonly List<(NodeId Id, string Class)> StartupObjects = new();
        public readonly List<(NodeId Id, string Class)> Companions = new();
        public readonly List<(NodeId Id, string Class)> Methods = new();
        public readonly HashSet<string> VirtualNames = new(StringComparer.Ordinal);
        public readonly List<(NodeId File, string Macro, List<string> Names)> WordInvocations = new();
        public bool DefinesExternFlag, Unparsed;
        public int? BudgetSymbols;
        public long TPrep, TParse, TScan, TRead, Ms;
        public readonly long[] Pass = new long[PassNames.Length];
        public long Mark;
        /// <summary>Adds the time since the last mark to pass k.</summary>
        public void Lap(int k) { var now = System.Diagnostics.Stopwatch.GetTimestamp(); Pass[k] += now - Mark; Mark = now; }
        public int ErrorFiles, Recovered, Length;
        // A split file's pieces, merged in order before this one's own work (see ParseSplit).
        public FileWork[]? Parts;

        public FileWork()
        {
            var pool = new CodeCarver.Core.Util.NamePool();
            Calls = new UseList(pool); Refs = new UseList(pool); MacroRefs = new UseList(pool);
        }

        /// <summary>A file's node in this file's graph (the merge finds it again in the run's graph by its path).</summary>
        public NodeId FileNode(string path) => Graph.GetOrAddNode(NodeKind.File, path);
    }

    /// <summary>Read and process one file into its own <see cref="FileWork"/>. Safe to run for many files at once: it
    /// writes nothing shared.</summary>
    private FileWork ParseOne(string path, Func<string, string> read, Dictionary<string, NodeId> fileNodeByPath,
                              Dictionary<string, List<string>> pathsByBasename, MacroTable? defines, bool closedWorldDefines)
    {
        var w = new FileWork();
        var tr = System.Diagnostics.Stopwatch.GetTimestamp();
        var text = read(path);
        w.TRead = System.Diagnostics.Stopwatch.GetTimestamp() - tr;
        w.Length = text.Length;
        if (text.Length == 0) return w; // oversized/empty file: File node already registered; nothing to parse
        var fsw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // Per-file #ifdef config: when a build log supplies per-TU defines, PerFileDefines yields the
            // set consistent for THIS file (a macro defined in only SOME of a file's compile commands is
            // omitted -> UNKNOWN -> both branches kept, sound). Falls back to the global `defines` when no
            // per-file table exists (no build log, or a file absent from it).
            var fileDefines = PerFileDefines?.Invoke(path) ?? defines;
            w.Mark = System.Diagnostics.Stopwatch.GetTimestamp();
            // The file's share of the parse memory first, split or not, so the biggest files, started first, get theirs
            // first: one waiting for most of the budget never gets it while smaller ones keep coming.
            w.Lease = s_parseMemory.Value.Acquire(text.Length);
            fsw.Restart();   // a file's time is its own work; the wait for memory is counted in memoryWait
            var split = text.Length >= SplitMinChars ? SplitInput(w, path, text) : null;
            if (split is not null) ParseSplit(w, path, split, fileNodeByPath, pathsByBasename, fileDefines, closedWorldDefines);
            else
            {
                try { ProcessFile(w, path, text, fileNodeByPath, pathsByBasename, fileDefines, closedWorldDefines); }
                finally { t_parents = null; }
            }
            w.Mark = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var n in ScanKeepAttributes(text)) { w.KeepNames.Add(n); if (IsTranslationUnit(path)) w.KeepAt.Add((n, path)); }
            foreach (var n in ScanToolchainKeeps(text)) { w.KeepNames.Add(n); if (IsTranslationUnit(path)) w.KeepAt.Add((n, path)); }
            if (_keepMacroUse is not null && fileNodeByPath.ContainsKey(path))
                ScanKeepMacroUses(w, text, w.FileNode(path));
            w.Lap(17);
        }
        catch (Exception ex)   // never let one pathological file sink a whole-repo carve
        {
            w.Warnings.Add($"{path}: extraction failed ({ex.GetType().Name}: {ex.Message}) — kept whole, not carved");
            w.ForceKeeps.Add(path);
            if (fileNodeByPath.ContainsKey(path)) KeptWholeRefs(w, path, text, w.FileNode(path), w.Refs);
        }
        finally { if (!w.LeaseHandedOff) w.Lease?.Release(); }
        w.Ms = fsw.ElapsedMilliseconds;
        return w;
    }

    /// <summary>Add one file's work to the run's graph and lists, in the order a one-file-at-a-time parse added it: its
    /// nodes in the order it made them (new ids follow on from the files before it), each node's edges in order, its
    /// names and uses in order.</summary>
    private void MergeFile(string path, FileWork w, CodeGraph graph,
                           Dictionary<string, List<NodeId>> functionsByName,
                           Dictionary<string, List<NodeId>> macrosByName,
                           Dictionary<string, List<NodeId>> globalsByName,
                           UseList pendingCalls, UseList pendingRefs, UseList pendingMacroRefs,
                           List<(NodeId Macro, PasteKind Kind, string Frag)> pendingPastes,
                           HashSet<string> keepNames, List<(string Name, string Path)> keepAt)
    {
        if (w.Parts is { } parts)
        {
            foreach (var part in parts)
                MergeFile(path, part, graph, functionsByName, macrosByName, globalsByName, pendingCalls, pendingRefs,
                          pendingMacroRefs, pendingPastes, keepNames, keepAt);
            _filesSplit++; _splitPieces += parts.Length;
        }
        var local = w.Graph;
        var map = new NodeId[local.NodeCount];
        foreach (var n in local.Nodes) map[n.Id.Value] = graph.GetOrAddNode(n.Kind, n.Name, n.File, n.Span, n.Flags);
        foreach (var n in local.Nodes)
            foreach (var e in local.OutEdges(n.Id))
                graph.AddEdge(map[n.Id.Value], map[e.To.Value], e.Kind);
        NodeId M(NodeId id) => map[id.Value];
        void Names(Dictionary<string, List<NodeId>> from, Dictionary<string, List<NodeId>> to)
        {
            foreach (var (name, ids) in from)
                foreach (var id in ids) Add(to, name, M(id));
        }
        Names(w.Functions, functionsByName);
        Names(w.Macros, macrosByName);
        Names(w.Globals, globalsByName);
        foreach (var (from, name) in w.Calls) pendingCalls.Add(M(from), name);
        foreach (var (from, name) in w.Refs) pendingRefs.Add(M(from), name);
        foreach (var (from, name) in w.MacroRefs) pendingMacroRefs.Add(M(from), name);
        foreach (var (macro, kind, frag) in w.Pastes) pendingPastes.Add((M(macro), kind, frag));
        keepNames.UnionWith(w.KeepNames);
        keepAt.AddRange(w.KeepAt);
        _warnings.AddRange(w.Warnings);
        foreach (var p in w.ForceKeeps) ForceKeep(p);
        foreach (var id in w.FileLocal) _fileLocal.Add(M(id));
        foreach (var id in w.Shadowing) _shadowing.Add(M(id));
        foreach (var (id, header, condExtern) in w.HeaderData) _headerData.Add((M(id), header, condExtern));
        foreach (var (id, cls) in w.StartupObjects) _startupObjects.Add((M(id), cls));
        foreach (var (id, cls) in w.Companions) _companions.Add((M(id), cls));
        foreach (var (id, cls) in w.Methods) _methods.Add((M(id), cls));
        _virtualNames.UnionWith(w.VirtualNames);
        foreach (var (file, macro, names) in w.WordInvocations) _wordInvocations.Add((M(file), macro, names));
        if (w.DefinesExternFlag) _definesExternFlag.Add(path);
        if (w.Unparsed) _unparsed.Add(path);
        if (w.BudgetSymbols is { } symbols) _symbolBudgetKeptWhole.Add((path, symbols));
        _tPrep += w.TPrep; _tParse += w.TParse; _tScan += w.TScan;
        for (var k = 0; k < PassNames.Length; k++) _tPass[k] += w.Pass[k];
        _errorFiles += w.ErrorFiles; _recoveredByScan += w.Recovered;
    }

    /// <summary>A split file's text, made once for all its pieces: <see cref="Text"/> normalized, its parse text, and
    /// where each piece starts (its first line, 0-based, and that line's offset in each text).</summary>
    private sealed record SplitText(string Text, string ParseText, List<(string Name, int Line, int EndLine)>? BareKAndR,
                                    int[] Lines, int[] TextStarts, int[] ParseStarts);

    /// <summary>What a split file's pieces share: the symbols they would mint between them, and whether one could not
    /// be parsed. Any of those keeps the whole file whole, as the same file parsed in one piece would be.</summary>
    private sealed class SplitState
    {
        public int Symbols;
        public volatile bool Over, TimedOut, Failed;
        public bool Stop => Over || TimedOut || Failed;
    }

    /// <summary>One piece of a split file. Its text is the file's lines before it as empty lines, then its own lines, so
    /// its lines and columns are the file's; what needs the whole file comes from it.</summary>
    private sealed record Piece(string FileText, string ParseText, List<(string Name, int Line, int EndLine)>? BareKAndR,
                                bool[]? Dead, bool[]? Conditional, SplitState State);

    /// <summary>The cuts for parsing a big file in pieces, or null to parse it in one: a data fragment, a file whose
    /// passes need to see its definitions all at once (an asm label, a renamed extern, a C99 inline emitter), C++ with
    /// a raw string, or no place to cut. Adds the time taken to the file's rewrites.</summary>
    private SplitText? SplitInput(FileWork w, string path, string text)
    {
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            text = SourceText.Normalize(text);
            if (!IsTranslationUnit(path) && LooksLikeIncludeFragment(text)) return null;
            if ((text.Contains("asm", StringComparison.Ordinal) && AsmLabelDecl.IsMatch(text))
                || text.Contains("redefine_extname", StringComparison.Ordinal)
                || (_c99InlineFns.Count > 0 && IsTranslationUnit(path) && C99Inline.Emitters(text, _c99InlineFns).Any())
                || (!_cGrammar && text.Contains("R\"", StringComparison.Ordinal)))
                return null;
            // The rewrites cost about as much as a pass: a file with no cut in its own text (a header in an include
            // guard) is not rewritten twice to find none.
            if (SplitLines(text, SplitPieceChars, SplitMaxPieces).Count < 2) return null;
            var parseText = PrepareParseText(path, text, out var bare, out var blanked);
            var cuts = SplitLines(parseText, SplitPieceChars, SplitMaxPieces);
            if (cuts.Count < 2) return null;
            // Rewrites keep lines: a piece's lines are the same in both texts.
            var textStarts = new int[cuts.Count];
            for (int i = 0, line = 0, at = 0; i < cuts.Count; i++)
            {
                for (; line < cuts[i].Line; line++)
                {
                    at = text.IndexOf('\n', at) + 1;
                    if (at == 0) return null;
                }
                textStarts[i] = at;
            }
            if (blanked.Length > 0) IdentifierRefs(blanked, w.FileNode(path), w.Refs, callShapedOnly: false);
            return new SplitText(text, parseText, bare, cuts.Select(c => c.Line).ToArray(), textStarts, cuts.Select(c => c.Offset).ToArray());
        }
        finally { w.TPrep += System.Diagnostics.Stopwatch.GetTimestamp() - t0; }
    }

    /// <summary>
    /// Parse a big file in pieces at once, each on its own thread with its own share of the parse memory, into
    /// <see cref="FileWork.Parts"/>, merged in order: the definitions and uses are those of the file parsed whole, but
    /// each piece's tree is a fraction of the size and lives a fraction of the time. Cuts fall between top-level
    /// definitions (see <see cref="SplitLines"/>); dead lines, the include and template passes read the whole file. A
    /// file over the symbol budget, or with a piece that times out or fails, is kept whole as it would be in one piece.
    /// </summary>
    private void ParseSplit(FileWork w, string path, SplitText s, Dictionary<string, NodeId> fileNodeByPath,
                            Dictionary<string, List<string>> pathsByBasename, MacroTable? defines, bool closedWorldDefines)
    {
        w.Mark = System.Diagnostics.Stopwatch.GetTimestamp();
        var dead = ExactDeadLines?.Invoke(path, s.Text)
                   ?? (defines is null ? null : PreprocessorScanner.DeadLineMap(s.Text, defines, closedWorldDefines));
        var conditional = path.EndsWith(".c", StringComparison.OrdinalIgnoreCase) ? ConditionalLines(s.Text) : null;
        w.Lap(1);
        var state = new SplitState();
        var k = s.Lines.Length;
        var parts = new FileWork[k];
        void Run(int i)
        {
            var part = parts[i] = new FileWork();
            if (state.Stop) return;
            var last = i + 1 < k ? s.Lines[i + 1] : int.MaxValue;   // the 1-based lines (s.Lines[i], last] are this piece's
            var pad = new string('\n', s.Lines[i]);
            var own = (i + 1 < k ? s.TextStarts[i + 1] : s.Text.Length) - s.TextStarts[i];
            var piece = new Piece(s.Text, pad + s.ParseText[s.ParseStarts[i]..(i + 1 < k ? s.ParseStarts[i + 1] : s.ParseText.Length)],
                                  s.BareKAndR?.Where(b => b.Line > s.Lines[i] && b.Line <= last).ToList(), dead, conditional, state);
            // The pieces hold the file's share of the parse memory between them; a piece that times out hands it to its
            // parse, as the whole file's would.
            part.Lease = w.Lease;
            try
            {
                part.Mark = System.Diagnostics.Stopwatch.GetTimestamp();
                ProcessFile(part, path, pad + s.Text.Substring(s.TextStarts[i], own), fileNodeByPath, pathsByBasename,
                            defines, closedWorldDefines, piece);
            }
            finally { t_parents = null; }
        }
        // Each piece past the first on a thread of its own while the parse has one to spare, the rest on this one.
        var tasks = new List<Task>();
        var here = new List<int> { 0 };
        for (var i = 1; i < k; i++)
        {
            var at = i;
            if (_pieceSlots?.Wait(0) == true)
                tasks.Add(Task.Factory.StartNew(() => { try { Run(at); } finally { _pieceSlots.Release(); } }, TaskCreationOptions.LongRunning));
            else here.Add(i);
        }
        Exception? failure = null;
        foreach (var i in here)
            try { Run(i); }
            catch (Exception ex) { failure ??= ex; state.Failed = true; }
        try { Task.WaitAll(tasks.ToArray()); }
        catch (AggregateException ae) { failure ??= ae.InnerExceptions[0]; }
        if (parts.Any(p => p?.LeaseHandedOff == true)) w.LeaseHandedOff = true;
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);

        w.Mark = System.Diagnostics.Stopwatch.GetTimestamp();
        if (state.Stop)
        {
            // Kept whole, as the file in one piece would be: the pieces' work is dropped, their time kept.
            foreach (var p in parts)
            {
                w.TPrep += p.TPrep; w.TParse += p.TParse; w.TScan += p.TScan;
                for (var q = 0; q < PassNames.Length; q++) w.Pass[q] += p.Pass[q];
            }
            if (state.TimedOut || state.Failed)
            {
                w.Warnings.Add(state.TimedOut ? $"{path}: parse exceeded the {ParseBudgetMs} ms budget — kept whole, not carved"
                                              : $"{path}: parse failed — kept whole, not carved");
                if (IsTranslationUnit(path)) w.ForceKeeps.Add(path);
                KeptWholeRefs(w, path, s.Text, w.FileNode(path), w.Refs);
            }
            else
            {
                w.BudgetSymbols = state.Symbols;
                var how = IsTranslationUnit(path) ? "force-rooted, kept whole" : "kept whole via #include-closure";
                w.Warnings.Add($"{path}: would mint {state.Symbols:N0} symbols (> {PerFileSymbolBudget:N0} budget) — {how}, not carved (guards graph-memory blow-up)");
                if (IsTranslationUnit(path)) w.ForceKeeps.Add(path);
                KeptWholeRefs(w, path, s.Text, w.FileNode(path), w.Refs, callShapedOnly: !IsTranslationUnit(path));
            }
            return;
        }
        // One file with parse errors, however many of its pieces have them.
        var errors = parts.Sum(p => p.ErrorFiles);
        foreach (var p in parts) p.ErrorFiles = 0;
        parts[0].ErrorFiles = Math.Min(errors, 1);
        w.Parts = parts;
        TemplateInstancesPass(w, path, s.Text, dead, fileNodeByPath, pathsByBasename, name => parts.Any(p => p.Functions.ContainsKey(name)));
        w.Lap(9);
    }

    /// <summary>
    /// Where a big file can be cut into pieces of about <paramref name="pieceChars"/> (at most
    /// <paramref name="maxPieces"/>) that parse as they do in the whole file: (line, offset) of each piece's first line,
    /// the first piece's (0, 0) included. A cut is at a line start outside any brace, parenthesis, bracket, #if,
    /// comment, literal or continued line, after a `;` or after the `}` of a function body (a `{` after the `)` of a
    /// lower-case name that is no attribute), and not before a line that would go on the construct before it. Not
    /// after a K&amp;R head's parameter declarations: once a top-level `)` is followed by a word, no cut until a `{`.
    /// </summary>
    internal static List<(int Line, int Offset)> SplitLines(string t, int pieceChars, int maxPieces)
    {
        var cuts = new List<(int Line, int Offset)> { (0, 0) };
        var pieces = (int)Math.Min(maxPieces, t.Length / Math.Max(1, pieceChars));
        if (pieces < 2) return cuts;
        var step = t.Length / pieces;
        int braces = 0, parens = 0, pp = 0, line = 0, i = 0, n = t.Length;
        var last = ';';                      // the last significant character outside directives (a word is 'a')
        int wordAt = -1, wordLen = 0, parenAt = -1, parenLen = 0;   // the last word, and the one before a top-level `(`
        bool bodyOpen = false, bodyClose = false, krHead = false, lineStart = true, directive = false;
        var externs = new Stack<bool>();     // per open `{`: an `extern "C" {`, which counts for nothing
        var next = step;
        static bool IsAttribute(ReadOnlySpan<char> w) => w is "__attribute__" or "__attribute" or "__declspec" or "alignas" or "_Alignas"
                                                   or "__asm__" or "__asm" or "asm" or "__align";
        static bool LowerCaseName(ReadOnlySpan<char> w) => w.Length > 0 && w.ContainsAnyInRange('a', 'z') && !IsAttribute(w);
        while (i < n)
        {
            var c = t[i];
            if (c == '\n')
            {
                var continued = i > 0 && (t[i - 1] == '\\' || (t[i - 1] == '\r' && i > 1 && t[i - 2] == '\\'));
                i++; line++;
                lineStart = true;
                if (!continued) directive = false;
                if (i >= next && !continued && braces == 0 && parens == 0 && pp == 0 && !krHead
                    && (last == ';' || (last == '}' && bodyClose)) && n - i >= step / 2 && CutBefore(t, i))
                {
                    cuts.Add((line, i));
                    if (cuts.Count == pieces) break;
                    next = i + step;
                }
                continue;
            }
            if (c is ' ' or '\t' or '\r' or '\f' or '\v') { i++; continue; }
            if (c == '/' && i + 1 < n && t[i + 1] == '/')
            {
                var e = t.IndexOf('\n', i);
                i = e < 0 ? n : e;
                continue;
            }
            if (c == '/' && i + 1 < n && t[i + 1] == '*')
            {
                var e = t.IndexOf("*/", i + 2, StringComparison.Ordinal);
                e = e < 0 ? n : e + 2;
                for (var q = i; q < e; q++) if (t[q] == '\n') line++;
                i = e;
                lineStart = false;
                continue;
            }
            if (lineStart && c == '#')
            {
                lineStart = false;
                directive = true;
                var j = i + 1;
                while (j < n && t[j] is ' ' or '\t') j++;
                var w0 = j;
                while (j < n && char.IsAsciiLetter(t[j])) j++;
                var d = t.AsSpan(w0, j - w0);
                if (d is "if" or "ifdef" or "ifndef") pp++;
                else if (d is "endif" && pp > 0) pp--;
                i = j;
                continue;
            }
            lineStart = false;
            if (c is '"' or '\'')
            {
                var j = i + 1;
                while (j < n && t[j] != c && t[j] != '\n')
                {
                    // a splice inside the literal (the parse text keeps those) is a line too
                    if (t[j] == '\\' && j + 1 < n && (t[j + 1] == '\n' || (t[j + 1] == '\r' && j + 2 < n && t[j + 2] == '\n')))
                    {
                        j += t[j + 1] == '\n' ? 2 : 3;
                        line++;
                        continue;
                    }
                    j += t[j] == '\\' ? 2 : 1;
                }
                i = j < n && t[j] == c ? j + 1 : Math.Min(j, n);
                if (!directive) last = c;
                continue;
            }
            if (directive) { i++; continue; }
            if (char.IsAsciiLetterOrDigit(c) || c == '_')
            {
                var j = i;
                while (j < n && (char.IsAsciiLetterOrDigit(t[j]) || t[j] == '_')) j++;
                if (last == ')' && braces == 0 && parens == 0) krHead = true;
                (wordAt, wordLen) = char.IsAsciiDigit(c) ? (-1, 0) : (i, j - i);
                last = 'a';
                i = j;
                continue;
            }
            switch (c)
            {
                case '{':
                    var isExtern = last == '"' && wordAt >= 0 && t.AsSpan(wordAt, wordLen) is "extern";
                    externs.Push(isExtern);
                    if (!isExtern)
                    {
                        if (braces == 0 && parens == 0) bodyOpen = last == ')' && parenAt >= 0 && LowerCaseName(t.AsSpan(parenAt, parenLen));
                        braces++;
                        krHead = false;
                        last = c;
                    }
                    break;
                case '}':
                    if (externs.Count > 0 && externs.Pop()) break;
                    if (braces > 0) braces--;
                    if (braces == 0) bodyClose = bodyOpen;
                    last = c;
                    break;
                case '(':
                    if (braces == 0 && parens == 0) (parenAt, parenLen) = last == 'a' ? (wordAt, wordLen) : (-1, 0);
                    parens++;
                    last = c;
                    break;
                case '[': parens++; last = c; break;
                case ')': case ']': if (parens > 0) parens--; last = c; break;
                default: last = c; break;
            }
            i++;
        }
        return cuts;
    }

    /// <summary>Whether a cut may go before offset <paramref name="at"/>: the next line does not go on what came before it
    /// (`;`, `,`, `=`, a bracket, a `{`, an attribute, a C++ continuation).</summary>
    private static bool CutBefore(string t, int at)
    {
        while (at < t.Length && char.IsWhiteSpace(t[at])) at++;
        if (at >= t.Length) return false;
        var c = t[at];
        if (c is ';' or ',' or '=' or '[' or ']' or '(' or ')' or '{' or '}' or ':' or '.' or '-' or '?' or '|' or '&' or '+' or '*') return false;
        if (!char.IsAsciiLetter(c) && c != '_') return true;
        var j = at;
        while (j < t.Length && (char.IsAsciiLetterOrDigit(t[j]) || t[j] == '_')) j++;
        return t.AsSpan(at, j - at) is not ("__attribute__" or "__attribute" or "__asm__" or "__asm" or "asm" or "else" or "catch"
                                             or "const" or "volatile" or "noexcept" or "throw" or "override" or "final");
    }

    /// <summary>
    /// Pass 2a: names a template header defines in this translation unit (`#define TNAME red` / `#include "tmpl.h"`
    /// with `int CAT(TNAME, get)(void) { ... }` inside). Each instance is a node at the instantiating line, kept
    /// with the file (removing that #include would remove every instance), so a call to red_get keeps this unit.
    /// The build's function-like -D macros name heads too (`'-DHIDE(n)=hid_##n'`: `int HIDE(den)(void) {`). Reads the
    /// whole file's text; <paramref name="definedElsewhere"/> names the functions a split file's pieces define.
    /// </summary>
    private void TemplateInstancesPass(FileWork w, string path, string text, bool[]? dead, Dictionary<string, NodeId> fileNodeByPath,
                                       Dictionary<string, List<string>> pathsByBasename, Func<string, bool>? definedElsewhere)
    {
        var graph = w.Graph;
        var cmdFnMacros = CodeCarver.Core.Preprocess.CommandLineMacros.AnyFunctionLike(CommandLineMacros);
        // The template's macros may come from any header the unit includes first (a config header), so with a template
        // header in the tree every unit that includes anything is walked.
        if (_read is not null && IsTranslationUnit(path)
            && ((_macroNamedHeaders.Count > 0 && text.Contains("include", StringComparison.Ordinal))
                || (TemplateInstances.HasMacroNamedHead(text) && (text.Contains("define", StringComparison.Ordinal) || cmdFnMacros))))
        {
            string? ReadInclude(string raw)
            {
                var hit = ResolveInclude(path, raw, true, fileNodeByPath);
                if (hit.Count == 0 && pathsByBasename.TryGetValue(BaseName(raw), out var byBase)) hit = byBase;
                var h = hit.FirstOrDefault(_macroNamedHeaders.Contains) ?? hit.FirstOrDefault();
                if (h is null) return null;
                // Same string per header: TemplateInstances reads a header with no template once per unit.
                if (!_includeDirectives.TryGetValue(h, out var t))
                {
                    t = SourceText.Normalize(_read(h));
                    if (!_macroNamedHeaders.Contains(h)) t = TemplateInstances.DirectivesOnly(t);
                    _includeDirectives[h] = t;
                }
                return t;
            }
            foreach (var (name, line) in TemplateInstances.Find(text, ReadInclude, CommandLineMacros))
            {
                if (Keywords.Contains(name) || (dead is not null && line < dead.Length && dead[line])) continue;
                if (w.Functions.ContainsKey(name) || definedElsewhere?.Invoke(name) == true) continue;
                var fileNode = w.FileNode(path);
                var iid = graph.GetOrAddNode(NodeKind.Function, name, path, new SourceSpan(line, line));
                graph.AddEdge(iid, fileNode, EdgeKind.DefinedIn);
                graph.AddEdge(fileNode, iid, EdgeKind.References);
                Add(w.Functions, name, iid);
            }
        }
    }

    private void ProcessFile(FileWork w, string path, string text,
                             Dictionary<string, NodeId> fileNodeByPath,
                             Dictionary<string, List<string>> pathsByBasename,
                             MacroTable? defines,
                             bool closedWorldDefines,
                             Piece? piece = null)
    {
        var graph = w.Graph;
        var functionsByName = w.Functions;
        var macrosByName = w.Macros;
        var globalsByName = w.Globals;
        var pendingCalls = w.Calls;
        var pendingRefs = w.Refs;
        var pendingMacroRefs = w.MacroRefs;
        var pendingPastes = w.Pastes;
        if (piece is null) text = SourceText.Normalize(text);   // trigraphs, names split by a backslash-newline (offsets and lines kept)
        // Finding A: some headers are #include fragments (e.g. a bare byte list pasted inside an array
        // initializer) — valid in context, invalid alone. tree-sitter's error recovery on them is
        // super-linear (a 2.4 MB blob can stall for minutes). Detect the obvious data-fragment shape and
        // keep it whole without parsing; a per-file budget backstops anything the heuristic misses. Either
        // way the file is still kept via #include-closure (its File node is already registered).
        // Gate the fragment heuristic to non-.c files: a header kept-whole is always sound (#include-
        // closure keeps it), but skipping a translation unit would lose its symbols. TUs always parse
        // (the parse budget still backstops a pathological one).
        if (piece is null && !IsTranslationUnit(path) && LooksLikeIncludeFragment(text))
        {
            w.Warnings.Add($"{path}: looks like an #include data fragment (not valid stand-alone C) — kept whole, not carved");
            KeptWholeRefs(w, path, text, w.FileNode(path), pendingRefs);
            return;
        }

        w.Lap(16);
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        // A piece of a split file is given its parse text, made once for the whole file (see ParseSplit).
        string parseText;
        List<(string Name, int Line, int EndLine)>? bareKAndR;
        if (piece is not null) (parseText, bareKAndR) = (piece.ParseText, piece.BareKAndR);
        else
        {
            parseText = PrepareParseText(path, text, out bareKAndR, out var blankedForParse);
            if (blankedForParse.Length > 0) IdentifierRefs(blankedForParse, w.FileNode(path), pendingRefs, callShapedOnly: false);
        }
        var t1 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (piece?.State.Stop == true) return;
        using var tree = ParseWithBudget(w, parseText, path, out var timedOut);
        w.TPrep += t1 - t0; w.TParse += System.Diagnostics.Stopwatch.GetTimestamp() - t1;
        w.Mark = System.Diagnostics.Stopwatch.GetTimestamp();
        if (piece is not null && (timedOut || tree is null))
        {
            // The whole file is kept whole instead (see ParseSplit).
            if (timedOut) piece.State.TimedOut = true; else piece.State.Failed = true;
            return;
        }
        if (timedOut)
        {
            w.Warnings.Add($"{path}: parse exceeded the {ParseBudgetMs} ms budget — kept whole, not carved");
            // Its definitions are unknown, so nothing could reach it: a translation unit must be force-kept like
            // one over the symbol budget, or a call into it finds no definition and the file is dropped.
            if (IsTranslationUnit(path)) w.ForceKeeps.Add(path);
            KeptWholeRefs(w, path, text, w.FileNode(path), pendingRefs);
            return;
        }
        if (tree is null) return;
        var root = tree.RootNode;
        if (text.Length >= ParentFinderMinChars) t_parents = new ParentFinder(root);

        // Shape-agnostic node-explosion backstop: BEFORE minting a single node, count the definitions this
        // file would contribute (functions/macros/types + file-scope globals). A file over PerFileSymbolBudget
        // is kept WHOLE — the eval-#14 ~20 GB cause was one graph node per #define, and this catches ANY
        // generated shape (huge enum / inline-fn / X-macro tables) that slips the #define-density skip, not
        // just #define-dense ones. Sound: a TU is force-rooted (its code stays); a header rides #include-
        // closure — nothing it defines can be dropped. Only files big enough to POSSIBLY exceed the budget are
        // counted (a captured symbol needs >=2 bytes), so the overwhelming majority of small files pay nothing.
        // A piece counts what it would mint and adds it to its file's count; the file is kept whole when that is over the
        // budget (see ParseSplit). Its count is the minted globals' one: the file's total isn't known yet.
        if (piece is not null && PerFileSymbolBudget > 0)
        {
            var lines = new TextLines(text);
            var symbols = CountCaptures(_defs, root) + CountCaptures(_globals, root, c => MintedGlobal(c.Node, path, lines, out _, out _, out _) is not null);
            if (Interlocked.Add(ref piece.State.Symbols, symbols) > PerFileSymbolBudget) piece.State.Over = true;
            if (piece.State.Stop) return;
        }
        else if (PerFileSymbolBudget > 0 && text.Length >= (long)PerFileSymbolBudget * 2)
        {
            // Every global capture counted is an upper bound: under the budget, no need to ask which would be minted
            // (a node and a walk per capture, then done again by the globals pass).
            var defs = CountCaptures(_defs, root);
            var symbols = defs + CountCaptures(_globals, root);
            if (symbols > PerFileSymbolBudget)
            {
                var lines = new TextLines(text);
                symbols = defs + CountCaptures(_globals, root, c => MintedGlobal(c.Node, path, lines, out _, out _, out _) is not null);
            }
            if (symbols > PerFileSymbolBudget)
            {
                w.BudgetSymbols = symbols;
                var how = IsTranslationUnit(path) ? "force-rooted, kept whole" : "kept whole via #include-closure";
                w.Warnings.Add($"{path}: would mint {symbols:N0} symbols (> {PerFileSymbolBudget:N0} budget) — {how}, not carved (guards graph-memory blow-up)");
                if (IsTranslationUnit(path)) w.ForceKeeps.Add(path);
                // A translation unit is emitted whole and compiled: every name counts (a handler table has no '(').
                // A generated header over budget is mostly field/register names: its calls are what can need code.
                KeptWholeRefs(w, path, text, w.FileNode(path), pendingRefs, callShapedOnly: !IsTranslationUnit(path));
                return;
            }
        }
        w.Lap(0);

        // Scope ranges once per file: pass 1b and pass 4 ask "inside a function body?" per capture (see ScopeIndex).
        var scopes = new ScopeIndex(_scopes, root);
        var fileNode = w.FileNode(path);
        var srcLines = new TextLines(text);
        bool[]? conditional = piece?.Conditional;
        // Not in a tree with a parse error: tree-sitter can recover a block-scope static at top level (review F3).
        var treeRecovered = root.HasError;
        bool Shadows(int row) => !treeRecovered && path.EndsWith(".c", StringComparison.OrdinalIgnoreCase)
                                 && (conditional ??= ConditionalLines(text)) is var c && (row >= c.Length || !c[row]);

        // When configured, code in dead #ifdef branches is skipped (config-specific carve). A piece's are the file's.
        var dead = piece is not null ? piece.Dead
                   : ExactDeadLines?.Invoke(path, text)
                     ?? (defines is null ? null : PreprocessorScanner.DeadLineMap(text, defines, closedWorldDefines));
        bool IsDead(TsNode n) => dead is not null && n.StartPosition.Row + 1 is var ln && ln < dead.Length && dead[ln];

        var funcSpans = new List<(int Start, int End, NodeId Id)>();
        var defNamePositions = new HashSet<(int, int)>();
        w.Lap(1);

        // Pass 1: definitions. A "function" capture is any callable (free function or method); anything
        // else that isn't a macro is treated as a type (class/struct/enum/namespace/typedef).
        using (var qc = _defs.Execute(root)) foreach (var cap in qc.Captures)
        {
            var node = cap.Node;
            if (IsDead(node)) continue;
            var isOperator = node.Type is "operator_name" or "destructor_name" or "operator_cast";
            var name = isOperator ? OperatorName(node) : node.Text;
            var row = node.StartPosition.Row + 1;

            if (cap.Name == "function")
            {
                if (Keywords.Contains(name)) continue; // phantom `if`/`while` from mis-parsed #ifdef code
                // Only real definitions (with a body) become function nodes. DefinitionSpan returns
                // null for prototypes and function-pointer declarators, which we skip — capturing
                // those would create bodiless nodes and (worse) leave uncaptured real definitions.
                var span = DefinitionSpan(node);
                if (span is null) continue;
                defNamePositions.Add((node.StartPosition.Row, node.StartPosition.Column));
                var fid = graph.GetOrAddNode(NodeKind.Function, name, path, new SourceSpan(span.Value.Start, span.Value.End));
                graph.AddEdge(fid, fileNode, EdgeKind.DefinedIn);
                Add(functionsByName, name, fid);
                funcSpans.Add((span.Value.Start, span.Value.End, fid));
                if (IsTranslationUnit(path) && IsFileScopeStatic(node))
                {
                    w.FileLocal.Add(fid); graph.AddFlag(fid, NodeFlags.FileLocal);
                    if (Shadows(row)) w.Shadowing.Add(fid);
                }
                // `int CAT(TNAME, get)(void) { ... }`: the real name is computed (see TemplateInstances), so nothing
                // calls this one by name. It stays whenever its file does.
                if (_macroNamedHeaders.Contains(path) || (_funcLikeMacroNames.Contains(name) && ComputedName(node)))
                    graph.AddEdge(fileNode, fid, EdgeKind.References);
                if (isOperator)
                {
                    var classes = OperatorClasses(node);
                    if (classes.Count == 0) graph.AddFlag(fid, NodeFlags.Keep);   // a replacement operator new/delete
                    foreach (var c in classes) w.Companions.Add((fid, c));
                }
                else if (!_cGrammar && MemberOf(node, out _) is { } cls) w.Methods.Add((fid, cls));
            }
            else if (cap.Name == "macro")
            {
                var mid = graph.GetOrAddNode(NodeKind.Macro, name, path, new SourceSpan(row, row));
                graph.AddEdge(mid, fileNode, EdgeKind.DefinedIn);
                Add(macrosByName, name, mid);
                // The #define is read where it stands in the source: copying each one's text made a string per macro.
                var (defFrom, defTo) = Up(node) is { } def ? (def.StartIndex, def.EndIndex) : (0, 0);
                var source = tree.Source;
                foreach (var (start, end) in MacroBodyIdentifiers(source, defFrom, defTo))
                    pendingMacroRefs.Add(mid, source, start, end);
                if (source.AsSpan(defFrom, defTo - defFrom).IndexOf("##", StringComparison.Ordinal) >= 0)   // else no paste
                    foreach (var paste in ExtractMacroPastes(source.Substring(defFrom, defTo - defFrom)))
                        pendingPastes.Add((mid, paste.Kind, paste.Frag));
                foreach (var built in PasteMacros.BodyNames(_pasteTable, name))
                    pendingPastes.Add((mid, PasteKind.Exact, built));
            }
            else // class / struct / enum / namespace / type
            {
                var tid = graph.GetOrAddNode(NodeKind.Type, name, path, new SourceSpan(row, row));
                graph.AddEdge(tid, fileNode, EdgeKind.DefinedIn);
            }
        }
        // Names declared virtual / override / final here, prototypes included (review X3; see _virtualNames).
        if (!_cGrammar && (text.Contains("virtual", StringComparison.Ordinal) || text.Contains("override", StringComparison.Ordinal)
                           || text.Contains("final", StringComparison.Ordinal)))
        {
            foreach (Match m in VirtualHead.Matches(text)) w.VirtualNames.Add(m.Groups["name"].Value);
            foreach (Match m in OverrideTail.Matches(text)) w.VirtualNames.Add(m.Groups["name"].Value);
        }
        // `Shape::~Shape() = default;` out of line parses as an expression, not a definition, yet the compiler defines
        // the destructor here, and with it the class's vtable when it is the first virtual member (review X2).
        if (!_cGrammar && IsTranslationUnit(path) && text.Contains("default", StringComparison.Ordinal))
            foreach (Match m in DefaultedOutOfLine.Matches(text))
            {
                var line = srcLines.LineOf(m.Index);
                if (dead is not null && line < dead.Length && dead[line]) continue;
                var cls = m.Groups["cls"].Value;
                var dtor = m.Groups["tilde"].Success;
                var fid = graph.GetOrAddNode(NodeKind.Function, dtor ? "~" + cls : cls, path, new SourceSpan(line, line + m.Value.Count(c => c == '\n')));
                graph.AddEdge(fid, fileNode, EdgeKind.DefinedIn);
                Add(functionsByName, dtor ? "~" + cls : cls, fid);
                if (dtor) w.Companions.Add((fid, cls));
            }
        w.Lap(2);

        // Pass 1a: a function head split across #if/#else/#endif with the body's '{' after the #endif —
        //   #ifdef VARIANT_SDI / void helper_sdi(int x) / #else / void helper(int x) / #endif / { ... }
        // Neither branch is a definition to tree-sitter (each head is a declaration with a MISSING ';', and the
        // body is a bare top-level compound_statement), so no function was minted and the file was dropped
        // while a call still needed it (work eval, 1.0.159). Every live branch's name is defined by the shared
        // body; they become one unit — same span, linked both ways — so reaching any of them keeps the body.
        foreach (var (names, spanStart, body, clean) in SplitHeadDefinitions(root))
        {
            var live = names.Where(n => !IsDead(n) && !Keywords.Contains(n.Text)).ToList();
            if (live.Count == 0) continue;
            var span = new SourceSpan(spanStart.StartPosition.Row + 1, body.EndPosition.Row + 1);
            var ids = new List<NodeId>();
            foreach (var n in live)
            {
                defNamePositions.Add((n.StartPosition.Row, n.StartPosition.Column));
                var fid = graph.GetOrAddNode(NodeKind.Function, n.Text, path, span);
                graph.AddEdge(fid, fileNode, EdgeKind.DefinedIn);
                Add(functionsByName, n.Text, fid);
                ids.Add(fid);
            }
            foreach (var a in ids)
                foreach (var b in ids)
                    if (a != b) graph.AddEdge(a, b, EdgeKind.Calls);
            if (clean)
                funcSpans.Add((span.StartLine, span.EndLine, ids[0]));
            else
                // The #if block holds more than the heads: removing the span would take that with it. Keep the
                // construct with its file instead (its body's calls are already attributed to the file).
                foreach (var id in ids) graph.AddEdge(fileNode, id, EdgeKind.References);
        }

        // Pass 1b': K&R definitions with bare, undeclared parameters straight into the body — `add(a, b) { ... }`
        // (work eval, 1.0.162). The same text could be a macro-headed body from a header outside the tree, so the
        // name is defined but the body is not made removable: the node is kept with its file (its calls are already
        // the file's). A real one keeps its file when called; a misread macro head only adds an unused name.
        // (Found by the implicit-int scan above; ExpandScopeMacros keeps lines, so they are the original text's.)
        if (bareKAndR is not null)
            foreach (var (name, line, endLine) in bareKAndR)
            {
                if (Keywords.Contains(name) || (dead is not null && line < dead.Length && dead[line])) continue;
                if (functionsByName.TryGetValue(name, out var have) && have.Any(h => graph.GetNode(h).FilePath == path)) continue;
                var fid = graph.GetOrAddNode(NodeKind.Function, name, path, new SourceSpan(line, endLine));
                graph.AddEdge(fid, fileNode, EdgeKind.DefinedIn);
                graph.AddEdge(fileNode, fid, EdgeKind.References);
                Add(functionsByName, name, fid);
            }
        w.Lap(3);

        // Pass 1d (backstop): a file whose parse has errors can lose ordinary definitions to error recovery — a
        // construct the grammar can't read swallows the function around or after it (work eval, 1.0.167: three plain
        // `void name ()` definitions inside parse errors). The link check finds definitions with a token scanner that
        // needs no parse; run the same scanner here and define every function it sees that the parse missed. Like a
        // bare K&R head, the node is kept with its file and never carved on its own (the body's calls are already the
        // file's), so a misread costs one extra name, never a cut body.
        var t2 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (root.HasError) w.ErrorFiles++;
        var scannedData = new List<CodeCarver.Core.Reachability.EmittedLinkCheck.Definition>();
        if (root.HasError)
            foreach (var d in CodeCarver.Core.Reachability.EmittedLinkCheck.Scan(text, header: !IsTranslationUnit(path), declarators: false).Definitions)
            {
                if (d.Data) { scannedData.Add(d); continue; }   // after pass 1b, which mints what parsed
                if (Keywords.Contains(d.Name) || _funcLikeMacroNames.Contains(d.Name)) continue;
                if (dead is not null && d.Line < dead.Length && dead[d.Line]) continue;
                if (functionsByName.TryGetValue(d.Name, out var have) && have.Any(h => graph.GetNode(h).FilePath == path)) continue;
                var fid = graph.GetOrAddNode(NodeKind.Function, d.Name, path, new SourceSpan(d.Line, d.Line));
                graph.AddEdge(fid, fileNode, EdgeKind.DefinedIn);
                graph.AddEdge(fileNode, fid, EdgeKind.References);
                Add(functionsByName, d.Name, fid);
                if (d.Static && IsTranslationUnit(path)) { w.FileLocal.Add(fid); graph.AddFlag(fid, NodeFlags.FileLocal); }
                w.Recovered++;
            }
        w.TScan += System.Diagnostics.Stopwatch.GetTimestamp() - t2;
        w.Lap(4);

        // Pass 1c: symbols a macro use defines — `FW_DECLARE(uart, uart_init, uart_fini);` defining `uart_desc`,
        // or `DEFINE_TASK(blink) { ... }` defining `blink` (see DefinerMacros). Each defined name gets a node
        // spanning the use (and its body), referencing the macro and every identifier in the arguments, so a
        // file elsewhere naming `uart_desc` keeps this file, and this use keeps uart_init. A use that also
        // registers something (a keep macro: section/used/constructor) stays whenever its file does.
        if (_definerUse is not null)
            foreach (var use in DefinerMacros.Uses(text, _definerUse, _definers))
            {
                if (dead is not null && use.StartLine < dead.Length && dead[use.StartLine]) continue;
                var span = new SourceSpan(use.StartLine, use.EndLine);
                var ids = new List<NodeId>();
                foreach (var (name, isFn) in use.Defines)
                {
                    var id = graph.GetOrAddNode(isFn ? NodeKind.Function : NodeKind.Global, name, path, span);
                    graph.AddEdge(id, fileNode, EdgeKind.DefinedIn);
                    Add(isFn ? functionsByName : globalsByName, name, id);
                    pendingRefs.Add((id, use.Macro));
                    foreach (var arg in use.ArgIdentifiers) pendingRefs.Add((id, arg));
                    // A defined OBJECT can have effects nobody references: a C++ `static Registrar n##_reg(...)` registers
                    // at start-up. Before this pass the use was never removable; keep that — an object a use defines
                    // stays whenever its file does (a function it defines is still removable when unused).
                    if (_keepMacros.Contains(use.Macro) || !isFn) graph.AddEdge(fileNode, id, EdgeKind.References);
                    ids.Add(id);
                }
                foreach (var a in ids)
                    foreach (var b in ids)
                        if (a != b) graph.AddEdge(a, b, EdgeKind.Calls);
                funcSpans.Add((use.StartLine, use.EndLine, ids[0]));   // the body's calls belong to the defined name
            }

        // Pass 1d: a head whose name a pasting macro builds, `int DRV_NAME(uart)(void) { ... }` defining drv_uart
        // (review B9). The parse names no function there (the macro's name is no function), so the body is found
        // in the text: a file-scope head through its matching `}`.
        if (_headPasteUse is { } pu && pu.IsMatch(text))
        {
            var code = SourceText.CodeOnly(text);
            var depth = 0;
            var at = 0;
            List<int>? lineStarts = null;
            foreach (Match m in MacroDeclaratorHead.Matches(code))
            {
                if (!_headPasteTable.Templates.ContainsKey(m.Groups["m"].Value)) continue;
                for (; at < m.Index; at++) depth += code[at] == '{' ? 1 : code[at] == '}' && depth > 0 ? -1 : 0;
                if (depth != 0) continue;   // inside a body: a call, not a head
                var names = PasteMacros.UseFragments(_headPasteTable, m.Groups["m"].Value, m.Groups["a"].Value, _objectMacros.Contains)
                                       .Where(f => f.Kind == PasteMacros.Kind.Exact).Select(f => f.Frag).Distinct().ToList();
                if (names.Count == 0) continue;
                var end = m.Index + m.Length;   // just past the `{`
                for (var d = 1; end < code.Length && d > 0; end++) d += code[end] == '{' ? 1 : code[end] == '}' ? -1 : 0;
                if (lineStarts is null)
                {
                    lineStarts = new List<int> { 0 };
                    for (var q = 0; q < text.Length; q++) if (text[q] == '\n') lineStarts.Add(q + 1);
                }
                int LineAt(int k) { var b = lineStarts.BinarySearch(k); return b >= 0 ? b + 1 : ~b; }
                var first = LineAt(m.Index);
                if (dead is not null && first < dead.Length && dead[first]) continue;
                var last = LineAt(end - 1);
                NodeId? owner = null;
                foreach (var name in names)
                {
                    var id = graph.GetOrAddNode(NodeKind.Function, name, path, new SourceSpan(first, last));
                    graph.AddEdge(id, fileNode, EdgeKind.DefinedIn);
                    Add(functionsByName, name, id);
                    owner ??= id;
                }
                funcSpans.Add((first, last, owner!.Value));   // the body's calls belong to the defined name
            }
        }
        w.Lap(5);

        // Pass 1b: file-scope variable DEFINITIONS of every shape (scalars, structs, pointers, arrays, initialized
        // or tentative), so a use keeps the file that defines them: a data-only file is otherwise dropped and the
        // carved tree fails to link. Span = the whole declaration, so a big lookup table can be removed wholesale
        // when nothing reachable references it. An `extern` without initializer only declares; a file-scope
        // `static` is its translation unit's own.
        using (var qc = _globals.Execute(root)) foreach (var cap in qc.Captures)
        {
            var decl = cap.Node;
            if (IsDead(decl)) continue;
            if (scopes.InBody(decl.StartIndex)) continue; // a LOCAL variable, not a file-scope global
            if (MintedGlobal(decl, path, srcLines, out var isStatic, out var condExtern, out var headerDefinition) is not { } node)
            {
                // A `static` object is not a node of its own (it stays with its file): one that runs code at start-up
                // makes its file the root.
                if (isStatic && IsTranslationUnit(path) && Up(decl) is { Type: "declaration", HasError: false } sd
                    && StartupClass(sd, decl, path, out _) is { } sc)
                    w.StartupObjects.Add((fileNode, sc));
                continue;
            }
            var gname = node.Text;
            var span = GlobalDeclarationSpan(node);
            if (span is null) continue;
            var gid = graph.GetOrAddNode(NodeKind.Global, gname, path, new SourceSpan(span.Value.Start, span.Value.End));
            graph.AddEdge(gid, fileNode, EdgeKind.DefinedIn);
            Add(globalsByName, gname, gid);
            if (isStatic && IsTranslationUnit(path))
            {
                w.FileLocal.Add(gid); graph.AddFlag(gid, NodeFlags.FileLocal);
                if (Shadows(node.StartPosition.Row + 1)) w.Shadowing.Add(gid);
            }
            if (headerDefinition) w.HeaderData.Add((gid, path, condExtern));
            // Not removable on its own: a declaration that also defines a named type (`struct cfg {...} dead_cfg;` — the
            // type goes with it), or a C++ object whose constructor can register something at start-up. Only in a unit:
            // a header is never cut, and such an edge there would pull in every unit including it.
            if (IsTranslationUnit(path) && Up(decl) is { } owner)
            {
                var startup = StartupClass(owner, decl, path, out var braced);
                if (DefinesType(owner) || (startup is not null && !braced))
                    graph.AddEdge(fileNode, gid, EdgeKind.References);
                if (startup is not null) w.StartupObjects.Add((gid, startup));
            }
            // What its initializer names, read from the text after the name: a section-placed entry
            // (`const fn_t e __attribute__((section("x"))) = handler;`) doesn't parse as an initializer at all, and
            // the entry is kept by itself (a linker KEEP root) while the file around it may be pruned.
            var inBlock = false;
            var nameCol = node.EndPosition.Column;
            for (var r = span.Value.Start; r <= span.Value.End && r - 1 < srcLines.Length; r++)
            {
                if (dead is not null && r < dead.Length && dead[r]) continue;
                var line = srcLines[r - 1];
                if (line.TrimStart().StartsWith('#')) continue;
                var from = r == node.StartPosition.Row + 1 ? Math.Min(nameCol, line.Length) : 0;
                foreach (var id in LineIdentifiers(StripNonCode(line[from..], ref inBlock)))
                    if (id != gname) pendingRefs.Add((gid, id));
            }
        }
        w.Lap(6);

        // Pass 1b (backstop): file-scope data the parse lost to an error — an attribute or SDK macro it can't read
        // (`int v __attribute__((aligned(4)));`, `__IO uint32_t v;`). The link check's scanner names it; the node is kept
        // with its file, so a use elsewhere keeps the file that defines it.
        if (IsTranslationUnit(path))
            foreach (var d in scannedData)
            {
                if (d.Static || Keywords.Contains(d.Name) || (dead is not null && d.Line < dead.Length && dead[d.Line])) continue;
                if (globalsByName.TryGetValue(d.Name, out var have) && have.Any(h => graph.GetNode(h).FilePath == path)) continue;
                var gid = graph.GetOrAddNode(NodeKind.Global, d.Name, path, new SourceSpan(d.Line, d.Line));
                graph.AddEdge(gid, fileNode, EdgeKind.DefinedIn);
                graph.AddEdge(fileNode, gid, EdgeKind.References);
                Add(globalsByName, d.Name, gid);
            }
        if (_condExternFlags.Count > 0 && IsTranslationUnit(path))
        {
            if (defines is not null && _condExternFlags.Any(defines.IsDefined)) w.DefinesExternFlag = true;
            else
                for (var li = 0; li < srcLines.Length; li++)
                    if (srcLines.Span(li).IndexOf('#') >= 0 && DefineName.Match(srcLines[li]) is { Success: true } dm && _condExternFlags.Contains(dm.Groups[1].Value))
                    { w.DefinesExternFlag = true; break; }
        }
        w.Lap(7);

        // Pass 2: #includes → file/header edges. Scanned from TEXT, not the parse tree: #include is a
        // line-oriented preprocessor directive, and tree-sitter misses ones in odd positions — notably
        // `#include "blob.h"` INSIDE an array initializer (the data-fragment pattern). A text scan catches
        // them all, so a needed fragment header is never silently dropped (would break the emitted build).
        for (var li = 0; li < srcLines.Length; li++)
        {
            if (dead is not null && li + 1 < dead.Length && dead[li + 1]) continue;
            if (!IncludeShaped(srcLines.Span(li))) continue;   // no line string made for every other line
            var m = IncludeLine.Match(srcLines[li]);
            if (!m.Success)
            {
                // `#include XSTR(IMPL_FILE)`: the file it names, expanded (review E3).
                if (ComputedIncludeLine.Match(srcLines[li]) is { Success: true } cm)
                    foreach (var tp in ComputedIncludeTargets(path, piece?.FileText ?? text, cm.Groups["op"].Value, fileNodeByPath))
                        if (tp != path) graph.AddEdge(fileNode, w.FileNode(tp), EdgeKind.Includes);
                continue;
            }
            var raw = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            // P1: resolve like the compiler — beside the includer (quoted form), then the TU's -I dirs in order —
            // and only when that finds nothing fall back to every file with the basename (sound, may over-keep).
            var exact = ResolveInclude(path, raw, m.Groups[1].Success, fileNodeByPath);
            IEnumerable<string> targets;
            if (exact.Count > 0) targets = exact;
            else if (pathsByBasename.TryGetValue(BaseName(raw), out var byBase)) targets = byBase;
            else continue;
            foreach (var tp in targets)
                if (tp != path)
                    graph.AddEdge(fileNode, w.FileNode(tp), EdgeKind.Includes);
        }
        w.Lap(8);

        // Pass 2a (see TemplateInstancesPass). A split file runs it once, on its whole text.
        if (piece is null) TemplateInstancesPass(w, path, text, dead, fileNodeByPath, pathsByBasename, null);
        w.Lap(9);

        // Pass 2b: symbol aliases. `void NMI_Handler(void) __attribute__((alias("Default_Handler")))` is a
        // bodyless declaration tree-sitter treats as a prototype (uncaptured), yet it IS a real symbol the
        // vector table points at — and it REQUIRES its target. Register the alias name as a function and
        // link it to the target, so a reference to the alias (e.g. from the vector table) keeps the target.
        IEnumerable<Match> aliases = Array.Empty<Match>();
        // An ifunc (`int f(int) __attribute__((ifunc("resolve_f")))`) is defined here too: by its resolver.
        if (text.Contains("alias", StringComparison.Ordinal) || text.Contains("ifunc", StringComparison.Ordinal) || text.Contains("weakref", StringComparison.Ordinal))
            aliases =aliases.Concat(AliasAttr.Matches(text)).Concat(AliasAttrBefore.Matches(text));
        if (text.Contains("ragma", StringComparison.Ordinal)) aliases = aliases.Concat(PragmaWeakAlias.Matches(text));   // #pragma and _Pragma
        if (text.Contains("asm", StringComparison.Ordinal)) aliases = aliases.Concat(AsmSetAlias.Matches(text));
        if (_aliasMacroUse is not null) aliases = aliases.Concat(_aliasMacroUse.Matches(text));
        foreach (Match m in aliases)
        {
            var name = m.Groups["name"].Value;
            if (Keywords.Contains(name)) continue;
            var ln = srcLines.LineOf(m.Groups["name"].Index);   // review CPU C14: was a count from offset 0 per match
            if (dead is not null && ln < dead.Length && dead[ln]) continue;
            var aid = graph.GetOrAddNode(NodeKind.Function, name, path, new SourceSpan(ln, ln));
            graph.AddEdge(aid, fileNode, EdgeKind.DefinedIn);
            Add(functionsByName, name, aid);
            pendingCalls.Add((aid, m.Groups["target"].Value)); // alias -> target: keeping the alias keeps it
        }

        // Pass 2b': symbols the linker sees under another name. An asm label (`int hidden(int) __asm__("sym");`): when
        // the C name has a body here, this file defines sym (sym -> the body); otherwise a call to the C name here is a
        // call to sym (the C name -> sym). Linked with --wrap=X, every call to X goes to __wrap_X: a file defining
        // __wrap_X also stands for X (X -> __wrap_X), so the wrapper stays whenever X is called (pass 3 sends
        // __real_X to X). Over-approximate when the link doesn't wrap: the wrapper is kept for nothing.
        // `#pragma redefine_extname cname sym` renames the same way.
        void LinkerName(string cname, string sym, int index)
        {
            if (Keywords.Contains(cname)) return;
            var ln = srcLines.LineOf(index);
            if (dead is not null && ln < dead.Length && dead[ln]) return;
            var bodyHere = functionsByName.TryGetValue(cname, out var have) && have.Any(h => graph.GetNode(h).FilePath == path);
            var (defined, target) = bodyHere ? (sym, cname) : (cname, sym);
            var lid = graph.GetOrAddNode(NodeKind.Function, defined, path, new SourceSpan(ln, ln));
            graph.AddEdge(lid, fileNode, EdgeKind.DefinedIn);
            graph.AddFlag(lid, NodeFlags.Alias);
            Add(functionsByName, defined, lid);
            pendingCalls.Add((lid, target));
        }
        if (text.Contains("asm", StringComparison.Ordinal))
        {
            foreach (Match m in AsmLabelDecl.Matches(text)) LinkerName(m.Groups["name"].Value, m.Groups["sym"].Value, m.Index);
            // Top-level asm defining a symbol: `.globl name` and `name:` (review S2). A call to it reaches this file.
            foreach (var (name, index) in CodeCarver.Core.Frontend.AsmSymbols.DefinedLabels(text))
            {
                if (Keywords.Contains(name) || (functionsByName.TryGetValue(name, out var have) && have.Any(h => graph.GetNode(h).FilePath == path))) continue;
                var ln = srcLines.LineOf(index);
                if (dead is not null && ln < dead.Length && dead[ln]) continue;
                var aid = graph.GetOrAddNode(NodeKind.Function, name, path, new SourceSpan(ln, ln));
                graph.AddEdge(aid, fileNode, EdgeKind.DefinedIn);
                Add(functionsByName, name, aid);
            }
        }
        if (text.Contains("redefine_extname", StringComparison.Ordinal))
            foreach (Match m in RedefineExtname.Matches(text)) LinkerName(m.Groups["name"].Value, m.Groups["sym"].Value, m.Index);
        // A command-line rename (-Dsecret_rite=true_rite): a function defined here as secret_rite is the symbol true_rite.
        if (CommandLineMacros is { Count: > 0 } clm)
            foreach (var (s, e, id) in funcSpans.ToList())
                foreach (var to in CodeCarver.Core.Preprocess.CommandLineMacros.RenamesOf(clm, graph.GetNode(id).Name))
                {
                    var rid = graph.GetOrAddNode(NodeKind.Function, to, path, new SourceSpan(s, e));
                    graph.AddEdge(rid, fileNode, EdgeKind.DefinedIn);
                    graph.AddFlag(rid, NodeFlags.Alias);
                    Add(functionsByName, to, rid);
                    pendingCalls.Add((rid, graph.GetNode(id).Name));
                }
        // A rename in the tree (`#define spi_xfer spi1_xfer`): a function defined here as spi_xfer is the symbol spi1_xfer,
        // which a caller without the header names directly (review B9).
        if (_renamesTo.Count > 0)
            foreach (var (s, e, id) in funcSpans.ToList())
                if (_renamesTo.TryGetValue(graph.GetNode(id).Name, out var reals))
                    foreach (var to in reals)
                    {
                        if (functionsByName.TryGetValue(to, out var have) && have.Any(h => graph.GetNode(h).FilePath == path)) continue;
                        var rid = graph.GetOrAddNode(NodeKind.Function, to, path, new SourceSpan(s, e));
                        graph.AddEdge(rid, fileNode, EdgeKind.DefinedIn);
                        graph.AddFlag(rid, NodeFlags.Alias);
                        Add(functionsByName, to, rid);
                        pendingCalls.Add((rid, graph.GetNode(id).Name));
                    }
        // C99 inline: the header holds the body, this translation unit (declaring it extern, or without inline) emits it.
        if (_c99InlineFns.Count > 0 && IsTranslationUnit(path))
            foreach (var (name, index) in C99Inline.Emitters(text, _c99InlineFns)) LinkerName(name, name, index);
        if (text.Contains("__wrap_", StringComparison.Ordinal))
            foreach (var (s, e, id) in funcSpans.ToList())
                if (graph.GetNode(id).Name is { Length: > 7 } wn && wn.StartsWith("__wrap_", StringComparison.Ordinal))
                {
                    var xid = graph.GetOrAddNode(NodeKind.Function, wn[7..], path, new SourceSpan(s, e));
                    graph.AddEdge(xid, fileNode, EdgeKind.DefinedIn);
                    Add(functionsByName, wn[7..], xid);
                    pendingCalls.Add((xid, wn));
                }
        w.Lap(10);

        // Pass 2c: inline-asm symbol references. A function/global named only inside asm("...") is kept
        // via the file (attributed to fileNode, like a file-scope address-take), so it survives if this
        // translation unit is kept. Sound over-approximation for the inline-asm blind spot.
        foreach (var id in ScanAsmIdentifiers(text))
            pendingRefs.Add((fileNode, id));
        // A by-name lookup (dlsym(h, "name")): the string is the reference (see DynamicLookup).
        foreach (var (name, _) in DynamicLookup.Names(text))
            pendingRefs.Add((fileNode, name));

        // O(1) enclosing-function lookup. Fill a per-line array with the SMALLEST span covering each line
        // (widest first, so nested/smaller spans overwrite). This turns the per-identifier enclosing
        // lookup below from O(identifiers x functions) into O(lines + identifiers) — the difference
        // between ~18s and <1s on a 9 MB amalgamated header.
        var maxLine = 0;
        foreach (var s in funcSpans) if (s.End > maxLine) maxLine = s.End;
        var byLine = new NodeId?[maxLine + 2];
        foreach (var s in funcSpans.OrderByDescending(s => s.End - s.Start))
            for (var r = s.Start; r <= s.End && r < byLine.Length; r++)
                byLine[r] = s.Id;
        NodeId? Enclosing(int row) => row >= 0 && row < byLine.Length ? byLine[row] : null;
        w.Lap(11);

        // Pass 2d (C++, review X5): calls nothing spells out. A range-for calls begin and end (members or free); a
        // structured binding of a tuple-like type calls get. By name, so every begin/end/get is kept (over-approximate).
        if (!_cGrammar)
        {
            void Implicit(int index, params string[] callees)
            {
                var line = srcLines.LineOf(index);
                if (dead is not null && line < dead.Length && dead[line]) return;
                var from = Enclosing(line) ?? fileNode;
                foreach (var c in callees) pendingCalls.Add((from, c));
            }
            if (text.Contains("for", StringComparison.Ordinal))
                foreach (Match m in RangeFor.Matches(text)) Implicit(m.Index, "begin", "end");
            if (text.Contains('['))
                foreach (Match m in StructuredBinding.Matches(text)) Implicit(m.Index, "get");
        }

        // Pass 3: direct calls, attributed to the enclosing function by span.
        var calleePositions = new HashSet<(int, int)>();
        // Read straight from the library (LeanCaptures): millions of captures on a big tree.
        if (!LeanCaptures.Usable(_calls)) using (var qc = _calls.Execute(root)) foreach (var cap in qc.Captures)
        {
            var node = cap.Node;
            Call(node.StartPosition.Row, node.StartPosition.Column, node.StartIndex, node.EndIndex);
        }
        else foreach (var c in LeanCaptures.Of(_calls, tree)) Call(c.Row, c.Column, c.Start, c.End);
        void Call(int row, int column, int start, int end)
        {
            if (dead is not null && row + 1 < dead.Length && dead[row + 1]) return;
            calleePositions.Add((row, column));
            // A call not inside any captured function is inside a function we failed to parse (e.g. an
            // unusual macro-prefixed / bare-typedef-return declaration like zlib's `local gzFile gz_open`
            // or `void ZLIB_INTERNAL _tr_flush_block`). That function stays in the emitted file, so keep
            // its callees whenever the file is kept — attribute the call to the file node.
            var from = Enclosing(row + 1) ?? fileNode;
            var callee = pendingCalls.Name(tree.Source, start, end);   // pooled: no string per call (review CPU C7)
            pendingCalls.Add((from, callee));
            if (callee.Length > 7 && callee.StartsWith("__real_", StringComparison.Ordinal)) pendingCalls.Add((from, callee[7..]));   // --wrap's original
        }
        w.Lap(12);

        // Pass 3b: `DESC(uart)` / `CAT(uart, _desc)`: a use of a macro that pastes its own parameters names what it
        // builds. Found in the text, not the parse, so a use in any position counts (a declarator, a parse error).
        if (_pasteUse is { } pasteUse && pasteUse.IsMatch(text))
            foreach (var (line, macro, args) in PasteMacros.Uses(_pasteTable, pasteUse, SourceText.CodeOnly(text)))
            {
                if (dead is not null && line < dead.Length && dead[line]) continue;
                var from = Enclosing(line) ?? fileNode;
                foreach (var (kind, frag) in PasteMacros.UseFragments(_pasteTable, macro, args, _objectMacros.Contains))
                    pendingPastes.Add((from, ToPasteKind(kind), frag));
            }

        // Pass 3c: `REGISTER_INIT(on_start);` at file scope: the parser reads a prototype, but it registers its arguments
        // (see FileScopeInvocations). A macro the tree doesn't define (an SDK header outside the root) is taken to use all
        // of them; one it defines, the arguments some definition's body names something with (`= fn`, `{ #fn, fn }`),
        // not those it only declares (`void fn(void)`), stringizes or pastes (work eval, 1.0.199: two statics registered
        // by a tree macro whose body uses the argument, kept only by the check).
        if (IsTranslationUnit(path))
            foreach (var (line, macro, args, afterWords) in FileScopeInvocations.Find(SourceText.CodeOnly(text)))
            {
                if (dead is not null && line < dead.Length && dead[line]) continue;
                if (_funcLikeMacroNames.Contains(macro))
                {
                    for (var i = 0; i < args.Count; i++)
                        if (ArgReferenced(macro, i))
                            foreach (var name in args[i]) pendingRefs.Add((fileNode, name));
                    continue;
                }
                var names = args.SelectMany(a => a).Distinct(StringComparer.Ordinal).ToList();
                if (afterWords) w.WordInvocations.Add((fileNode, macro, names));   // decided once every file is read
                else foreach (var name in names) pendingRefs.Add((fileNode, name));
            }
        w.Lap(13);

        // Pass 4: non-call references INSIDE functions (address-taken: a callback passed/assigned).
        // InsideError only matters when the file actually has a parse error somewhere; checking once
        // avoids a costly ancestor walk per file-scope identifier in the common (clean-parse) case.
        var treeHasError = root.HasError;
        var locals = CollectLocals(root, scopes);
        HashSet<long>? insideError = null;   // made the first time a reference needs it
        // Read straight from the library (LeanCaptures), a file with a parse error too: inside-ERROR is asked by the
        // identifier's range, where the node itself took the binding's capture objects per identifier (review CPU C6).
        if (!LeanCaptures.Usable(_idents)) using (var qc = _idents.Execute(root)) foreach (var cap in qc.Captures)
        {
            var node = cap.Node;
            Ident(node.StartPosition.Row, node.StartPosition.Column, node.StartIndex, node.EndIndex);
        }
        else foreach (var id in LeanCaptures.Of(_idents, tree)) Ident(id.Row, id.Column, id.Start, id.End);
        void Ident(int row, int column, int at, int end)
        {
            if (dead is not null && row + 1 < dead.Length && dead[row + 1]) return;
            var pos = (row, column);
            if (defNamePositions.Contains(pos) || calleePositions.Contains(pos)) return;
            var name = pendingRefs.Name(tree.Source, at, end);   // pooled: no string per identifier (review CPU C7)
            if (IsLocalUse(locals, name, at)) return;
            var from = Enclosing(row + 1);
            if (from is { } f)
                pendingRefs.Add((f, name));
            else if (scopes.InBody(at) || (treeHasError && (insideError ??= LeavesInsideError(root)).Contains(RangeKey(at, end))))
                // Attribute to the file (kept while the file is), same fallback as pass 3's calls, in two
                // cases the enclosing-function lookup can't see: (a) inside a function body whose signature we couldn't
                // capture — a macro-defined header like janet's `JANET_CORE_FN(os_shell, ...)`, so a
                // callback taken there (`janet_ev_threaded_await(os_shell_subr, ...)`) isn't lost; (b)
                // inside an ERROR subtree — a file-scope function-pointer table tree-sitter couldn't parse
                // because it sits in macro-invocation soup (janet's `OPMETHOD(...)` run before the
                // `JanetMethod x[] = {..., cfun_..., ...}` table). Both are real misparses, not the
                // clean-parsing file-scope prototype that must NOT be swept in (it would keep every
                // declared function). Over-approximation bounded to the misparsed region — sound.
                pendingRefs.Add((fileNode, name));
        }
        w.Lap(14);

        // Pass 5: function names used as DATA at FILE SCOPE (tables, hooks, registries). Attributed to
        // the file node so keeping the file keeps everything its initializers point at. For a whole
        // initializer_list we scan its span (catching #if-split entries); single `= fn` values match
        // the @ref patterns directly.
        // A list nested in one already scanned is skipped: the outer scan read every line of it (review CPU C15: a
        // 3-deep table was scanned 3 times).
        int scannedFrom = -1, scannedTo = -1;
        using (var qc = _initRefs.Execute(root)) foreach (var cap in qc.Captures)
        {
            if (cap.Name == "il" && cap.Node.StartIndex >= scannedFrom && cap.Node.EndIndex <= scannedTo) continue;
            if (IsDead(cap.Node)) continue;
            var startRow = cap.Node.StartPosition.Row + 1;
            if (Enclosing(startRow) is not null) continue; // file scope only

            if (cap.Name == "il")
            {
                (scannedFrom, scannedTo) = (cap.Node.StartIndex, cap.Node.EndIndex);
                // Scan only what's INSIDE the braces (using the node's columns), so the declaration
                // prefix on the first line (`static T name[] = {`) isn't read — otherwise the variable's
                // own name would count as a reference to itself and it could never be pruned.
                var startCol = cap.Node.StartPosition.Column;
                var endRow = cap.Node.EndPosition.Row + 1;
                var endCol = cap.Node.EndPosition.Column;
                var inBlock = false; // /* */ state carried across the initializer's lines
                for (var r = startRow; r <= endRow && r - 1 < srcLines.Length; r++)
                {
                    var line = srcLines[r - 1];
                    if (line.TrimStart().StartsWith('#')) continue;             // skip #if/#endif lines
                    if (dead is not null && r < dead.Length && dead[r]) continue; // skip dead entries
                    var from = r == startRow ? Math.Min(startCol, line.Length) : 0;
                    var to = r == endRow ? Math.Min(endCol, line.Length) : line.Length;
                    if (from < to)
                        // Blank comments and string/char literals first: a symbol named only in a comment
                        // (`/* used by foo */`) or string ("foo") is NOT a real reference, and treating it
                        // as one keeps dead code (a common table pattern with per-entry comments).
                        foreach (var id in LineIdentifiers(StripNonCode(line[from..to], ref inBlock)))
                            pendingRefs.Add((fileNode, id));
                }
            }
            else
            {
                pendingRefs.Add((fileNode, cap.Node.Text));
            }
        }
        w.Lap(15);
    }

    /// <summary>Count a query's captures over the tree WITHOUT materializing them — used by the per-file
    /// symbol budget to decide keep-whole before any node is allocated. Enumeration only (no list), so the
    /// gate never itself allocates the explosion it exists to prevent.</summary>
    // Every QueryCursor is disposed when its captures are read: one left to the finalizer holds its native buffers
    // until the finalizer thread gets to it, and over a big tree they piled up by the thousand.
    private static int CountCaptures(Query q, TsNode root, Func<QueryCapture, bool>? which = null)
    {
        if (which is null && LeanCaptures.Usable(q)) return LeanCaptures.Of(q, root.Tree).Count();
        var n = 0;
        using (var qc = q.Execute(root)) foreach (var c in qc.Captures) if (which is null || which(c)) n++;
        return n;
    }

    private static void Add(Dictionary<string, List<NodeId>> map, string name, NodeId id)
    {
        if (!map.TryGetValue(name, out var list))
            map[name] = list = new List<NodeId>();
        list.Add(id);
    }

    /// <summary>Link a token-paste macro to the functions/globals matching its literal fragment.</summary>
    private static void LinkPaste(CodeGraph graph, NodeId macro, PasteKind kind, string frag,
                                  Dictionary<string, List<NodeId>> map, PasteIndex index, EdgeKind edge)
    {
        if (kind == PasteKind.Exact)
        {
            if (map.TryGetValue(frag, out var exact))
                foreach (var n in exact) graph.AddEdge(macro, n, edge);
            return;
        }
        foreach (var key in index.Matching(frag, kind == PasteKind.Suffix))
            foreach (var n in map[key]) graph.AddEdge(macro, n, edge);
    }

    /// <summary>
    /// The names of a map that start or end with a fragment, without looking at every name: each paste used to scan
    /// the whole map, and a product tree's tens of thousands of pastes over its hundreds of thousands of names took
    /// hours on one core. Names are sorted once (and once more reversed, for suffixes); the ones with a prefix are a
    /// contiguous run found by binary search. They come back in the map's own order, as the scan gave them.
    /// </summary>
    private sealed class PasteIndex
    {
        readonly string[] _keys;          // the map's keys, in its order
        readonly int[] _byName, _byReversed;
        readonly string[] _reversed;

        public PasteIndex(Dictionary<string, List<NodeId>> map)
        {
            _keys = map.Keys.ToArray();
            _reversed = _keys.Select(Reverse).ToArray();
            _byName = Enumerable.Range(0, _keys.Length).ToArray();
            Array.Sort(_byName, (a, b) => string.CompareOrdinal(_keys[a], _keys[b]));
            _byReversed = Enumerable.Range(0, _keys.Length).ToArray();
            Array.Sort(_byReversed, (a, b) => string.CompareOrdinal(_reversed[a], _reversed[b]));
        }

        static string Reverse(string s) { var c = s.ToCharArray(); Array.Reverse(c); return new string(c); }

        public IEnumerable<string> Matching(string frag, bool suffix)
        {
            var (order, text, want) = suffix ? (_byReversed, _reversed, Reverse(frag)) : (_byName, _keys, frag);
            int lo = 0, hi = order.Length;   // first position whose name is >= want
            while (lo < hi)
            {
                var mid = (lo + hi) >>> 1;
                if (string.CompareOrdinal(text[order[mid]], want) < 0) lo = mid + 1; else hi = mid;
            }
            var hits = new List<int>();
            for (var i = lo; i < order.Length && text[order[i]].StartsWith(want, StringComparison.Ordinal); i++) hits.Add(order[i]);
            hits.Sort();
            return hits.Select(h => _keys[h]);
        }
    }

    /// <summary>Blank out // and /* */ comments and string/char-literal contents on a line, so a symbol
    /// name that appears only in a comment or a string is not mistaken for a code reference. <paramref
    /// name="inBlock"/> carries <c>/* */</c> state across the lines of a multi-line initializer.</summary>
    private static string StripNonCode(string s, ref bool inBlock)
    {
        var sb = new StringBuilder(s.Length);
        var quote = '\0';
        for (var c = 0; c < s.Length; c++)
        {
            var ch = s[c];
            if (inBlock)
            {
                if (ch == '*' && c + 1 < s.Length && s[c + 1] == '/') { inBlock = false; c++; }
            }
            else if (quote != '\0')
            {
                if (ch == '\\') c++;                       // skip an escaped char (\" \\ \')
                else if (ch == quote) quote = '\0';
            }
            else if (ch == '/' && c + 1 < s.Length && s[c + 1] == '/') break;      // line comment: rest is dead
            else if (ch == '/' && c + 1 < s.Length && s[c + 1] == '*') { inBlock = true; c++; }
            else if (ch is '"' or '\'') quote = ch;
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>C identifiers appearing in a line of source (used to scan initializer-table bodies). A name after
    /// <c>.</c> or <c>-&gt;</c> is a member (a designator <c>.reset = f</c>, <c>&amp;obj.field</c>), never a reference to the
    /// function or global of that name (review B12).</summary>
    private static IEnumerable<string> LineIdentifiers(string line)
    {
        var i = 0;
        while (i < line.Length)
        {
            if (char.IsLetter(line[i]) || line[i] == '_')
            {
                var start = i;
                while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '_')) i++;
                var p = start - 1;
                while (p >= 0 && line[p] is ' ' or '\t') p--;
                var member = p >= 0 && (line[p] == '.' && (p == 0 || line[p - 1] != '.') || line[p] == '>' && p > 0 && line[p - 1] == '-');
                if (!member) yield return line[start..i];
            }
            else if (char.IsDigit(line[i]))
                while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] is '_' or '.')) i++;   // a number: 1.5f, 0x1Fu
            else i++;
        }
    }

    /// <summary>The identifiers appearing in a macro's replacement body — used to reach functions/macros
    /// invoked only through the macro. Skips the <c>#define</c>, the macro name, and (for function-like
    /// macros) the parameter list; parameter names and unrelated tokens simply resolve to nothing.</summary>
    /// <summary>The line starts like <see cref="IncludeLine"/>: `#` then `include`, after any whitespace (char.IsWhiteSpace is
    /// the regex's \s).</summary>
    private static bool IncludeShaped(ReadOnlySpan<char> line)
    {
        line = line.TrimStart();
        return line.Length > 0 && line[0] == '#' && line[1..].TrimStart().StartsWith("include", StringComparison.Ordinal);
    }

    private static IEnumerable<(int Start, int End)> MacroBodyIdentifiers(string s, int from, int to)
    {
        var i = from < to ? s.IndexOf('#', from, to - from) : -1;
        if (i < 0) yield break;
        i++;
        while (i < to && char.IsWhiteSpace(s[i])) i++;
        while (i < to && !char.IsWhiteSpace(s[i])) i++;   // skip "define"
        while (i < to && char.IsWhiteSpace(s[i])) i++;
        while (i < to && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++; // skip macro name
        if (i < to && s[i] == '(')                        // function-like: skip balanced params
        {
            var depth = 0;
            while (i < to)
            {
                if (s[i] == '(') depth++;
                else if (s[i] == ')') { depth--; if (depth == 0) { i++; break; } }
                i++;
            }
        }
        while (i < to)
        {
            if (char.IsLetter(s[i]) || s[i] == '_')
            {
                var start = i;
                while (i < to && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
                yield return (start, i);
            }
            else i++;
        }
    }

    private enum PasteKind { Suffix, Prefix, Exact }

    private static PasteKind ToPasteKind(PasteMacros.Kind k)
        => k switch { PasteMacros.Kind.Prefix => PasteKind.Prefix, PasteMacros.Kind.Suffix => PasteKind.Suffix, _ => PasteKind.Exact };

    /// <summary>Token-paste (##) fragments in a macro body: `arg ## Suffix` -> keep functions ending
    /// with Suffix; `Prefix ## arg` -> starting with Prefix; `lit ## lit` -> the exact concatenation.</summary>
    private static IEnumerable<(PasteKind Kind, string Frag)> ExtractMacroPastes(string defineText)
    {
        var s = defineText;
        var i = s.IndexOf('#');
        if (i < 0 || s.IndexOf("##", i, StringComparison.Ordinal) < 0) yield break;   // no paste: nearly every define
        i++;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        while (i < s.Length && !char.IsWhiteSpace(s[i])) i++;   // skip "define"
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++; // skip name

        var pars = new HashSet<string>(StringComparer.Ordinal);
        if (i < s.Length && s[i] == '(')
        {
            i++;
            var start = i;
            var depth = 1;
            while (i < s.Length && depth > 0) { if (s[i] == '(') depth++; else if (s[i] == ')') depth--; if (depth > 0) i++; }
            foreach (var p in s[start..Math.Min(i, s.Length)].Split(','))
            {
                var t = p.Trim();
                if (t.Length > 0 && t != "...") pars.Add(t);
            }
            if (i < s.Length) i++; // skip ')'
        }

        var toks = MacroTokens(s, i);
        for (var k = 0; k < toks.Count; k++)
        {
            if (toks[k] != "##") continue;
            var left = k - 1 >= 0 ? toks[k - 1] : null;
            var right = k + 1 < toks.Count ? toks[k + 1] : null;
            if (left is null || right is null || left == "##" || right == "##") continue;
            var lp = pars.Contains(left);
            var rp = pars.Contains(right);
            if (lp && !rp) yield return (PasteKind.Suffix, right);
            else if (!lp && rp) yield return (PasteKind.Prefix, left);
            else if (!lp && !rp) yield return (PasteKind.Exact, left + right);
        }
    }

    private static List<string> MacroTokens(string s, int start)
    {
        var toks = new List<string>();
        var i = start;
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsLetter(c) || c == '_')
            {
                var b = i;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
                toks.Add(s[b..i]);
            }
            else if (c == '#' && i + 1 < s.Length && s[i + 1] == '#') { toks.Add("##"); i += 2; }
            else i++;
        }
        return toks;
    }

    private static string BaseName(string path)
    {
        var slash = path.LastIndexOfAny(new[] { '/', '\\' });
        return slash >= 0 ? path[(slash + 1)..] : path;
    }

    private static string Unquote(string raw) =>
        raw.Length >= 2 && (raw[0] == '"' || raw[0] == '<') ? raw[1..^1] : raw;

    /// <summary>
    /// The line span of the function DEFINITION a captured name belongs to, or null if the name is not
    /// a definition's own name. Walks up from the name through only the node types that legitimately
    /// wrap a definition's declarator — the function_declarator itself, pointer/reference returns, and
    /// C++ qualified/template names — until it reaches the function_definition. Any other parent
    /// (a declaration/prototype, a parameter list, a class field declaration, a typedef) means this is
    /// not a definition, so we return null and skip it. This is what makes pointer-returning functions
    /// (<c>T *f()</c>) get captured while prototypes and function-pointer parameters do not.
    /// </summary>
    private (int Start, int End)? DefinitionSpan(TsNode nameNode)
    {
        // A "function" whose name is a FUNCTION-LIKE macro is never a real definition — a macro invocation
        // like fmt's `FMT_CATCH(...) {}` (catch (x)) parsed as one; capturing it truncates the real
        // enclosing function and prunes the macro line (shattering try/catch). A real function can't share
        // a name with a function-like macro (the preprocessor would mangle its definition), so nothing
        // real is lost. Object-like RENAME macros (`#define adler32 z_adler32`, zlib Z_PREFIX) are NOT in
        // this set — they legitimately coincide with a real function name, and rejecting those dropped
        // the real function and broke the link (a bug the map oracle caught).
        var macroNamed = _funcLikeMacroNames.Contains(nameNode.Text);

        var n = nameNode;
        for (var i = 0; i < 12; i++)
        {
            var parent = Up(n);
            if (parent is null) return null;
            var t = parent.Type;
            if (t == "function_definition")
            {
                // A function_definition nested inside another body whose "parameter list" is really a
                // CALL's argument list is a MISPARSE — tree-sitter produces it when a macro-label statement
                // is followed by a call, e.g. wren's `CASE_CODE(CLOSE_UPVALUE): closeUpvalues(fiber,
                // fiber->stackTop - 1)`, parsing the call as a nested definition whose body is the next
                // block. That phantom steals the real call's attribution (the call lands in its span, not
                // the enclosing function) and leaves the true callee unreached → dropped → dangling.
                // Reject ONLY that shape: nested AND its params aren't real parameter_declarations. A real
                // top-level function that cascading error-recovery merely nested keeps a valid parameter
                // list, so it is still captured (crypto libraries with macro-heavy bodies rely on this).
                if (InsideFunctionBody(parent) && HasCallShapedParameters(parent)) return null;
                // A name that is ALSO a function-like macro somewhere in the tree: in a multi-target tree that is
                // often another target's macro, and the real function here must not be lost (review N1). Reject
                // only the misparse shape the rule exists for — a macro invocation `FMT_CATCH(x) {}`: no return
                // type, call-shaped "parameters", or nested inside a body.
                if (macroNamed && (ChildForField(parent, "type") is null || HasCallShapedParameters(parent)
                                   || InsideFunctionBody(parent))) return null;
                var start = parent.StartPosition.Row + 1;
                // Include a leading `template<...>` (possibly several, nested) so pruning a templated
                // function/method removes the whole thing — otherwise the `template<int N>` line is left
                // orphaned above the deleted body: `template<int N>\n };` → "expected unqualified-id".
                var tp = Up(parent);
                while (tp is not null && tp.Type == "template_declaration") { start = tp.StartPosition.Row + 1; tp = Up(tp); }
                return (start, parent.EndPosition.Row + 1);
            }
            if (t is "function_declarator" or "pointer_declarator" or "reference_declarator"
                  or "parenthesized_declarator" or "qualified_identifier" or "template_function")
            {
                n = parent;
                continue;
            }
            return null;
        }
        return null;
    }

    /// <summary>
    /// True if this function_definition's parameter list is really a CALL's argument list — the tell-tale
    /// of a call mis-parsed as a nested definition (e.g. <c>closeUpvalues(fiber, fiber->stackTop - 1)</c>).
    /// A genuine definition's parameters are <c>parameter_declaration</c>s (or empty/<c>void</c>/variadic);
    /// an argument list holds expressions/identifiers, or the subtree carries a parse ERROR. Conservative:
    /// only an unmistakable non-parameter child (or error) counts, so a real signature is never rejected.
    /// </summary>
    private static bool HasCallShapedParameters(TsNode funcDef)
    {
        TsNode? decl = ChildForField(funcDef, "declarator");
        for (var i = 0; i < 6 && decl is not null && decl.Type != "function_declarator"; i++)
            decl = ChildForField(decl, "declarator");
        if (decl is null || decl.Type != "function_declarator") return false; // can't tell — don't reject

        var plist = ChildForField(decl, "parameters");
        if (plist is null) return false;
        if (plist.IsError || plist.HasError) return true;
        foreach (var ch in NodeKids.Named(plist))
        {
            if (ch.IsExtra) continue; // comments
            if (ch.Type is not ("parameter_declaration" or "variadic_parameter"
                             or "optional_parameter_declaration")) return true;
        }
        return false;
    }

    private static TsNode? ChildForField(TsNode n, string field)
    {
        try { return n.GetChildForField(field); }
        catch { return null; }
    }

    /// <summary>True if a node sits inside a function body — a compound_statement or function_definition
    /// ancestor. Used to reject LOCAL variables from global capture; works even when a function's
    /// signature mis-parsed (its body braces still form a compound_statement).</summary>
    /// <summary>The nodes with a parse ERROR node among their ancestors (up to the translation unit): they sit
    /// in a region tree-sitter couldn't parse (e.g. a file-scope table buried in macro-invocation soup).
    /// Used to over-keep function references there rather than silently lose them.
    /// Found for the whole tree in one walk: asked node by node, each step up searched down from the root, and a long
    /// table that error recovery nests thousands deep took the square of its length (77 s for a 3,000-line one).
    /// The set holds every leaf (an identifier is one) with an ERROR among its nearest 48 ancestors, below the
    /// translation unit, by its range (<see cref="RangeKey"/>): the identifier pass reads ranges, not nodes (review CPU C6).
    /// Two leaves share a range only when both are empty, and then counting both inside only keeps more.</summary>
    private static long RangeKey(int start, int end) => ((long)start << 32) | (uint)end;

    private static HashSet<long> LeavesInsideError(TsNode root)
    {
        const int None = int.MaxValue / 2;   // no ERROR above, or the translation unit is nearer
        var inside = new HashSet<long>();
        var above = new Stack<int>();   // per open level, the distance its node had
        var d = None;                   // the current node's distance up to the nearest ERROR (1 = its parent)
        using var cur = new TreeCursor(root);
        while (true)
        {
            var n = cur.CurrentNode;
            if (cur.GotoFirstChild())
            {
                above.Push(d);
                var type = n.IsError ? "ERROR" : n.Type;
                d = type == "ERROR" ? 1 : type == "translation_unit" ? None : Math.Min(d + 1, None);
                continue;
            }
            if (d <= 48) inside.Add(RangeKey(n.StartIndex, n.EndIndex));
            while (!cur.GotoNextSibling())
            {
                if (above.Count == 0 || !cur.GotoParent()) return inside;
                d = above.Pop();
            }
        }
    }

    private static bool InsideFunctionBody(TsNode n)
    {
        var p = Up(n);
        for (var i = 0; i < 48 && p is not null; i++)
        {
            var t = p.Type;
            if (t is "compound_statement" or "function_definition") return true;
            if (t == "translation_unit") return false;
            p = Up(p);
        }
        return false;
    }

    /// <summary>The full declaration span of a file-scope global (walking up through the declarator
    /// wrappers to the declaration), so a whole `T name[...] = { ... };` — however many lines — is
    /// removed as a unit.</summary>
    private static (int Start, int End)? GlobalDeclarationSpan(TsNode nameNode)
    {
        var n = nameNode;
        for (var i = 0; i < 8; i++)
        {
            var parent = Up(n);
            if (parent is null) return null;
            if (parent.Type == "declaration")
                return (parent.StartPosition.Row + 1, parent.EndPosition.Row + 1);
            n = parent;
        }
        return null;
    }

    public void Dispose()
    {
        foreach (var p in _inlineParser.Values) p.Dispose();
        _inlineParser.Dispose();
        _locals.Dispose();
        _globals.Dispose();
        _initRefs.Dispose();
        _idents.Dispose();
        _calls.Dispose();
        _defs.Dispose();
        _lang.Dispose();
    }
}
