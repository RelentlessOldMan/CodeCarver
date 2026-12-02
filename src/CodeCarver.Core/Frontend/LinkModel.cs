namespace CodeCarver.Core.Frontend;

/// <summary>How a source file's code gets into the image, as the build log's link lines say.</summary>
public enum LinkStatus
{
    /// <summary>The log doesn't say (no link line, an object no parsed link or archive names, an unreadable response
    /// file): treated as linked.</summary>
    Unknown,
    /// <summary>Its object is on a link line (or in an archive linked whole, or the source itself is): in the image.</summary>
    Linked,
    /// <summary>Its object is only in archives a link searches: in the image only if something there refers to it.</summary>
    ArchiveOnly,
}

/// <summary>
/// The objects each link in a build log takes, read from its link and archive commands
/// (<see cref="BuildLogScraper.ParseToolSteps"/>) and the compiles that wrote the objects. A linker takes an archive
/// member only when the link so far refers to a symbol it defines; a member's sections the linker script keeps
/// (a driver registering itself in an init list) and its <c>used</c>/constructor code come with it, and not
/// otherwise. So a file that is <see cref="LinkStatus.ArchiveOnly"/> has those kept only once the carve reaches it.
/// Anything the log doesn't settle is <see cref="LinkStatus.Unknown"/>, which keeps them as before.
/// </summary>
public sealed class LinkModel
{
    readonly Dictionary<string, LinkStatus> _status = new(StringComparer.Ordinal);

    /// <summary>Links read from the log.</summary>
    public int Links { get; }
    /// <summary>Archives the links search (named, or found through <c>-l</c>/<c>-L</c>) that an archive command built.</summary>
    public int ArchivesSearched { get; }
    /// <summary>Objects and archives the links take that no command in the log made, where the build's own could be: an
    /// object inside the carve root or beside the objects the log's compiles write, an archive beside them. An
    /// incremental build's log skips the compiles that were up to date, and their objects show up here.</summary>
    public int InputsNotFromLog { get; private set; } = -1;
    /// <summary>The log's links read whole, every input they take that the build could have made made by a command in
    /// the log: no compile the log lacks is in an image, so a source file no command compiles isn't built.</summary>
    public bool CoversTheImages => Links > 0 && InputsNotFromLog == 0;
    /// <summary>Of <see cref="InputsNotFromLog"/>, the archives: what's in them the log doesn't say.</summary>
    public int ArchivesNotFromLog { get; private set; }

    /// <summary>Could a link take an uncompiled file's object from an archive: no link read whole, or one the log didn't build?</summary>
    public bool ArchiveMayHoldUncompiled => InputsNotFromLog < 0 || ArchivesNotFromLog > 0;

    readonly List<string> _objectsNotFromLog = new();
    readonly List<string> _inputsNotFromLog = new();
    /// <summary>The files counted in <see cref="InputsNotFromLog"/> (full paths; libraries found nowhere aren't files, so not here).</summary>
    public IReadOnlyList<string> InputFilesNotFromLog => _inputsNotFromLog;

    /// <summary>Of <see cref="ArchivesNotFromLog"/>, <c>-l</c> libraries found nowhere though a <c>-L</c> directory is the build's.</summary>
    public int UnresolvedLibraries { get; private set; }
    readonly List<string> _unresolvedLibraryNames = new();
    /// <summary>The names (as after <c>-l</c>) of the <see cref="UnresolvedLibraries"/>.</summary>
    public IReadOnlyList<string> UnresolvedLibraryNames => _unresolvedLibraryNames;

    /// <summary>Linked files no compile made that are under a toolchain's install directory (crt start/end objects, its
    /// runtime archives): never the build's, so not in <see cref="InputsNotFromLog"/>.</summary>
    public int InputsFromToolchain { get; private set; }

    /// <summary>Toolchain runtime libraries: a <c>-l</c> of one is never the build's own.</summary>
    static readonly HashSet<string> RuntimeLibs = new(StringComparer.Ordinal)
    {
        "c", "m", "g", "gcc", "gcc_s", "gcc_eh", "nosys", "rdimon", "c_nano", "g_nano", "stdc++", "stdc++_nano", "supc++",
        "supc++_nano", "c++", "c++abi", "unwind", "pthread", "dl", "rt", "atomic", "clang_rt.builtins", "compiler-rt", "semihost",
    };

    /// <summary>Could a link in the log take <paramref name="rel"/>'s object whole though no command in it compiles the file?</summary>
    public bool MayLinkUncompiled(string rel) => UncompiledLinkedWhole(new[] { rel })(rel);

    /// <summary>Of <paramref name="rels"/>, source files no command in the log compiles, those a link could take the object
    /// of whole: one the links take that the log didn't write is named after it (<c>a.o</c>, <c>a.obj</c>, <c>a.c.o</c>).
    /// Of several files with the name (a copy per chip), the ones whose directories best match the object's (out/drv/a/x.o
    /// is drv/a/x.c's, not drv/b/x.c's). All of them when no link was read whole. Any other is in an image only from an
    /// archive the log didn't build (<see cref="ArchiveMayHoldUncompiled"/>), and only if the image refers to it.</summary>
    public Func<string, bool> UncompiledLinkedWhole(IEnumerable<string> rels)
    {
        if (InputsNotFromLog < 0) return _ => true;
        static string[] Dirs(string p) => (Path.GetDirectoryName(p) ?? "").Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        var byObjectName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in rels)
        {
            var name = Path.GetFileName(rel);
            var stem = Path.GetFileNameWithoutExtension(rel);
            foreach (var o in new[] { stem + ".o", stem + ".obj", name + ".o", name + ".obj" }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!byObjectName.TryGetValue(o, out var l)) byObjectName[o] = l = new List<string>();
                l.Add(rel);
            }
        }
        var linked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var obj in _objectsNotFromLog)
        {
            if (!byObjectName.TryGetValue(Path.GetFileName(obj), out var candidates)) continue;   // a prebuilt object
            var od = Dirs(obj);
            int Score(string rel)
            {
                var rd = Dirs(rel);
                var k = 0;
                while (k < rd.Length && k < od.Length && string.Equals(rd[^(k + 1)], od[^(k + 1)], StringComparison.OrdinalIgnoreCase)) k++;
                return k;
            }
            var best = candidates.Max(Score);
            linked.UnionWith(candidates.Where(c => Score(c) == best));
        }
        return linked.Contains;
    }

    static readonly string[] ObjectExts = { ".o", ".obj" };
    static readonly string[] ArchiveExts = { ".a", ".lib" };

    /// <param name="compiles">The log's compiles.</param>
    /// <param name="steps">The log's link and archive commands.</param>
    /// <param name="fullDir">A command's directory as written to a full path (relative ones against the carve root).</param>
    /// <param name="relOf">A compile's file relative to the carve root, or null outside it.</param>
    /// <param name="root">The carve root as a full path, for <see cref="InputsNotFromLog"/>; without it that stays -1.</param>
    public LinkModel(IEnumerable<CompileCommand> compiles, IEnumerable<BuildLogScraper.ToolStep> steps,
                     Func<string, string> fullDir, Func<CompileCommand, string?> relOf, string? root = null)
    {
        var stepList = steps.ToList();
        var links = stepList.Where(s => s.Kind == BuildLogScraper.ToolStepKind.Link).ToList();
        Links = links.Count;
        // Nothing to go on, or a link we can't read whole: every file stays Unknown.
        if (links.Count == 0 || links.Any(l => l.Incomplete)) return;

        string? Full(string d, string p)
        {
            try { return Key(Path.GetFullPath(Path.IsPathFullyQualified(p) ? p : Path.Combine(fullDir(d), p))); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        }
        // A linked file's path as the log spelled it (keys are upper-cased on Windows), to name it to the user.
        var spelled = new Dictionary<string, string>(StringComparer.Ordinal);
        void Spell(string key, string d, string p)
        {
            if (!spelled.ContainsKey(key)) spelled[key] = Path.GetFullPath(Path.IsPathFullyQualified(p) ? p : Path.Combine(fullDir(d), p));
        }

        // Objects each source compiled to; and sources a link compiles itself.
        var objectsOf = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var sourceRel = new Dictionary<string, string>(StringComparer.Ordinal);   // full source -> rel
        var unmapped = new HashSet<string>(StringComparer.Ordinal);               // rels with a compile whose object we can't tell
        var tools = links.Select(l => (l.Directory, l.Tool)).ToList();   // where the toolchain is installed: its files aren't the build's
        var preprocessed = new Dictionary<string, string>(StringComparer.Ordinal);   // full .i an -E run wrote -> its source's rel
        foreach (var cc in compiles)
        {
            if (cc.Driver is { } drv) tools.Add((cc.Directory, drv));
            if (relOf(cc) is not { } rel) continue;
            if (Full(cc.Directory, cc.File) is { } fs) sourceRel[fs] = rel;
            if (cc.Arguments.Contains("-E"))
            {
                if (PreprocessedTo(cc.Arguments) is { } pi && Full(cc.Directory, pi) is { } pf) preprocessed[pf] = rel;
                continue;
            }
            if (!cc.Arguments.Contains("-c")) continue;   // a compile-and-link: the link step names the source
            var o = ObjectOf(cc);
            var full = o is null ? null : Full(cc.Directory, o);
            if (full is null) { unmapped.Add(rel); continue; }
            if (!objectsOf.TryGetValue(rel, out var set)) objectsOf[rel] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(full);
        }
        // -c runs on a file the build wrote (a .i from an -E run): their objects are the build's, credited to the source
        // the .i was preprocessed from.
        var madeFromOwnFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in stepList.Where(s => s.Kind == BuildLogScraper.ToolStepKind.Compile))
        {
            tools.Add((s.Directory, s.Tool));
            var input = InputOf(s.Arguments);
            var o = OutputOf(s.Arguments) ?? (input is null ? null : Path.ChangeExtension(Path.GetFileName(input), ".o"));
            if (o is null || Full(s.Directory, o) is not { } full) continue;
            madeFromOwnFiles.Add(full);
            if (input is not null && Full(s.Directory, input) is { } fi && preprocessed.TryGetValue(fi, out var rel))
            {
                if (!objectsOf.TryGetValue(rel, out var set)) objectsOf[rel] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(full);
            }
        }

        var members = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var s in stepList.Where(s => s.Kind == BuildLogScraper.ToolStepKind.Archive))
        {
            if (s.Incomplete) return;
            var a = s.Arguments.ToList();
            var i = 0;
            while (i < a.Count && a[i].StartsWith("--", StringComparison.Ordinal)) i += a[i] is "--plugin" or "--target" ? 2 : 1;
            if (i + 1 >= a.Count) continue;
            var op = a[i].TrimStart('-');
            if (op.IndexOfAny(new[] { 'd', 'x', 't', 'p' }) >= 0) continue;   // delete, extract, list, print
            if (Full(s.Directory, a[i + 1]) is not { } archive) continue;
            if (!members.TryGetValue(archive, out var m)) members[archive] = m = new HashSet<string>(StringComparer.Ordinal);
            foreach (var x in a.Skip(i + 2))
                if (!x.StartsWith('-') && Full(s.Directory, x) is { } f) { m.Add(f); Spell(f, s.Directory, x); }
        }

        var direct = new HashSet<string>(StringComparer.Ordinal);       // objects and sources a link takes whole
        var searched = new HashSet<string>(StringComparer.Ordinal);     // members of archives a link searches
        var archivesSearched = new HashSet<string>(StringComparer.Ordinal);
        // -l libraries no archive command built: an existing file is read as an archive named on the line; one found
        // nowhere is judged below by its -L directories (an up-to-date library of the build's own isn't in its log).
        var unresolvedLibs = new List<(string Name, List<string> Dirs)>();
        var sysroots = new HashSet<string>(StringComparer.Ordinal);   // the links' --sysroot: the toolchain's libraries are there
        foreach (var l in links)
        {
            var a = l.Arguments;
            var libDirs = new List<string>();
            for (var i = 0; i < a.Count; i++)
            {
                if (a[i] == "-L" && i + 1 < a.Count) libDirs.Add(a[++i]);
                else if (a[i].StartsWith("-L", StringComparison.Ordinal) && a[i].Length > 2) libDirs.Add(a[i][2..]);
                else if (a[i] is "--sysroot" or "-isysroot" && i + 1 < a.Count) { if (Full(l.Directory, a[++i]) is { } sr) sysroots.Add(sr); }
                else if (a[i].StartsWith("--sysroot=", StringComparison.Ordinal) && Full(l.Directory, a[i][10..]) is { } sr) sysroots.Add(sr);
            }
            var whole = false;
            void Archive(string full)
            {
                if (!members.TryGetValue(full, out var m)) return;   // a library the log didn't build (system, prebuilt)
                archivesSearched.Add(full);
                (whole ? direct : searched).UnionWith(m);
            }
            void LinkerArg(string x)
            {
                if (x is "--whole-archive" or "-whole-archive") whole = true;
                else if (x is "--no-whole-archive" or "-no-whole-archive") whole = false;
            }
            void Library(string name)
            {
                var files = LibraryFiles(name);
                foreach (var d in libDirs)
                    foreach (var f in files)
                        if (Full(l.Directory, Path.Combine(d, f)) is { } full && members.ContainsKey(full)) { Archive(full); return; }
                foreach (var d in libDirs)
                    foreach (var f in files)
                        if (Full(l.Directory, Path.Combine(d, f)) is { } full && File.Exists(full)) { direct.Add(full); Spell(full, l.Directory, Path.Combine(d, f)); return; }
                unresolvedLibs.Add((name, libDirs.Select(d => Full(l.Directory, d)).Where(d => d is not null).Select(d => d!.TrimEnd('\\', '/')).ToList()));
            }
            for (var i = 0; i < a.Count; i++)
            {
                var x = a[i];
                if (x is "-o" or "-T" or "-Map" or "-e" or "-u" or "-x" or "-MF" or "-MT" or "-MQ" or "-include" or "-isystem"
                         or "-I" or "-D" or "-U" or "-L" or "--entry" or "--undefined" or "--script" or "-z" or "--sysroot" or "-isysroot") { i++; continue; }
                if (x == "-Xlinker" && i + 1 < a.Count) { LinkerArg(a[++i]); continue; }
                if (x.StartsWith("-Wl,", StringComparison.Ordinal)) { foreach (var p in x[4..].Split(',')) LinkerArg(p); continue; }
                if (x == "-l" && i + 1 < a.Count) { Library(a[++i]); continue; }
                if (x.StartsWith("-l", StringComparison.Ordinal) && x.Length > 2) { Library(x[2..]); continue; }
                if (x.StartsWith('-')) { LinkerArg(x); continue; }
                if (Full(l.Directory, x) is not { } full) continue;
                if (members.ContainsKey(full)) Archive(full);
                else { direct.Add(full); Spell(full, l.Directory, x); }
            }
        }
        ArchivesSearched = archivesSearched.Count;

        if (root is not null)
        {
            var made = new HashSet<string>(objectsOf.Values.SelectMany(o => o), StringComparer.Ordinal);
            made.UnionWith(madeFromOwnFiles);
            made.UnionWith(members.Keys);
            var outDirs = made.Select(Path.GetDirectoryName).Where(d => d is not null).Select(d => d!).ToHashSet(StringComparer.Ordinal);
            var rootKey = Key(Path.GetFullPath(root)).TrimEnd('\\', '/');
            bool InRoot(string full) => full.StartsWith(rootKey, StringComparison.Ordinal) && full.Length > rootKey.Length
                                        && full[rootKey.Length] is '\\' or '/';
            bool HasExt(string full, string[] exts) => exts.Any(e => full.EndsWith(e, StringComparison.OrdinalIgnoreCase));
            // A toolchain's own objects (crt start/end files) link from its install directory, which may sit in the root
            // or where the build writes: they are never a compile the log skipped.
            var toolRoots = ToolchainRoots(tools, Full, rootKey, made.Concat(sourceRel.Keys));
            bool InToolchain(string full) => toolRoots.Any(t => full.StartsWith(t, StringComparison.Ordinal) && full.Length > t.Length
                                                                && full[t.Length] is '\\' or '/');
            var candidates = direct.Concat(searched).Distinct(StringComparer.Ordinal)
                .Where(full => !made.Contains(full) && !sourceRel.ContainsKey(full)).ToList();
            InputsFromToolchain = candidates.Count(InToolchain);
            var notFromLog = candidates.Where(full => !InToolchain(full)
                && (HasExt(full, ObjectExts) ? InRoot(full) || outDirs.Contains(Path.GetDirectoryName(full) ?? "")
                    : HasExt(full, ArchiveExts) && outDirs.Contains(Path.GetDirectoryName(full) ?? ""))).ToList();
            // A library found nowhere, searched in a directory of the build's (in the root, or where it writes): a prebuilt
            // one would be on disk, so the build made it in an earlier run, from sources this log may not compile. A
            // toolchain's runtime libraries are searched there too and are not: a known name, or one the toolchain's install
            // or the link's --sysroot holds.
            var libRoots = toolRoots.Concat(sysroots.Select(s => s.TrimEnd('\\', '/'))
                .Where(s => s.Length >= 3 && s != rootKey && !rootKey.StartsWith(s + "\\", StringComparison.Ordinal)
                            && !rootKey.StartsWith(s + "/", StringComparison.Ordinal))).Distinct(StringComparer.Ordinal).ToList();
            var inToolchainLib = new Dictionary<string, bool>(StringComparer.Ordinal);
            bool ToolchainLibrary(string name)
            {
                if (RuntimeLibs.Contains(name)) return true;
                if (!inToolchainLib.TryGetValue(name, out var found))
                    inToolchainLib[name] = found = LibraryFiles(name).Any(f => libRoots.Any(r => HoldsFile(r, f)));
                return found;
            }
            var libsBuildDir = unresolvedLibs.Where(u => u.Dirs.Any(d => d == rootKey || InRoot(d) || outDirs.Contains(d))).ToList();
            InputsFromToolchain += libsBuildDir.Count(u => ToolchainLibrary(u.Name));
            var libsNotFromLog = libsBuildDir.Where(u => !ToolchainLibrary(u.Name)).Select(u => u.Name).ToList();
            _unresolvedLibraryNames.AddRange(libsNotFromLog.Distinct(StringComparer.Ordinal));
            UnresolvedLibraries = libsNotFromLog.Count;
            InputsNotFromLog = notFromLog.Count + libsNotFromLog.Count;
            ArchivesNotFromLog = notFromLog.Count(f => HasExt(f, ArchiveExts)) + libsNotFromLog.Count;
            _objectsNotFromLog.AddRange(notFromLog.Where(f => HasExt(f, ObjectExts)));
            _inputsNotFromLog.AddRange(notFromLog.Select(k => spelled.GetValueOrDefault(k, k)));
        }

        foreach (var (full, rel) in sourceRel)
            if (direct.Contains(full)) _status[rel] = LinkStatus.Linked;
        foreach (var (rel, objs) in objectsOf)
        {
            if (_status.ContainsKey(rel) || unmapped.Contains(rel)) continue;
            if (objs.Any(direct.Contains)) _status[rel] = LinkStatus.Linked;
            else if (objs.All(searched.Contains)) _status[rel] = LinkStatus.ArchiveOnly;
        }
    }

    /// <summary>How <paramref name="rel"/>'s code gets into the image.</summary>
    public LinkStatus StatusOf(string rel) => _status.TryGetValue(rel, out var s) ? s : LinkStatus.Unknown;

    /// <summary>The object a <c>-c</c> compile writes: its <c>-o</c>, else the source's name with <c>.o</c> in the
    /// command's directory; null for an MSVC-style command (<c>/Fo</c>), which this doesn't read.</summary>
    static string? ObjectOf(CompileCommand cc)
    {
        var a = cc.Arguments;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] == "-o") return i + 1 < a.Count ? a[i + 1] : null;
            if (a[i].StartsWith("-o", StringComparison.Ordinal) && a[i].Length > 2) return a[i][2..];
            if (a[i].StartsWith("/Fo", StringComparison.OrdinalIgnoreCase) || a[i].StartsWith("-Fo", StringComparison.Ordinal)) return null;
        }
        return Path.ChangeExtension(Path.GetFileName(cc.File), ".o");
    }

    /// <summary>The file names a <c>-l</c> of <paramref name="name"/> finds.</summary>
    static string[] LibraryFiles(string name) =>
        name.StartsWith(':') ? new[] { name[1..] } : new[] { $"lib{name}.a", $"{name}.lib", $"lib{name}.lib" };

    /// <summary>Does <paramref name="dir"/> or a directory below it (a few levels: lib/, lib/clang/17/lib/baremetal/)
    /// hold <paramref name="file"/>?</summary>
    static bool HoldsFile(string dir, string file)
    {
        try
        {
            return Directory.Exists(dir) && Directory.EnumerateFiles(dir, file, new EnumerationOptions
                { RecurseSubdirectories = true, MaxRecursionDepth = 6, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive }).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    // Options of a compiler driver that take the next argument.
    static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal)
    {
        "-o", "-x", "-I", "-D", "-U", "-include", "-imacros", "-isystem", "-iquote", "-idirafter", "-isysroot", "--sysroot",
        "-MF", "-MT", "-MQ", "-target", "-arch", "-Xclang", "-Xassembler", "-Xlinker", "-Xpreprocessor", "-mllvm", "-T", "-L",
    };

    /// <summary>The file a driver run reads: its one argument that isn't an option or an option's value.</summary>
    static string? InputOf(IReadOnlyList<string> a)
    {
        for (var i = 0; i < a.Count; i++)
        {
            if (ValueOptions.Contains(a[i]) || a[i] is ">" or ">>") { i++; continue; }
            if (a[i].StartsWith('-') || a[i].StartsWith('>')) continue;
            return a[i];
        }
        return null;
    }

    /// <summary>A driver run's <c>-o</c>, or null.</summary>
    static string? OutputOf(IReadOnlyList<string> a)
    {
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] == "-o") return i + 1 < a.Count ? a[i + 1] : null;
            if (a[i].StartsWith("-o", StringComparison.Ordinal) && a[i].Length > 2) return a[i][2..];
        }
        return null;
    }

    /// <summary>Where an <c>-E</c> run writes: its <c>-o</c>, else the file its output is redirected to (<c>&gt; x.i</c>).</summary>
    static string? PreprocessedTo(IReadOnlyList<string> a)
    {
        if (OutputOf(a) is { } o) return o;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] is ">" or "1>") return i + 1 < a.Count ? a[i + 1] : null;
            if (a[i].Length > 1 && a[i][0] == '>' && a[i][1] != '>') return a[i][1..];
        }
        return null;
    }

    /// <summary>Install directories of the tools a log runs: the directory above a <c>bin</c>, else the tool's own; a bare
    /// name is looked up on PATH. One that is, or holds, the root, or holds a file the build compiles or makes, is left
    /// out: it can't tell the toolchain's files from the build's.</summary>
    static List<string> ToolchainRoots(IEnumerable<(string Dir, string Tool)> tools, Func<string, string, string?> full, string rootKey,
                                       IEnumerable<string> buildFiles)
    {
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (dir, tool) in tools.Distinct())
        {
            string? path = null;
            if (tool.IndexOfAny(new[] { '/', '\\' }) >= 0) path = full(dir, tool);
            else
                foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    var c = Path.Combine(d, tool);
                    if (File.Exists(c) || (OperatingSystem.IsWindows() && File.Exists(c + ".exe"))) { path = full(d, tool); break; }
                }
            if (Path.GetDirectoryName(path) is not { Length: > 0 } bin) continue;
            var install = Path.GetFileName(bin).Equals("bin", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(bin) : bin;
            if (install is null) continue;
            install = install.TrimEnd('\\', '/');
            if (install.Length < 3 || rootKey == install || rootKey.StartsWith(install + "\\", StringComparison.Ordinal)
                || rootKey.StartsWith(install + "/", StringComparison.Ordinal)) continue;
            roots.Add(install);
        }
        // One the build compiles in or writes to (a tool kept beside the output) isn't only the toolchain's: left out.
        if (roots.Count > 0)
            foreach (var f in buildFiles)
                roots.RemoveWhere(t => f.StartsWith(t, StringComparison.Ordinal) && f.Length > t.Length && f[t.Length] is '\\' or '/');
        return roots.ToList();
    }

    static string Key(string full) => OperatingSystem.IsWindows() ? full.Replace('/', '\\').ToUpperInvariant() : full;
}
