using System.Reflection;
using CodeCarver.Core.Diagnostics;
using CodeCarver.Core.Emit;
using CodeCarver.Core.Frontend;
using CodeCarver.Core.Graph;
using CodeCarver.Core.Preprocess;
using CodeCarver.Core.Reachability;
using CodeCarver.Core.Roots;
using CodeCarver.Frontend;

namespace CodeCarver.Cli;

/// <summary>
/// The <c>carve</c> subcommand. Extracted from the top-level <c>Program</c> so it can be driven IN-PROCESS
/// via <see cref="Run"/> with injected <see cref="TextWriter"/>s: coverlet only instruments in-process code,
/// so the process-spawning CLI integration tests validate behavior but don't MEASURE it — an in-process
/// entry point lets the test suite exercise (and measure) the whole pipeline. <c>Program</c>'s dispatcher is
/// a thin wrapper over <see cref="Run"/>.
/// </summary>
public static class CarveCommand
{
    /// <summary>The static header carve's time limit when <c>[advanced] headerCarveMinutes</c> is unset. Past it the big
    /// headers stay whole: work's 1.0.345 max stage read them for 2 hours and dropped none.</summary>
    const long DefaultHeaderCarveMinutes = 30;

    /// <summary>An exe given as a path, or a bare name found on PATH (with <c>.exe</c> on Windows); null if neither.</summary>
    internal static string? FindExe(string exe)
    {
        if (File.Exists(exe)) return Path.GetFullPath(exe);
        if (Path.GetDirectoryName(exe) is not ("" or null)) return null;
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            foreach (var ext in OperatingSystem.IsWindows() ? new[] { ".exe", "" } : new[] { "" })
            {
                try { var p = Path.Combine(d, exe + ext); if (File.Exists(p)) return p; } catch (ArgumentException) { }
            }
        return null;
    }

    /// <summary>
    /// Run a carve. <paramref name="args"/> is the full argv (<c>args[0]=="carve"</c>, <c>args[1]</c> = source
    /// dir). Output goes to the injected writers (Console in production, a capture buffer under test). Wraps the
    /// core with the crash-diagnostic safety net that used to live in the dispatcher: an UNEXPECTED exception
    /// must not dump a raw stack trace — report cleanly and, if a diagnostic report exists, still write a
    /// source-free package capturing the failure so a crash is diagnosable too.
    /// </summary>
    /// <summary>Saved beside a stage's carved/ folder, the output of building that tree: the next carve writes up its errors.</summary>
    public const string BuildOutputFile = "build-output.txt";

    private static readonly System.Text.RegularExpressions.Regex Identifier =
        new(@"[A-Za-z_]\w*", System.Text.RegularExpressions.RegexOptions.Compiled);

    // Sources a compile names its object for (foo.c -> foo.o / foo.c.o / foo.obj), for telling a shipped object from a
    // skipped compile's.
    private static readonly HashSet<string> SourceStemExts = new(StringComparer.OrdinalIgnoreCase)
        { ".c", ".cc", ".cpp", ".cxx", ".c++", ".s", ".S", ".asm", ".m", ".mm" };
    // foo.o, foo.c.o, foo.obj, foo.c.obj -> foo.
    internal static string ObjectStem(string objectName)
    {
        var stem = Path.GetFileNameWithoutExtension(objectName);
        return SourceStemExts.Contains(Path.GetExtension(stem)) ? Path.GetFileNameWithoutExtension(stem) : stem;
    }

    public static int Run(string[] args, TextWriter @out, TextWriter err)
    {
        try { return RunCore(args, @out, err); }
        catch (Exception ex)
        {
            err.WriteLine($"carve failed unexpectedly: {ex.GetType().Name}: {ex.Message}");
            // Auto-diagnose ANY unhandled crash: a one-time failure shouldn't force the
            // user to reproduce it just to capture a report. Write it to a default
            // temp path. Source-free, so it's always safe to auto-write and safe to share.
            if (DiagState.Report is { } rpt)
            {
                rpt.SetFailure(ex);
                var dp = DiagState.Path ?? DiagState.DefaultPath
                         ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CodeCarver_crash.zip");
                if (rpt.TryWritePackage(dp, out var zp, out var derr))
                    err.WriteLine($"  diag    : diagnostic package written -> {zp}\n"
                        + "            it contains no source (only what the tool did) — send this file to report the bug.");
                else
                    err.WriteLine($"  warn    : could not write diagnostic package ({derr})");
            }
            return 1;
        }
    }

    // The build stamps the git commit into AssemblyInformationalVersion (see the .csproj StampGitSha target),
    // so this is `<Version>+<sha>` (or `+<sha>-dirty`) -- a pulled build reports EXACTLY what was built, which
    // is what a work-machine session should cite instead of a bare commit. Falls back to the bare version if a
    // build had no git (offline).
    internal static string Version()
    {
        var info = System.Reflection.Assembly.GetExecutingAssembly()
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return string.IsNullOrEmpty(info) ? "1.0.0" : info;
    }

    /// <summary>
    /// `init [path]` — write the annotated TOML config template (the redesigned config; see redesign-spec-v2).
    /// Defaults to <c>carve.toml</c>. Refuses to overwrite an existing file (so you can't clobber an edited
    /// config). This is the one-liner that bootstraps a carve: write it, fill it in, then
    /// <c>carve &lt;source-dir&gt; --config carve.toml</c>.
    /// </summary>
    public static int Init(string[] args, TextWriter @out, TextWriter err)
    {
        if (args.Length > 2 || (args.Length == 2 && args[1].StartsWith('-')))
        {
            err.WriteLine("usage: init [path]   (writes an annotated carve.toml; default path: carve.toml)");
            return 2;
        }
        var path = args.Length > 1 ? args[1] : "carve.toml";
        if (File.Exists(path))
        {
            err.WriteLine($"'{path}' already exists — refusing to overwrite. Delete it or choose another path.");
            return 2;
        }
        try
        {
            File.WriteAllText(path, ConfigLoader.Template);
            @out.WriteLine($"wrote {path}");
            @out.WriteLine($"edit it, then run:  carve <source-dir> --config {path}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException or System.Security.SecurityException)
        {
            err.WriteLine($"could not write '{path}' ({ex.GetType().Name}: {ex.Message})");
            return 2;
        }
    }

    static int RunCore(string[] args, TextWriter @out, TextWriter err)
    {
        err = TextWriter.Synchronized(err);   // the heartbeat writes from a timer thread
        // carve <source-dir> --config carve.toml [--stage <name>] [--why <symbol>] [--emit-from <analysis output>]
        if (args.Length < 2 || !Directory.Exists(args[1]))
        {
            err.WriteLine("usage: carve <source-dir> --config carve.toml [--stage <name>] [--why <symbol>] [--emit-from <analysis output>]");
            err.WriteLine("       run 'init' to write an annotated carve.toml.");
            return 2;
        }
        var dir = args[1];

        string? configPath = null, stageName = null, whySymbol = null, emitFrom = null;
        for (var i = 2; i < args.Length; i++)
        {
            if (args[i] == "--config" && i + 1 < args.Length) configPath = args[++i];
            else if (args[i] == "--stage" && i + 1 < args.Length) stageName = args[++i];
            else if (args[i] == "--why" && i + 1 < args.Length) whySymbol = args[++i];
            else if (args[i] == "--emit-from" && i + 1 < args.Length) emitFrom = args[++i];
            else
            {
                err.WriteLine($"unknown or incomplete option '{args[i]}'. usage: carve <source-dir> --config carve.toml "
                    + "[--stage <name>] [--why <symbol>] [--emit-from <analysis output>].  Everything else lives in the config — run 'init' for a template.");
                return 2;
            }
        }
        if (configPath is null) { err.WriteLine("carve needs --config <carve.toml>. Run 'init' to create one."); return 2; }

        // Load + validate the TOML config, then resolve it (union selected builds/runs, derive world, pick stages).
        var loaded = ConfigLoader.Load(configPath);
        foreach (var w in loaded.Warnings) err.WriteLine($"  warn    : {w}");
        if (loaded.Config is null) { foreach (var e in loaded.Errors) err.WriteLine(e); return 2; }
        var resolution = CarveResolver.Resolve(loaded.Config, stageName);
        if (resolution.Carve is null) { foreach (var e in resolution.Errors) err.WriteLine(e); return 2; }
        var cv = resolution.Carve;

        // Resolved config -> engine inputs.
        var roots = cv.EntryPoints.ToArray();
        // Effective carve grammar. A mixed C+C++ tree is carved as ONE graph using the C++ grammar: it is a
        // superset of C, so plain-C files parse under it (any C-not-C++ region degrades to keep-whole — sound),
        // and both languages' symbols/calls land in a single graph so reachability crosses the C/C++ boundary
        // (a C root reaching a C++ `extern "C"` callee, and vice versa). The resolver already guarantees a
        // multi-language set is the C family only.
        var lang = cv.Languages.Contains("cpp") ? "cpp" : cv.Languages[0];
        if (cv.Languages.Count > 1)
            err.WriteLine($"  note    : languages [{string.Join(", ", cv.Languages)}] -> one graph via the C++ grammar "
                + "(superset of C); reachability crosses the C/C++ boundary.");
        var defineSpecs = cv.Defines.ToList();
        var buildLogs = cv.BuildLogs.ToList();
        var closedWorld = cv.ClosedWorld;
        var excludeDirs = cv.ExcludeDirectories.ToList();
        var auxGlobs = cv.ForceKeepFiles.ToList();          // forceKeepFiles
        var probeCompiler = cv.Compilers.Count > 0 ? cv.Compilers[0] : null;
        var traceList = cv.RunTraceLogs.ToList();           // function-execution trace(s)
        var buildFileTraces = cv.BuildTraceFiles.ToList();
        var runFileTraces = cv.RunTraceFiles.ToList();
        var outputDirectory = cv.OutputDirectory;
        // [advanced] pathMap: rewrite a path captured elsewhere (CI agent, other drive) onto the carve root.
        // "to" is relative to the carve root (review T3).
        string MapPath(string p)
        {
            foreach (var (from, to) in cv.PathMap)
            {
                var pf = p.Replace('\\', '/');
                var ff = from.Replace('\\', '/').TrimEnd('/');
                if (!pf.StartsWith(ff, StringComparison.OrdinalIgnoreCase) || (pf.Length > ff.Length && pf[ff.Length] != '/')) continue;
                var target = Path.IsPathFullyQualified(to) ? to : Path.Combine(Path.GetFullPath(args[1]), to);
                return Path.GetFullPath(Path.Combine(target, pf[ff.Length..].TrimStart('/')));
            }
            return p;
        }

        // Fixed, auto-handled settings (no longer user-facing flags).
        var pruneGarbage = cv.PruneGarbage; // auto-exclude provable non-inputs; forceKeepFiles un-drops one, [advanced] pruneGarbage = false all (RB15)
        long maxParseBytes = cv.MaxParseBytes ?? 20_000_000;            // [advanced] escape hatches
        int? parseTimeoutMs = cv.ParseTimeout is { } pt ? pt * 1000 : null;
        int? maxSymbolsPerFile = cv.MaxSymbolsPerFile;
        // Per-stage; declared here for the diag snapshot, set inside the emit loop.
        var prune = false;
        var pruneHeaders = false;

        // Fail fast if any referenced INPUT file is missing (a typo'd path must not carve with less than intended).
        {
            var inputFiles = buildLogs.Concat(traceList).Concat(buildFileTraces).Concat(runFileTraces).Concat(cv.RunLineCoverage)
                                      .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var missing = inputFiles.Where(f => !File.Exists(f))
                                    .Concat(cv.UsedMacros.Where(f => !File.Exists(f) && !Directory.Exists(f))).ToList();
            // Conflicts the config alone shows, before the scan and the preprocess they would otherwise wait for.
            if (cv.PpTraces.Count > 1)
            {
                err.WriteLine($"the selected builds name {cv.PpTraces.Count} different ppTrace exes; one carve runs one: {string.Join(", ", cv.PpTraces)}");
                return 2;
            }
            if (cv.PpTraces.Count > 0 && cv.UsedMacros.Count > 0)
            {
                err.WriteLine("ppTrace and usedMacros both say what the compiles used: set one of them.");
                return 2;
            }
            if ((cv.PpTraces.Count > 0 || cv.UsedMacros.Count > 0) && buildLogs.Count == 0)
            {
                err.WriteLine(cv.PpTraces.Count > 0
                    ? "ppTrace runs the build log's compile commands: set buildLogs in the same [builds.X]."
                    : "usedMacros needs the build log the files came from: set buildLogs in the same [builds.X].");
                return 2;
            }
            if (cv.PpTraces.FirstOrDefault(p => FindExe(p) is null) is { } noPpTrace)
            {
                err.WriteLine($"ppTrace: {noPpTrace} not found. Install the LLVM release your build's Clang comes from; pp-trace is in its bin folder.");
                return 2;
            }
            if (missing.Count > 0)
            {
                err.WriteLine($"missing {missing.Count} input file(s) referenced in the config — fix the path(s):");
                foreach (var m in missing) err.WriteLine($"  not found: {m}");
                return 2;
            }
        }

        // outputDirectory must be OUTSIDE the source tree (we write a complete tree there, atomically). Because
        // it's disjoint from source, our own codecarver/ output is never under the scanned tree — no need to
        // exclude it by name (and excluding a bare "codecarver" would wrongly match a repo/path segment of that name).
        string outputFull;
        try { outputFull = Path.GetFullPath(outputDirectory); }
        catch (Exception ex) { err.WriteLine($"outputDirectory '{outputDirectory}' is not a usable path ({ex.GetType().Name}: {ex.Message})"); return 2; }
        if (OutputPath.Overlaps(dir, outputFull))
        { err.WriteLine($"outputDirectory must be OUTSIDE the source tree (source '{Path.GetFullPath(dir)}' overlaps '{outputFull}')."); return 2; }
        if (File.Exists(outputFull))
        { err.WriteLine($"outputDirectory '{outputFull}' is a file, not a directory."); return 2; }
        // [advanced] cacheEnabled: the cacheDirectory is written by the run, so never inside the tree it reads, and it
        // must be usable before the work, not found unwritable at the end of a long run.
        if (cv.CacheDirectory is { } cacheDir)
        {
            if (OutputPath.Overlaps(dir, cacheDir))
            { err.WriteLine($"cacheDirectory must be OUTSIDE the source tree (source '{Path.GetFullPath(dir)}' overlaps '{cacheDir}')."); return 2; }
            if (File.Exists(cacheDir))
            { err.WriteLine($"cacheDirectory '{cacheDir}' is a file, not a directory."); return 2; }
            try { Directory.CreateDirectory(cacheDir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { err.WriteLine($"cacheDirectory '{cacheDir}' can't be created ({ex.GetType().Name}: {ex.Message})."); return 2; }
        }
        // Never replace a directory CodeCarver did not create (review O1): each stage writes <base>/carved and
        // <base>/codecarver; an existing non-empty one is only ours if <base> carries the output marker. Checked
        // before any work so a long analysis can't end by destroying someone's files.
        foreach (var st in cv.AnalysisOnly && emitFrom is null ? new[] { "" } : cv.Stages.Select(x => x.Name).ToArray())
        {
            var b = st.Length == 0 ? outputFull : Path.Combine(outputFull, st);
            foreach (var sub in new[] { "carved", "codecarver" })
            {
                var d = Path.Combine(b, sub);
                if (StagedOutput.IsSafeToReplace(d)) continue;
                err.WriteLine($"outputDirectory: '{d}' exists, is not empty, and was not written by CodeCarver "
                    + $"(no {StagedOutput.MarkerName} in '{b}') — refusing to replace it. Choose another outputDirectory or remove it yourself.");
                return 2;
            }
        }

        // [advanced] mirrorOf: the carve root is a local copy of that tree (often a share, slow to read). Carving a copy
        // that has drifted would give a carve of the wrong tree with nothing to show it, so the two are compared by
        // listing first (size + last-write time, nothing read) and any difference stops the run before the work.
        CodeCarver.Core.Util.MirrorCheck.Result? mirror = null;
        if (cv.MirrorOf is { } mirrorOf)
        {
            if (!Directory.Exists(mirrorOf)) { err.WriteLine($"mirrorOf: '{mirrorOf}' is not a directory (or can't be reached)."); return 2; }
            if (OutputPath.Overlaps(dir, mirrorOf)) { err.WriteLine($"mirrorOf: '{mirrorOf}' overlaps the carve root '{Path.GetFullPath(dir)}'; it names the tree the carve root was copied FROM."); return 2; }
            var segs = excludeDirs.Select(x => "/" + x.Replace('\\', '/').Trim('/') + "/").ToList();
            mirror = CodeCarver.Core.Util.MirrorCheck.Compare(dir, mirrorOf, segs);
            if (mirror.Differences > 0)
            {
                err.WriteLine($"mirrorOf: the carve root does not match '{mirrorOf}': {mirror.Missing.Count} missing, {mirror.Extra.Count} extra, "
                    + $"{mirror.Changed.Count} changed (size or last-write time) of {mirror.Files} file(s). Copy it again (only the "
                    + "differences are copied, see USAGE.md) and rerun. First ones:");
                foreach (var (what, list) in new[] { ("missing", mirror.Missing), ("extra", mirror.Extra), ("changed", mirror.Changed) })
                    foreach (var p in list.Take(10)) err.WriteLine($"  {what}: {p}");
                return 2;
            }
        }

        // A stop file is this run's or none: one an earlier run left must not be read as this run's numbers.
        var stoppedSummaryPath = Path.Combine(outputFull, "codecarver", StoppedSummaryFile);
        try { File.Delete(stoppedSummaryPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        // Materialize a prior analysis-only run's plan without parsing (see EmitFrom).
        if (emitFrom is not null) return EmitFrom.Run(dir, cv, emitFrom, Version(), @out, err);
        // The analysis run fingerprints the source tree BEFORE reading it: a file edited during a long run must
        // make --emit-from refuse, which a fingerprint taken at the end would miss.
        var sourceAtStart = cv.AnalysisOnly ? EmitFrom.SourceHash(dir) : default;

        // Diagnostic collector for this run: a source-free snapshot (version/env/params/stats/warnings/timings)
        // written to ONE shareable .zip on an unhandled failure (the
        // top-level handler in the dispatcher reads DiagState). Cheap to build unconditionally so breadcrumbs
        // accumulate; only WRITTEN on a crash. Paths are redacted at write time (no username leaks).
        var diag = DiagnosticReport.Start();
        DiagState.Report = diag;
        DiagState.Path = null;          // no --diag flag; an unexpected failure still auto-writes to DefaultPath
        // Where an auto-written package lands on an unhandled crash. Session-stamped so concurrent runs don't collide.
        DiagState.DefaultPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"CodeCarver_diag_{diag.SessionId}.zip");
        diag.Set("codecarverVersion", Version());
        diag.Set("os", System.Runtime.InteropServices.RuntimeInformation.OSDescription);
        diag.Set("runtime", System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
        diag.Set("processArch", System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString());
        // System capacity — source-free numbers that matter for the failures we actually see (the 90 GB OOM
        // class): core count, memory available to the process, and free/total space on the source volume.
        diag.Set("cpuCores", Environment.ProcessorCount);
        try { diag.Set("totalMemoryBytes", GC.GetGCMemoryInfo().TotalAvailableMemoryBytes); } catch { /* best effort */ }
        try
        {
            var drive = new DriveInfo(System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(dir))!);
            diag.Set("sourceDriveFreeBytes", drive.AvailableFreeSpace);
            diag.Set("sourceDriveTotalBytes", drive.TotalSize);
        }
        catch { /* a network share / odd root may refuse — omit rather than fail */ }
        // Toolchain identity (source-free): the compiler's own --version banner, so a build/config issue can be
        // tied to a specific toolchain. Only when a compiler was named (--probe); never runs an unknown binary.
        if (probeCompiler is not null)
        {
            var ver = ToolchainVersion(probeCompiler);
            if (ver is not null) diag.Set("probeCompilerVersion", ver);
        }
        // PRIVACY: the diagnostic package is meant to be shareable, so it must NOT carry the proprietary source
        // path, output/build-log/config paths, or the root SYMBOL NAMES. Record the command line as flags with
        // their values elided (which flags were used is the useful debug signal), classify the source root instead
        // of storing it, and record only the ROOT COUNT — never the names. (Redact() is a further backstop for any
        // stray path in free text like exception messages.)
        // Strings from THIS run that free text (exception messages) could carry: scrubbed at write time (D1).
        diag.AddSensitive(roots.Concat(new[] { dir, Path.GetFullPath(dir), configPath, outputDirectory, outputFull, cv.CacheDirectory ?? "" })
            .Concat(buildLogs).Concat(traceList).Concat(buildFileTraces).Concat(runFileTraces).Concat(defineSpecs)
            .Concat(cv.ForceKeepFiles).Concat(cv.ExcludeDirectories)
            .Concat(cv.RunLineCoverage).Concat(cv.UsedMacros).Concat(cv.PpTraces).Concat(new[] { cv.MirrorOf ?? "" })
            .Concat(cv.PathMap.SelectMany(m => new[] { m.From, m.To })).Where(s => !string.IsNullOrEmpty(s)));
        CodeCarver.Core.Util.TempReap.Old();   // what a stopped or killed carve left in the temp folder
        diag.Set("commandLine", SanitizeCommandLine(args));
        diag.Set("sourceRootKind", ClassifyRoot(dir));
        diag.Set("lang", lang);
        diag.Set("rootCount", roots.Length);
        // The name-free summary (codecarver/summary.txt + .json): numbers, booleans and fixed category names ONLY —
        // never a path, file name or symbol — so it is what the owner can send back from the one-way workflow.
        var summary = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["codecarverVersion"] = Version(),
            ["lang"] = lang,
            ["entryPoints"] = roots.Length,
            ["stagesConfigured"] = cv.Stages.Count,
            ["mem.machineMb"] = MachineMemoryMb(),
        };
        if (mirror is not null)
        {
            summary["mirror.files"] = mirror.Files;
            summary["mirror.differences"] = mirror.Differences;
            summary["mirror.localListMs"] = mirror.LocalMs;
            summary["mirror.sourceListMs"] = mirror.SourceMs;
        }
        diag.Set("closedWorld", closedWorld);
        diag.Set("stageCount", cv.Stages.Count);
        diag.Event("args parsed");
        // Phase timing, from here to the end: summary time.<phase>.ms (and stderr with CODECARVER_TIMING=1).
        var _tsw = System.Diagnostics.Stopwatch.StartNew();
        var _timing = Environment.GetEnvironmentVariable("CODECARVER_TIMING") is not null;
        // Sign of life on a long run: a line per phase and per stage step that took a moment, and one a minute while a
        // step runs on, saying how far it got, so whoever watches the log (often an agent tailing it) can tell a slow
        // run from a stuck one.
        var _run = System.Diagnostics.Stopwatch.StartNew();
        var _after = "start";
        var _stepClock = System.Diagnostics.Stopwatch.StartNew();
        var _lastBeat = TimeSpan.Zero;
        static string Clock(TimeSpan t) => $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}";
        static string Span(TimeSpan t) => t.TotalSeconds < 120 ? $"{(int)t.TotalSeconds} s" : $"{(int)t.TotalMinutes} min";
        // Watchdog: when nothing counted has moved for a while (no item done, no wait finished) or one wait has gone on
        // for minutes, say what the run is doing: the step, its count, CPU, memory, threads, and the waits of this step
        // and those still going. Numbers only, no path or name; once per step, again if it stays like that. It only
        // reports, never stops the run.
        var _stepIo = CodeCarver.Core.Util.IoMeter.Now();
        var _runIo = _stepIo;
        // Per phase and stage step: CPU time (all cores) and time waiting on files (all threads), next to the wall time,
        // to tell a step that computes from one that waits on the drive or the share.
        var _phaseIo = _stepIo;
        var _phaseCpu = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime;
        void AddLong(string key, long value) => summary[key] = value + (summary.TryGetValue(key, out var was) && was is long w ? w : 0L);
        void CpuAndIo(string prefix, string phase, ref CodeCarver.Core.Util.IoMeter.Snapshot io, ref TimeSpan cpu)
        {
            var ioNow = CodeCarver.Core.Util.IoMeter.Now();
            var cpuNow = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime;
            AddLong($"{prefix}cpu.{phase}.ms", (long)(cpuNow - cpu).TotalMilliseconds);
            foreach (var (kind, n, ms) in CodeCarver.Core.Util.IoMeter.Since(ioNow, io))
            {
                AddLong($"{prefix}io.{phase}.{kind}.count", n);
                AddLong($"{prefix}io.{phase}.{kind}.ms", ms);
            }
            foreach (var (key, value) in CodeCarver.Core.Util.IoMeter.ReadSince(ioNow, io))
                if (value > 0) AddLong($"{prefix}io.{phase}.{key}", value);
            io = ioNow; cpu = cpuNow;
        }
        long _lastDone = 0, _lastIoDone = _stepIo.DoneSince(null);
        var _lastMove = TimeSpan.Zero;          // when in the step a count last moved
        TimeSpan? _lastReport = null;
        var _cpu = new Queue<(TimeSpan At, TimeSpan Cpu)>();
        var _watchdogReports = 0;
        // CODECARVER_WATCHDOG_SECONDS shortens the quiet time (tests); the heartbeat then looks more often too.
        var _quiet = int.TryParse(Environment.GetEnvironmentVariable("CODECARVER_WATCHDOG_SECONDS"), out var wds) && wds > 0
            ? TimeSpan.FromSeconds(wds) : TimeSpan.FromMinutes(3);
        var _beatEvery = (int)Math.Min(15_000, Math.Max(250, _quiet.TotalMilliseconds / 4));
        var _beatGate = new object();
        var _again = TimeSpan.FromMinutes(15);
        // The most memory the process held (private bytes) since the last step ended, as the heartbeat saw it: work saw
        // the machine's memory run out and nothing said which step held it.
        long _peakPrivate = 0;
        // Memory over the whole run, on by default (summary mem.run.*, and in the minute lines): the process's own,
        // and what the machine had left. memoryStopMb ([advanced]) stops the run when private memory passes it.
        long _runPeakPrivate = 0, _runPeakWorkingSet = 0, _minMachineFree = long.MaxValue, _minCommitFree = long.MaxValue;
        var _memoryNow = "";
        var _memoryStop = (cv.MemoryStopMb ?? 0) * 1024 * 1024;
        // The parse, pre-pass and check budgets are fractions of this when it is less than the machine.
        CodeCarver.Core.Util.MemoryGate.RunLimitBytes = _memoryStop;
        var _stopping = 0;
        // Past memoryStopMb, one full compacting collection first: much of a step's private memory can be garbage the GC
        // has not handed back (the 1x T2 firmware corpus read its big headers to 4,132 MB private with 2.4 GB live, and
        // the run stopped or not by when the heartbeat looked). Still past, the run stops. Not again for 2 s.
        var _stopGcGate = new object();
        long _stopGcNext = 0, _stopGcs = 0;
        bool StillOver(ref long priv)
        {
            if (!Monitor.TryEnter(_stopGcGate)) return false;   // another thread is collecting: it decides
            try
            {
                if (System.Diagnostics.Stopwatch.GetTimestamp() < _stopGcNext) return false;
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                using (var p = System.Diagnostics.Process.GetCurrentProcess()) priv = p.PrivateMemorySize64;
                Interlocked.Increment(ref _stopGcs);
                if (priv > _memoryStop) return true;
                _stopGcNext = System.Diagnostics.Stopwatch.GetTimestamp() + 2 * System.Diagnostics.Stopwatch.Frequency;
                return false;
            }
            finally { Monitor.Exit(_stopGcGate); }
        }
        var _memGate = new object();
        void NoteMemory(long priv, long workingSet, (long Total, long Free, long CommitFree)? machine)
        {
            lock (_memGate)
            {
                _runPeakPrivate = Math.Max(_runPeakPrivate, priv);
                _runPeakWorkingSet = Math.Max(_runPeakWorkingSet, workingSet);
                if (machine is { } m)
                {
                    _minMachineFree = Math.Min(_minMachineFree, m.Free);
                    if (m.CommitFree >= 0) _minCommitFree = Math.Min(_minCommitFree, m.CommitFree);
                }
            }
        }
        // Managed memory allocated since the last step ended (MB). The GC keeps much of what a step churns through
        // committed long after it is garbage, so a step that allocates far more than it keeps raises the run's peak.
        long allocatedAt = GC.GetTotalAllocatedBytes();
        long TakeAllocatedMb()
        {
            var now = GC.GetTotalAllocatedBytes();
            var mb = (now - Interlocked.Exchange(ref allocatedAt, now)) / (1024 * 1024);
            return mb;
        }
        // What the run still holds as a step ends: the managed heap after a full collection (MB). A peak says how much a
        // step had, not what it kept for the steps after; at work a stop in the check could not say whether the check or
        // an earlier step held the memory. The collections cost time (mem.liveGc.ms, all of them).
        long _liveGcMs = 0, _lohCompactions = 0, _lohCompactMs = 0;
        var _lohCompactMb = long.TryParse(Environment.GetEnvironmentVariable("CODECARVER_LOH_COMPACT_MB"), out var lcm) && lcm >= 0 ? lcm : 512;
        long LiveMb(string where)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
            // The large-object heap (file texts) is swept, never compacted, and its free space only grows: at work the check
            // ended with 2.4 GB there, 1.5 GB of it free. Past LohCompactMb free, compact it once here, so the steps after
            // start from less. DOTNET_GCConserveMemory=9 also kept it small, but slowed every step (work: 1,059 -> 1,603 s).
            try
            {
                var full = GC.GetGCMemoryInfo(GCKind.FullBlocking);
                if (full.GenerationInfo.Length > 3 && full.GenerationInfo[3].FragmentationAfterBytes >> 20 >= _lohCompactMb)
                {
                    var c0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                    summary["mem.lohCompactions"] = ++_lohCompactions;
                    summary["mem.lohCompact.ms"] = _lohCompactMs += (long)System.Diagnostics.Stopwatch.GetElapsedTime(c0).TotalMilliseconds;
                }
            }
            catch (InvalidOperationException) { }
            var live = GC.GetTotalMemory(false) / (1024 * 1024);
            // What the private memory is after that collection: what the GC still has committed, and the rest (native: mostly
            // tree-sitter's heap, which keeps what its trees freed). At work the check held 6.2 GB live at 12.9 GB private.
            try
            {
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                var info = GC.GetGCMemoryInfo(GCKind.FullBlocking);
                var gc = info.TotalCommittedBytes / (1024 * 1024);
                // Free space the collection left inside the heap, and in the large-object heap (file texts; swept, not compacted).
                summary[$"mem.{where}.fragmentedMb"] = info.FragmentedBytes / (1024 * 1024);
                if (info.GenerationInfo.Length > 3)
                {
                    summary[$"mem.{where}.lohMb"] = info.GenerationInfo[3].SizeAfterBytes / (1024 * 1024);
                    summary[$"mem.{where}.lohFragmentedMb"] = info.GenerationInfo[3].FragmentationAfterBytes / (1024 * 1024);
                }
                summary[$"mem.{where}.gcCommittedMb"] = gc;
                summary[$"mem.{where}.nativeMb"] = Math.Max(0, self.PrivateMemorySize64 / (1024 * 1024) - gc);
                // The run's peak so far (the OS keeps it exactly): the first step where it reaches mem.run.peakPrivateMb is where the peak was.
                summary[$"mem.{where}.runPeakMb"] = self.PeakPagedMemorySize64 / (1024 * 1024);
            }
            catch (InvalidOperationException) { }
            summary["mem.liveGc.ms"] = _liveGcMs += sw.ElapsedMilliseconds;
            return live;
        }
        long TakePeakMb()
        {
            long now;
            long ws = 0;
            try { using var p = System.Diagnostics.Process.GetCurrentProcess(); now = p.PrivateMemorySize64; ws = p.WorkingSet64; }
            catch (InvalidOperationException) { now = 0; }
            // Also looked at as each step ends, not only by the heartbeat: a short run is measured and stopped too.
            NoteMemory(now, ws, CodeCarver.Core.Util.SystemMemory.Now());
            if (_memoryStop > 0 && now > _memoryStop && StillOver(ref now) && Interlocked.Exchange(ref _stopping, 1) == 0)
                StopForMemory(now, ws, CodeCarver.Core.Util.SystemMemory.Now(), _run.Elapsed);
            return Math.Max(Interlocked.Exchange(ref _peakPrivate, 0), now) / (1024 * 1024);
        }
        void Progress(string done)
        {
            var took = _stepClock.Elapsed.TotalSeconds;
            if (took >= 0.5) err.WriteLine($"  progress: {done,-34} {took,8:N1} s   (run {Clock(_run.Elapsed)})");
            lock (_run)
            {
                _after = done; _stepClock.Restart(); _lastBeat = TimeSpan.Zero;
                _stepIo = CodeCarver.Core.Util.IoMeter.Now(); _lastMove = TimeSpan.Zero; _lastReport = null;
                CodeCarver.Core.Util.Activity.Begin();
                _lastDone = 0; _lastIoDone = _stepIo.DoneSince(null);
            }
        }
        using var _heartbeat = new Timer(_ =>
        {
            if (!Monitor.TryEnter(_beatGate)) return;   // a slow look must not pile up behind itself
            try { Heartbeat(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { /* a report must never take the run down */ }
            finally { Monitor.Exit(_beatGate); }
        }, null, _beatEvery, _beatEvery);
        void Heartbeat()
        {
            string after; TimeSpan inStep; bool beat;
            string? report = null;
            var io = CodeCarver.Core.Util.IoMeter.Now();
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            var runAt = _run.Elapsed;
            var priv = self.PrivateMemorySize64;
            for (var was = Interlocked.Read(ref _peakPrivate); priv > was; was = Interlocked.Read(ref _peakPrivate))
                if (Interlocked.CompareExchange(ref _peakPrivate, priv, was) == was) break;
            var workingSet = self.WorkingSet64;
            var machine = CodeCarver.Core.Util.SystemMemory.Now();
            NoteMemory(priv, workingSet, machine);
            // In memoryStopMb's own unit (MB of 1,048,576 bytes): work read "private 20.4 GB" (10^9) as past a 20,000 MB
            // stop it had not reached.
            _memoryNow = MemoryLine(priv, workingSet, machine)
                + (_memoryStop > 0 ? $"; {priv / (1024 * 1024):N0} of memoryStopMb {_memoryStop / (1024 * 1024):N0} MB" : "");
            if (_memoryStop > 0 && priv > _memoryStop && StillOver(ref priv) && Interlocked.Exchange(ref _stopping, 1) == 0)
                StopForMemory(priv, workingSet, machine, runAt);
            _cpu.Enqueue((runAt, self.TotalProcessorTime));
            while (_cpu.Count > 1 && runAt - _cpu.Peek().At > _quiet) _cpu.Dequeue();
            var (cpuFrom, cpuThen) = _cpu.Peek();
            var cpuShare = runAt > cpuFrom ? (self.TotalProcessorTime - cpuThen) / (runAt - cpuFrom) : 0;
            lock (_run)
            {
                after = _after; inStep = _stepClock.Elapsed;
                var done = CodeCarver.Core.Util.Activity.Done;
                var ioDone = io.DoneSince(null);
                if (done != _lastDone || ioDone != _lastIoDone) { _lastMove = inStep; _lastDone = done; _lastIoDone = ioDone; }
                var still = inStep - _lastMove;
                var longestWait = CodeCarver.Core.Util.IoMeter.LongestWaitSeconds(io);
                string? why = still >= _quiet ? $"nothing counted has moved for {Span(still)}"
                    : longestWait >= _quiet.TotalSeconds ? $"one wait has gone on for {Span(TimeSpan.FromSeconds(longestWait))}"
                    : null;
                if (why is not null && (_lastReport is null || inStep - _lastReport >= _again))
                {
                    _lastReport = inStep;
                    _watchdogReports++;
                    ThreadPool.GetAvailableThreads(out var freeWorkers, out _);
                    ThreadPool.GetMaxThreads(out var maxWorkers, out _);
                    var lines = new List<string>
                    {
                        $"watchdog: {why} ({Span(inStep)} into the step after '{after}', run {Clock(runAt)})",
                        $"  count   : {CodeCarver.Core.Util.Activity.Describe() ?? "nothing counted in this step"}",
                        $"  doing   : {CodeCarver.Core.Util.Activity.DescribeDoing() ?? "no part of the step named"}",
                        $"  cpu     : {cpuShare:P0} of one core over the last {Span(runAt - cpuFrom)} ({Environment.ProcessorCount} cores)",
                        $"  memory  : {_memoryNow}; {GC.GetTotalMemory(false) / 1e6:N0} MB managed",
                        $"  threads : {self.Threads.Count} in the process; pool {ThreadPool.ThreadCount} threads, {maxWorkers - freeWorkers} busy, {ThreadPool.PendingWorkItemCount:N0} queued",
                    };
                    var waits = CodeCarver.Core.Util.IoMeter.Describe(io, _stepIo).ToList();
                    lines.Add(waits.Count == 0 ? "  waits   : none in this step" : "  waits in this step:");
                    lines.AddRange(waits.Select(w => "    " + w));
                    // Under one core with reads still waiting is the drive, not the computing (a run at work: 0.72 of one
                    // core of 32, ten reads waiting up to 188 s, was called busy).
                    lines.Add(io.Waiting.Sum() > 0 && cpuShare < 0.9 ? "  verdict : mostly waiting on the waits above (a slow drive or share)"
                        : cpuShare >= 0.9 ? "  verdict : busy computing; this step may just not count what it does"
                        : cpuShare < 0.1 ? "  verdict : idle, waiting on something not counted (a file check, a lock, a child process)"
                        : "  verdict : partly busy, under one core, with nothing counted waiting (a lock, a file check, or work that waits often)");
                    report = string.Join(Environment.NewLine, lines);
                }
                beat = inStep.TotalSeconds >= 60 && inStep - _lastBeat >= TimeSpan.FromSeconds(60);
                if (beat) _lastBeat = inStep;
            }
            if (beat)
                err.WriteLine($"  working : {(int)inStep.TotalMinutes} min into the step after '{after}'"
                    + (CodeCarver.Core.Util.Activity.Describe() is { } got ? $": {got} so far" : "") + $" (run {Clock(runAt)})"
                    + (CodeCarver.Core.Util.Activity.DescribeDoing() is { } doing ? Environment.NewLine + $"  doing   : {doing}" : "")
                    + Environment.NewLine + $"  memory  : {_memoryNow}"
                    + (CodeCarver.Core.Util.HeldMeter.Describe() is { } held ? Environment.NewLine + $"  held    : {held}" : ""));
            if (report is not null)
            {
                err.WriteLine(report);
                diag.Event(report);
            }
        }
        void Mark(string phase)
        {
            var peak = TakePeakMb();
            summary[$"mem.{phase}.peakMb"] = Math.Max(peak, summary.TryGetValue($"mem.{phase}.peakMb", out var pw) && pw is long pl ? pl : 0L);
            summary[$"mem.{phase}.allocatedMb"] = TakeAllocatedMb() + (summary.TryGetValue($"mem.{phase}.allocatedMb", out var aw) && aw is long al ? al : 0L);
            summary[$"mem.{phase}.liveMb"] = LiveMb(phase);
            CpuAndIo("", phase, ref _phaseIo, ref _phaseCpu);
            Progress(phase);
            if (_timing) err.WriteLine($"  timing  : {phase,-14} {_tsw.ElapsedMilliseconds,7} ms");
            diag.Event($"phase {phase}: {_tsw.ElapsedMilliseconds} ms"); // breadcrumb for the diagnostic package
            summary[$"time.{phase}.ms"] = _tsw.ElapsedMilliseconds;     // where a long run spends its time
            _tsw.Restart();
        }

        // Preprocessor config: explicit --define plus -D flags scraped from EVERY --build-log (parsed once here
        // and reused for include-dir resolution below). A named-but-missing log is a silent-config trap -> warn.
        // Macro names #defined/#undef'd anywhere in the tree (filled after the file scan, before parsing). Shared
        // by every table: such a name is UNKNOWN unless the table defines it (review PP1).
        var ambientMacros = new HashSet<string>(StringComparer.Ordinal);
        var undefinedSomewhere = new HashSet<string>(StringComparer.Ordinal);   // filled with ambientMacros (review W2)
        var buildCmds = new List<CompileCommand>();
        var scrape = new BuildLogScraper.ScrapeOptions
        {
            CompilerNames = cv.CompilerNames,
            // @response files resolve against the command's directory, like the compile itself.
            ReadResponseFile = (cmdDir, path) =>
            {
                try
                {
                    cmdDir = MapPath(cmdDir);
                    var bd = Path.IsPathFullyQualified(cmdDir) ? cmdDir : Path.Combine(dir, cmdDir);
                    var full = MapPath(Path.IsPathFullyQualified(path) ? path : Path.Combine(bd, path));
                    return File.Exists(full) ? CodeCarver.Core.Util.IoMeter.ReadAllText(full) : null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
            },
        };
        var linkSteps = new List<BuildLogScraper.ToolStep>();   // the logs' link and archive commands
        var perLog = new List<(string Log, List<CompileCommand> Cmds, List<BuildLogScraper.ToolStep> Steps)>();   // each log on its own, to tell which is partial
        foreach (var bl in buildLogs.Distinct())
        {
            var logText = CodeCarver.Core.Util.IoMeter.ReadAllText(bl);
            var cmds = BuildLogScraper.Parse(logText, scrape);
            var stepStart = linkSteps.Count;
            linkSteps.AddRange(BuildLogScraper.ParseToolSteps(logText, scrape).Select(t => cv.PathMap.Count == 0 ? t : t with
            {
                Directory = MapPath(t.Directory),
                Tool = MapPath(t.Tool),   // a toolchain in the tree: its install dir holds the crt objects the link takes
                Arguments = CompilerPreprocess.MapArguments(t.Arguments, MapPath)
                    .Select(a => a.StartsWith("-L", StringComparison.Ordinal) && a.Length > 2 ? "-L" + MapPath(a[2..])
                        : a.StartsWith("--sysroot=", StringComparison.Ordinal) ? "--sysroot=" + MapPath(a[10..]) : a).ToList(),
            }));
            // A configured build log that yields nothing is a configuration error, not "no #ifdef config" (BL3).
            if (cmds.Count == 0)
            {
                err.WriteLine($"build log '{bl}' contains no compile command CodeCarver recognises. If the compiler is not "
                    + "gcc/clang/cl-like, name it in [builds.X] compilerNames = [\"armcc\"]; a compile_commands.json must be a "
                    + "JSON array of {directory, file, command|arguments}.");
                return 2;
            }
            buildCmds.AddRange(cv.PathMap.Count == 0 ? cmds : cmds.Select(c => c with
            {
                Directory = MapPath(c.Directory),
                File = MapPath(c.File),
                Arguments = CompilerPreprocess.MapArguments(c.Arguments, MapPath),   // what a preprocess run passes
                Includes = c.Includes.Select(MapPath).ToList(),
                ForcedIncludes = c.ForcedIncludes.Select(MapPath).ToList(),
                AlternativeDirectories = c.AlternativeDirectories.Select(MapPath).ToList(),
            }));
            perLog.Add((bl, buildCmds.GetRange(buildCmds.Count - cmds.Count, cmds.Count), linkSteps.GetRange(stepStart, linkSteps.Count - stepStart)));
        }
        // make -j: a command printed while several sub-makes were in progress may have run in any of their
        // directories. Keep the ones where its file exists; when that is more than one, each copy gets the command
        // but its define set is not trusted (open-world), since we can't tell which file had which flags.
        if (buildCmds.Any(c => c.AlternativeDirectories.Count > 0))
        {
            var resolved = new List<CompileCommand>(buildCmds.Count);
            foreach (var c in buildCmds)
            {
                if (c.AlternativeDirectories.Count == 0) { resolved.Add(c); continue; }
                if (Path.IsPathFullyQualified(c.File)) { resolved.Add(c with { AlternativeDirectories = Array.Empty<string>() }); continue; }
                var hits = new[] { c.Directory }.Concat(c.AlternativeDirectories)
                    .Where(d => { try { var bd = Path.IsPathFullyQualified(d) ? d : Path.Combine(dir, d);
                                        return File.Exists(Path.Combine(bd, c.File)); }
                                  catch (ArgumentException) { return false; } })
                    .Distinct(StringComparer.Ordinal).ToList();
                if (hits.Count == 0) resolved.Add(c with { AlternativeDirectories = Array.Empty<string>() });
                else if (hits.Count == 1) resolved.Add(c with { Directory = hits[0], AlternativeDirectories = Array.Empty<string>() });
                else resolved.AddRange(hits.Select(d => c with { Directory = d, AlternativeDirectories = Array.Empty<string>(), Incomplete = true }));
            }
            buildCmds = resolved;
        }
        // A file the build compiles is code, whatever [common] languages says: under languages = ["c"] a compiled .cpp was
        // infrastructure, its #includes never followed, and the headers only it used were cut from a carve that then
        // didn't build. Add the C-family language each compiled file is in.
        if (buildCmds.Count > 0 && cv.Languages.All(l => l is "c" or "cpp"))
        {
            static string? LangOf(string file) => Path.GetExtension(file) is ".C" ? "cpp" : Path.GetExtension(file).ToLowerInvariant() switch
            {
                ".c" => "c",
                ".cpp" or ".cc" or ".cxx" => "cpp",
                _ => null,
            };
            var added = buildCmds.Select(c => c.File).Distinct(StringComparer.Ordinal).Select(LangOf)
                                 .Where(l => l is not null && !cv.Languages.Contains(l!)).GroupBy(l => l!).Select(g => (Lang: g.Key, Count: g.Count())).ToList();
            foreach (var (l, n) in added)
            {
                cv.Languages.Add(l);
                err.WriteLine($"  note    : the build log compiles {n:N0} {(l == "cpp" ? "C++" : "C")} file(s) and languages doesn't name \"{l}\": "
                    + "carving them as code too (add it to [common] languages to silence this).");
            }
            summary["languages.addedFromBuildLog"] = added.Count;
            if (added.Count > 0)
            {
                lang = cv.Languages.Contains("cpp") ? "cpp" : cv.Languages[0];
                diag.Set("lang", lang);
                summary["lang"] = lang;
            }
        }
        Mark("buildLogs");
        // Per-TU preprocessor config from the build log. A build can compile the SAME file in multiple configs;
        // unioning all TUs' -D and applying it globally would mark a macro "defined" for a file that was compiled
        // WITHOUT it, dropping the #else branch that TU really compiles (UNSOUND — eval-#9). Instead: resolve each
        // command to its carve-relative file and, PER FILE, keep only the defines CONSISTENT across all of that
        // file's commands (a macro defined in some-but-not-all -> UNKNOWN -> both branches kept). Files not
        // individually logged use the UNIVERSAL set (consistent across EVERY command). Manual --define/--config
        // are global user assertions applied to every file.
        var manualDefines = defineSpecs.Distinct().ToList();
        Func<string, MacroTable?>? perFileDefines = null;
        // Review W7: what a translation unit the log does not cover (open-world) #includes, transitively. Those
        // headers are configured by an unknown command line, so they take the open table too.
        Func<string, bool>? openTU = null;
        HashSet<string>? openHeaders = null;
        MacroTable? defines;

        static string SpecName(string spec)
        {
            var eq = spec.IndexOf('=');
            var lhs = eq < 0 ? spec : spec[..eq];
            return lhs.IndexOf('(') is var paren and >= 0 ? lhs[..paren] : lhs;   // F(x)=x is F (review W6)
        }
        // Split a group of compile commands into: CONSISTENT (defined in EVERY command with one value -> definitely
        // defined) and VARYING (defined in some-but-not-all, or with conflicting values -> UNKNOWN, keep both
        // branches even under closed-world). A name never mentioned in the group stays absent (closed-world =
        // undefined). This is the crux of per-TU soundness with --probe (eval-#12): "absent" and "varies" differ.
        static (List<string> Consistent, List<string> Varying) AnalyzeDefines(IReadOnlyList<CompileCommand> cmds)
        {
            var specsByName = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var defCount = new Dictionary<string, int>(StringComparer.Ordinal);
            // One pass per command: rescanning its defines for each name was quadratic in a long -D list (review CPU C2).
            var inThis = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cc in cmds)
            {
                inThis.Clear();
                foreach (var d in cc.Defines)
                {
                    var name = SpecName(d);
                    if (inThis.Add(name)) defCount[name] = defCount.GetValueOrDefault(name) + 1;
                    if (!specsByName.TryGetValue(name, out var set)) specsByName[name] = set = new(StringComparer.Ordinal);
                    set.Add(d);
                }
            }
            var consistent = new List<string>();
            var varying = new List<string>();
            foreach (var kv in specsByName)
            {
                if (defCount[kv.Key] == cmds.Count && kv.Value.Count == 1) consistent.Add(kv.Value.First());
                else varying.Add(kv.Key);   // some-but-not-all, or conflicting values
            }
            // -U (review W6): undefined by every command -> "!NAME", a certain #undef (of a compiler built-in, too);
            // by only some -> varies.
            foreach (var name in cmds.SelectMany(c => c.Undefines).Distinct(StringComparer.Ordinal))
            {
                if (specsByName.ContainsKey(name)) continue;   // defined by another command: already varying
                if (cmds.All(c => c.Undefines.Contains(name))) consistent.Add("!" + name);
                else varying.Add(name);
            }
            return (consistent, varying);
        }
        string? CmdRel(CompileCommand cc)
        {
            try
            {
                var bd = Path.IsPathFullyQualified(cc.Directory) ? cc.Directory : Path.GetFullPath(Path.Combine(dir, cc.Directory));
                var abs = Path.IsPathFullyQualified(cc.File) ? cc.File : Path.GetFullPath(Path.Combine(bd, cc.File));
                var rel = Path.GetRelativePath(dir, abs).Replace('\\', '/');
                // Outside the carve tree: above it (".."), or on another drive (GetRelativePath then returns the absolute path).
                return rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel) ? null : rel;
            }
            catch { return null; }
        }

        // Per-file (consistent, varying) define sets from the build log (manual --define joins the shared base
        // below, so it is applied to every file regardless).
        var perFileSpecs = new Dictionary<string, (List<string> Consistent, List<string> Varying)>(StringComparer.OrdinalIgnoreCase);
        var openWorldFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // logged with an incomplete define set
        var universalConsistent = new List<string>();
        var universalVarying = new List<string>();
        var byFileCount = 0;
        if (buildCmds.Count > 0)
        {
            var byFile = new Dictionary<string, List<CompileCommand>>(StringComparer.OrdinalIgnoreCase);
            foreach (var cc in buildCmds)
            {
                var rel = CmdRel(cc);
                if (rel is null) continue;
                if (!byFile.TryGetValue(rel, out var l)) byFile[rel] = l = new List<CompileCommand>();
                l.Add(cc);
            }
            foreach (var kv in byFile) perFileSpecs[kv.Key] = AnalyzeDefines(kv.Value);
            (universalConsistent, universalVarying) = AnalyzeDefines(buildCmds);
            byFileCount = byFile.Count;
            if (byFile.Count == 0)
            {
                err.WriteLine($"none of the {buildCmds.Count} compile command(s) in the build log(s) names a file under '{Path.GetFullPath(dir)}' "
                    + "— the log was probably captured from a different checkout location (its 'directory'/file paths don't map here).");
                return 2;
            }
            // Forced includes (-include/-imacros//FI) define macros for their TU; an unreadable one, or an
            // unreadable @response file, leaves the file's define set incomplete -> open-world (BL2).
            // A forced include is usually shared by thousands of commands: each (directory, -I list, name) is searched
            // once and each file read once (review CPU C4). Null: not found or unreadable.
            var forcedFound = new Dictionary<(string, string, string), string?>();
            var forcedNames = new Dictionary<string, string[]?>(StringComparer.Ordinal);
            var directive = new System.Text.RegularExpressions.Regex(@"^\s*#\s*(?:define|undef)\s+([A-Za-z_]\w*)",
                System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Compiled);
            foreach (var kv in byFile)
                foreach (var cc in kv.Value)
                {
                    if (cc.Incomplete) openWorldFiles.Add(kv.Key);
                    var incKey = cc.ForcedIncludes.Count > 0 ? string.Join("\n", cc.Includes) : "";
                    foreach (var fi in cc.ForcedIncludes)
                    {
                        if (!forcedFound.TryGetValue((cc.Directory, incKey, fi), out var full))
                        {
                            try
                            {
                                // Searched like #include "...": the command's directory, then each -I dir in order.
                                var bd = Path.IsPathFullyQualified(cc.Directory) ? cc.Directory : Path.Combine(dir, cc.Directory);
                                full = (Path.IsPathFullyQualified(fi) ? new[] { fi }
                                        : new[] { Path.Combine(bd, fi) }.Concat(cc.Includes.Select(i => Path.Combine(Path.IsPathFullyQualified(i) ? i : Path.Combine(bd, i), fi))))
                                       .FirstOrDefault(File.Exists);
                            }
                            catch (ArgumentException) { full = null; }
                            forcedFound[(cc.Directory, incKey, fi)] = full;
                        }
                        string[]? names = null;
                        if (full is not null && !forcedNames.TryGetValue(full, out names))
                        {
                            try
                            {
                                var text = CodeCarver.Core.Util.IoMeter.ReadAllText(full);
                                names = directive.Matches(text).Select(m => m.Groups[1].Value).ToArray();
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
                            forcedNames[full] = names;
                        }
                        if (names is null) { openWorldFiles.Add(kv.Key); continue; }
                        foreach (var n in names) ambientMacros.Add(n);
                    }
                }
        }

        // --probe: ask a real compiler for its PREDEFINED + target macros (plus manual --define) as a closed-world
        // BASE. Deliberately WITHOUT the build log's per-TU -D: unioning those into one global probe would drop
        // the #else branch a differently-configured TU compiles (the eval-#9 union bug, back under --probe —
        // eval-#11). The per-file consistent build-log defines are layered ON TOP of this base, per file.
        MacroTable? probeBase = null;
        var probeMatchesBuild = false;
        if (probeCompiler is not null)
        {
            if (cv.Compilers.Count > 1)
                err.WriteLine($"  warn    : {cv.Compilers.Count} compilers configured; only '{probeCompiler}' is probed "
                    + "(its target macros are treated as unknown where the builds could differ)");
            // Probe with the build's target flags when every compile command agrees on them (then the probe
            // matches each TU); otherwise probe plain and treat flag-dependent built-ins as unknown (PP2).
            var sigs = buildCmds.Select(c => string.Join(" ", MacroProbe.TargetFlags(c.Arguments))).Distinct().ToList();
            probeMatchesBuild = buildCmds.Count > 0 && sigs.Count == 1 && cv.Compilers.Count == 1;
            var probeArgs = (probeMatchesBuild ? MacroProbe.TargetFlags(buildCmds[0].Arguments) : Enumerable.Empty<string>())
                .Concat(manualDefines.Select(d => "-D" + d)).ToList();
            probeBase = MacroProbe.Probe(probeCompiler, probeArgs);
            if (probeBase is null)
            {
                // A named compiler that can't be probed is a configuration error (owner decision D-E): carving
                // on without it would silently lose the resolution the user asked for.
                err.WriteLine($"compiler '{probeCompiler}' could not be probed: the 'compiler' key needs a GCC/Clang-compatible "
                    + "driver that answers '-dM -E' (it failed to run, exited non-zero, or printed no #define). Fix or remove it.");
                return 2;
            }
            if (!probeMatchesBuild || lang == "cpp")
                foreach (var n in MacroProbe.FlagDependentNames(probeBase)) probeBase.ForceUnknown(n);
            probeBase.Ambient = ambientMacros;
        }
        CompilerPreprocess? exactPre = null;   // run after the build traces (see "preprocess" below)
        Mark("defines");   // per-file define sets, compiler probe
        // Closed-world only when inputs that tell us the define set actually loaded (review PP4/BL3).
        closedWorld = probeBase is not null || buildCmds.Count > 0;
        var worldReason = closedWorld
            ? "closed-world (dead #ifdef branches dropped) — have "
              + string.Join(" + ", new[] { buildCmds.Count > 0 ? $"{buildCmds.Count} compile command(s)" : null,
                                            probeBase is not null ? $"probed compiler {probeCompiler}" : null }.Where(x => x is not null))
              + "; macros #defined in the tree and compiler built-ins not probed for the TU stay unknown"
            : buildLogs.Count > 0
                ? "open-world (both #ifdef branches kept) — the build log(s) yielded no compile command"
                : "open-world (both #ifdef branches kept) — no build log or compiler given";
        diag.Set("closedWorld", closedWorld);

        // Shared base for every file's table: the probed macros (if any) else the manual --define set. A group's
        // CONSISTENT specs are defined on top; its VARYING names are marked UNKNOWN so their #ifdef branches stay
        // live even under closed-world (--probe / --assume-defines-complete). Absent names still follow closed-world.
        MacroTable BuildTable(List<string> consistent, List<string> varying)
        {
            var t = probeBase is not null ? probeBase.Clone() : MacroTable.FromDefines(manualDefines);
            t.Ambient = ambientMacros;
            t.UndefinedSomewhere = undefinedSomewhere;
            foreach (var s in consistent)
                if (s.StartsWith('!')) t.UndefCertain(s[1..]); else t.Define(s);
            // ForceUnknown: a predefined (probed) value one command overrides or -Us varies too (review W6).
            foreach (var n in varying) t.ForceUnknown(n);
            foreach (var n in cv.VaryingDefines) t.MarkUnknown(n);   // defined differently by the selected builds
            return t;
        }

        // A logged .c that is ALSO #included by another TU (unity/jumbo build, or "#include the .c" for a table
        // /template) is compiled under the includer's config too — its own per-file config would be unsound
        // (eval-#11), so fall back to the UNIVERSAL set for it. Populated after the file scan (needs the include
        // text); consulted by the closure below.
        var includedCFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var haveDefines = manualDefines.Count > 0 || cv.VaryingDefines.Count > 0 || probeBase is not null
                          || universalConsistent.Count > 0 || universalVarying.Count > 0
                          || perFileSpecs.Values.Any(v => v.Consistent.Count > 0 || v.Varying.Count > 0);
        // A compile command with no -D at all still pins its file's define set (FEATURE is undefined for it), so
        // compile commands alone are enough to resolve per file — requiring a define here turned resolution off
        // while the run still reported closed-world.
        if (buildCmds.Count > 0)
        {
            var universalTable = BuildTable(universalConsistent, universalVarying);
            var perFile = perFileSpecs.ToDictionary(kv => kv.Key, kv => BuildTable(kv.Value.Consistent, kv.Value.Varying),
                                                    StringComparer.OrdinalIgnoreCase);
            // D-B: a translation unit no compile command covers is open-world; so is a logged file whose define
            // set may be incomplete. Headers take the universal table (they are configured by their includers).
            var openTable = universalTable.Clone();
            openTable.OpenWorld = true;
            var srcExt = new[] { ".c", ".cc", ".cpp", ".cxx", ".c++", ".m", ".mm" };
            openTU = f => openWorldFiles.Contains(f)
                          || (!perFile.ContainsKey(f) && srcExt.Any(e => f.EndsWith(e, StringComparison.OrdinalIgnoreCase)));
            perFileDefines = f => includedCFiles.Contains(f) ? universalTable
                                  : openWorldFiles.Contains(f) ? openTable
                                  : perFile.TryGetValue(f, out var t) ? t
                                  : srcExt.Any(e => f.EndsWith(e, StringComparison.OrdinalIgnoreCase)) ? openTable
                                  : openHeaders is not null && openHeaders.Contains(f) ? openTable
                                  : universalTable;
            defines = universalTable;                 // fallback (files absent from the log; non-TreeSitter paths)
            defineSpecs = manualDefines.Concat(universalConsistent.Where(s => !s.StartsWith('!'))).Distinct().ToList(); // summary/manifest

            var naive = buildCmds.SelectMany(c => c.Defines.Select(SpecName)).Distinct().Count();
            err.WriteLine($"  build   : {buildLogs.Distinct().Count()} build-log(s), {buildCmds.Count} compile command(s), "
                + $"{byFileCount} file(s); per-file #ifdef config (universal {universalConsistent.Count}/{naive} macro(s); "
                + "the rest vary per TU -> both branches kept)" + (probeBase is not null ? " on a probed base" : ""));
        }
        else
        {
            defines = haveDefines ? BuildTable(new List<string>(), new List<string>()) : null; // probe/manual only, or none
        }

        static string[] ExtsFor(string l) => l switch
        {
            "cpp" => new[] { ".cpp", ".cc", ".cxx", ".hpp", ".hh", ".hxx", ".h" },
            "csharp" or "cs" => new[] { ".cs" },
            _ => new[] { ".c", ".h" },
        };
        // A mixed C+C++ carve scans the UNION of both families' extensions (so the C++-grammar front-end sees the
        // .c files too); a single-language carve just uses that language's extensions.
        var exts = cv.Languages.Count > 1
            ? cv.Languages.SelectMany(ExtsFor).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : ExtsFor(lang);

        // All source-tree scans go through SourceWalk (Core): skips unreadable dirs (network shares; eval-#7)
        // and does not recurse into directory junctions/symlinks (loop / double-scan) while still returning
        // symlinked source FILES (dropping one would be unsound).
        // excludeDirectories match whole path SEGMENTS of the path RELATIVE to the carve root (review P7): a
        // carve root that itself sits under a directory named "tests" must not exclude everything.
        var excludeSegs = excludeDirs.Select(x => "/" + x.Replace('\\', '/').Trim('/') + "/").ToList();
        bool Excluded(string fullPath)
        {
            if (excludeSegs.Count == 0) return false;
            var rel = "/" + Path.GetRelativePath(dir, fullPath).Replace('\\', '/') + "/";
            return excludeSegs.Any(seg => rel.Contains(seg, StringComparison.OrdinalIgnoreCase));
        }
        var skippedLinks = new List<string>();
        // The tree, walked once with each file's size: every scan below filters this list. On a network drive each
        // walk lists every directory again and each size lookup is a round trip, so seven walks and a stat per file
        // kept a whole-tree run waiting on the drive for most of an hour.
        var treeFiles = new List<string>();
        var treeLength = new Dictionary<string, long>(CodeCarver.Core.Util.PathComparer.Default);
        foreach (var (p, len) in CodeCarver.Core.Util.SourceWalk.Entries(dir, skippedLinks.Add))
        {
            treeFiles.Add(p);
            if (len >= 0) treeLength[p] = len;
        }
        long SafeLength(string p)
        {
            if (treeLength.TryGetValue(p, out var len)) return len;
            try { return new FileInfo(p).Length; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return long.MaxValue; }
        }
        var paths = treeFiles
            .Where(p => exts.Any(e => p.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
            .Where(p => !Excluded(p))
            .ToList();
        // A file the build log compiles is part of the image: excluding it drops code the image links, and kept code that
        // calls into it then fails to link with no word here (review E10).
        if (excludeSegs.Count > 0 && buildCmds.Count > 0)
        {
            var excludedCompiled = buildCmds.Select(CmdRel).Where(r => r is not null).Select(r => r!)
                                            .Distinct(StringComparer.OrdinalIgnoreCase)
                                            .Where(r => Excluded(Path.Combine(dir, r)) && File.Exists(Path.Combine(dir, r))).ToList();
            summary["build.excludedCompiledFiles"] = excludedCompiled.Count;
            if (excludedCompiled.Count > 0)
                err.WriteLine($"  warn    : excludeDirectories excludes {excludedCompiled.Count:N0} source file(s) the build log compiles, e.g. "
                    + $"{excludedCompiled[0]}: they are part of the image, so kept code that calls into them will not link. "
                    + "Exclude only what the image does not build.");
        }
        // Directory junctions/symlinks are not followed (loops, double emit) — say so once (review RB7): code
        // reached only through one is not carved and not copied.
        skippedLinks.RemoveAll(Excluded);
        if (skippedLinks.Count > 0)
        {
            err.WriteLine($"  warn    : {skippedLinks.Count} directory link(s) (junction/symlink) not followed, e.g. "
                + $"{Path.GetRelativePath(dir, skippedLinks[0]).Replace('\\', '/')} — files only reachable through them are not in the carve; "
                + "point the carve at the real directory, or add the target as its own tree");
            summary["files.directoryLinksNotFollowed"] = skippedLinks.Count;
        }
        if (paths.Count == 0)
        {
            err.WriteLine($"no {lang} source files found under {dir}");
            return 2;
        }

        // Oversized files (multi-GB auto-generated register headers) are never read into a string or parsed:
        // they'd blow past .NET's ~2GB string limit and explode tree-sitter memory. For languages with
        // include-closure (C/C++) we register them as File nodes with null text — kept whole when a
        // kept unit includes them, copied verbatim by the emitter. C# has no such closure, so it's exempt.
        var closureLang = lang is "c" or "cpp";
        // One stat per file: capture every source file's size ONCE here (rel path -> bytes) and reuse the map
        // for big-file detection now and the final size accounting later, instead of stat'ing every file twice
        // (a full extra pass of syscalls over the whole tree — noticeable on a large/network source root).
        // Content-aware skip: a large, macro-DENSE header (chip/register/IO definitions — thousands of
        // #define constants) is enormously expensive to parse (giant AST + one graph node per #define + retained
        // text) yet yields almost nothing useful, because headers are kept WHOLE anyway (never intra-file pruned).
        // A real product tree's transitively-included register headers (5-16 MB each) sit UNDER --max-parse-bytes
        // and drove a real run to ~20 GB / 70+ min in the parser (eval #14). So detect them by a cheap prefix
        // sample and route them to the SAME keep-whole path as oversized files — no parse, no node explosion, no
        // retained text, stream-copied at emit. Sound: the header is still kept whole via include-closure. This is
        // automatic (no --max-parse-bytes tuning); the byte cap remains only as an explicit escape hatch.
        const long AutoSkipMinBytes = CodeCarver.Core.Preprocess.MacroDensity.MinBytesToSample; // only sample big files — cheap
        var sizeByRel = new Dictionary<string, long>(StringComparer.Ordinal);
        var fullByRel = new Dictionary<string, string>(StringComparer.Ordinal); // rel -> on-disk path (for the lazy reader)
        var parseRels = new List<string>(paths.Count);                          // every source rel, in walk order
        long originalBytes = 0;
        var bigFiles = new List<(string Rel, long Bytes)>();       // > --max-parse-bytes
        var denseFiles = new List<(string Rel, long Bytes)>();     // macro-dense, auto-skipped
        long LengthOf(string p)
        {
            if (treeLength.TryGetValue(p, out var l)) return l;
            try { return new FileInfo(p).Length; } catch { return 0; } // a vanished/locked file: size 0, still tracked
        }
        // The prefix samples are reads: a window of them at a time.
        var dense = new HashSet<string>(CodeCarver.Core.Util.PathComparer.Default);
        if (closureLang)
            foreach (var (p, isDense) in CodeCarver.Core.Util.ReadAhead.Map(
                         paths.Where(p => LengthOf(p) is var l && l >= AutoSkipMinBytes && l <= maxParseBytes),
                         CodeCarver.Core.Preprocess.MacroDensity.IsMacroDenseHeader))
                if (isDense) dense.Add(p);
        foreach (var p in paths)
        {
            var rel = Path.GetRelativePath(dir, p).Replace('\\', '/');
            var len = LengthOf(p);
            sizeByRel[rel] = len;
            fullByRel[rel] = p;
            parseRels.Add(rel);
            originalBytes += len;
            if (closureLang && len > maxParseBytes) bigFiles.Add((rel, len));
            else if (closureLang && len >= AutoSkipMinBytes && dense.Contains(p)) denseFiles.Add((rel, len));
        }
        // Both populations skip the parser and are kept whole via include-closure.
        var skipParse = new HashSet<string>(bigFiles.Select(b => b.Rel).Concat(denseFiles.Select(d => d.Rel)),
                                            StringComparer.Ordinal);
        Mark("walk");   // the tree walk, file sizes, dense-header sampling
        // A build trace for EVERY selected build is the list of files a clean, full build opened. A code file none of
        // them opened is not part of the build, so it is never read or parsed: it stays a file in the graph, with no
        // definitions, and is dropped as dead code (on a 100 GB tree that is most of the read and parse time, and on a
        // network drive most of the round trips). verify still token-scans it, so a trace that missed a file the kept
        // code needs fails loudly (cause definedInFileNotBuilt) instead of cutting silently. Files a run opened and
        // forceKeepFiles are always read. Off with [advanced] skipFilesNotBuilt = false.
        var notBuilt = new HashSet<string>(StringComparer.Ordinal);
        // The big and dense headers the parser skips that no traced build or run opened: no compile saw their #defines,
        // so pre-parse doesn't stream them for macro names (on a product tree, thousands of multi-MB files on the drive).
        // They stay in the graph and are kept whole by include-closure as before.
        var skipParseNotOpened = new HashSet<string>(StringComparer.Ordinal);
        // Files OUTSIDE the root the traced builds opened (SDK and generated headers): the closed world reads their
        // #defines. Null when not every selected build has a trace.
        List<string>? buildOpenedOutside = null;
        List<string> buildOpenedUnwalked = new();
        // Every path the build traces name, as read (for the anonymized failure bundles: a missing file counts too).
        var buildTraceFull = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // The build log and the build trace describe the same build: every in-root source the log compiled must show
        // up as opened in the trace. -1 = not checked (no log or no trace).
        var traceMissedCompiled = -1;
        // The in-root files the traced builds opened, when the traces are whole: what a computed #include naming no header may be.
        HashSet<string>? buildOpenedRels = null;
        if (closureLang && cv.EveryBuildTraced)
        {
            var rootF = CodeCarver.Core.Util.PathComparer.DirectoryPrefix(Path.GetFullPath(dir));
            var opened = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var openedByBuild = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var outside = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var objectStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // objects the build read (linked)
            var complete = true;
            foreach (var tp in buildFileTraces.Concat(runFileTraces))
            {
                var isBuild = buildFileTraces.Contains(tp);
                try
                {
                    foreach (var cand in FileAccessTrace.Paths(CodeCarver.Core.Util.IoMeter.ReadLines(tp)))
                    {
                        string full;
                        try { var mp = MapPath(cand); full = Path.IsPathFullyQualified(mp) ? Path.GetFullPath(mp) : Path.GetFullPath(Path.Combine(rootF, mp)); }
                        catch { continue; }   // not a usable path token (noise)
                        if (isBuild) buildTraceFull.Add(full);
                        if (isBuild && Path.GetExtension(full).ToLowerInvariant() is ".o" or ".obj") objectStems.Add(Path.GetFileNameWithoutExtension(full));
                        if (full.StartsWith(rootF, StringComparison.OrdinalIgnoreCase))
                        {
                            var rel = Path.GetRelativePath(rootF, full).Replace('\\', '/');
                            opened.Add(rel);
                            if (isBuild) openedByBuild.Add(rel);
                        }
                        else if (isBuild) outside.Add(full);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { complete = false; }   // reported (exit 2) where traces are ingested
            }
            if (complete)
            {
                buildOpenedOutside = outside.ToList();
                // And the files inside the root the builds opened that the walk left out (an excluded directory, a
                // header type the walk doesn't collect): their #defines count like those outside.
                buildOpenedUnwalked = openedByBuild.Where(r => !fullByRel.ContainsKey(r))
                                                   .Select(r => Path.GetFullPath(Path.Combine(rootF, r))).ToList();
            }
            if (complete && buildCmds.Count > 0)
            {
                // Only files the tree has: a configure probe prints "gcc -c conftest.c" for a file it then deletes.
                var compiled = buildCmds.Select(CmdRel).Where(r => r is not null).Select(r => r!)
                                        .Distinct(StringComparer.OrdinalIgnoreCase)
                                        .Where(r => File.Exists(Path.Combine(dir, r))).ToList();
                traceMissedCompiled = compiled.Count(r => !openedByBuild.Contains(r));
                summary["build.traceMissedCompiledFiles"] = traceMissedCompiled;
                if (traceMissedCompiled > 0)
                    err.WriteLine($"  build   : WARNING - the build trace is incomplete: {traceMissedCompiled:N0} of {compiled.Count:N0} source file(s) the build log "
                        + "compiled were never opened in it. Likely: strace without -f, a build inside a container or a build server/daemon started "
                        + "before tracing, a compiler cache, an incremental build, or paths that need [advanced] pathMap. Every file is read instead.");
            }
            if (complete && objectStems.Count > 0)
            {
                // An incremental build links helper.o without compiling helper.c: the object was built before tracing,
                // so the trace never opened its source. Such a source can't count as "not built".
                var stale = parseRels.Where(r => !CodeCarver.Core.Reachability.EmittedLinkCheck.IsHeader(r)
                                                 && objectStems.Contains(Path.GetFileNameWithoutExtension(r)))
                                     .GroupBy(r => Path.GetFileNameWithoutExtension(r), StringComparer.OrdinalIgnoreCase)
                                     .Count(g => !g.Any(openedByBuild.Contains));
                summary["build.traceLinkedObjectsWithUnopenedSource"] = stale;
                if (stale > 0)
                {
                    traceMissedCompiled = Math.Max(0, traceMissedCompiled) + stale;
                    err.WriteLine($"  build   : WARNING - the build trace is incomplete: the build linked {stale:N0} object(s) whose source in the tree it "
                        + "never opened (an incremental build: capture a clean, full one). Every file is read instead.");
                }
            }
            if (complete && traceMissedCompiled <= 0) buildOpenedRels = openedByBuild;
            if (cv.SkipFilesNotBuilt && complete && opened.Count > 0 && traceMissedCompiled <= 0)
            {
                foreach (var glob in auxGlobs.Where(g => !BuildSupportEmitter.GlobEscapesRoot(g)))
                    foreach (var p in BuildSupportEmitter.MatchGlob(dir, glob, treeFiles)) opened.Add(Path.GetRelativePath(dir, p).Replace('\\', '/'));
                foreach (var rel in parseRels)
                    if (!opened.Contains(rel)) (skipParse.Contains(rel) ? skipParseNotOpened : notBuilt).Add(rel);
                err.WriteLine($"  build   : {notBuilt.Count:N0} of {parseRels.Count:N0} code file(s) were not opened by the traced build(s) -> not read or parsed (dropped unless kept code needs them; verify checks)");
            }
            if (cv.SkipFilesNotBuilt) summary["parse.filesNotBuiltSkipped"] = notBuilt.Count;
        }
        Mark("buildTraces");
        // The binaries the tree carries (prebuilt archives and objects, symbol dumps), read once on first use: they are
        // copied to every stage as they are, and their symbol tables name what they define and what they call.
        List<string>? treeBinaries = null;
        List<string> TreeBinaries()
        {
            if (treeBinaries is not null) return treeBinaries;
            var code = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            return treeBinaries = treeFiles
                .Where(p => !code.Contains(p) && !Excluded(p)
                            && !InfraClassifier.IsGarbage(Path.GetRelativePath(dir, p).Replace('\\', '/'), p))
                .AsParallel().Where(CodeCarver.Core.Util.BinaryText.MayHoldSymbols).ToList();
        }
        // Entry points before the graph: a name no text holds can't resolve, and finding that out after the graph cost a
        // whole-tree run hours (see RootNameCheck). Only names nothing could produce fail here; the rest wait for the
        // exact check after the graph.
        if (closureLang && roots.Length > 0 && whySymbol is null)
        {
            var check = new CodeCarver.Core.Preprocess.RootNameCheck(roots);
            var requested = roots.Length;
            summary["roots.entryPointsOnlyInBinaries"] = 0;
            var bigRels = new HashSet<string>(bigFiles.Select(b => b.Rel), StringComparer.Ordinal);
            void Scan(IEnumerable<string> files) => Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
                (f, state) =>
                {
                    if (!check.AnyPending) { state.Stop(); return; }
                    try { check.Add(CodeCarver.Core.Util.IoMeter.ReadAllText(f)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                });
            // Built files first, then the build logs (-D renames, --defsym), the headers outside the root the build opened,
            // the prebuilt binaries and last the code files the traced build never opened: each later set is read only
            // while some name is still unseen. Binaries come before the unbuilt files: a name the build gets only from a
            // binary is no entry point of the carve even when an unbuilt copy of its source sits in the tree, and the
            // unbuilt files are most of a big tree.
            var rnSw = System.Diagnostics.Stopwatch.StartNew();
            void RootNamesPart(string part) { summary[$"time.rootNames.{part}.ms"] = rnSw.ElapsedMilliseconds; rnSw.Restart(); Progress($"rootNames {part}"); }
            Scan(parseRels.Where(r => !bigRels.Contains(r) && !notBuilt.Contains(r)).Select(r => fullByRel[r]));
            if (check.AnyPending) Scan(buildLogs.Distinct());
            if (check.AnyPending && buildOpenedOutside is not null) Scan(buildOpenedOutside);
            // An entry point only assembly defines (Reset_Handler in a startup .S); one past maxParseBytes in pieces.
            if (check.AnyPending)
                Parallel.ForEach(treeFiles.Where(p => EmittedLinkCheck.IsAssembly(p) && !Excluded(p)),
                    new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, (f, state) =>
                    {
                        if (!check.AnyPending) { state.Stop(); return; }
                        try
                        {
                            if (SafeLength(f) <= maxParseBytes) check.Add(CodeCarver.Core.Util.IoMeter.ReadAllText(f));
                            else foreach (var chunk in CodeCarver.Core.Util.TextChunks.WithoutBlockComments(CodeCarver.Core.Util.IoMeter.ReadLines(f)))
                                    check.Add(chunk);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    });
            RootNamesPart("built");
            var missing = check.Missing();
            if (missing.Count > 0)
            {
                // A name no built text holds may be defined in a prebuilt binary the tree carries (an archive, an object,
                // a symbol dump): there's no source the build compiles for it, and the binary is copied to every stage as
                // it is. It is no entry point of the carve then: noted and counted, not failed.
                var holding = new System.Collections.Concurrent.ConcurrentBag<string>();
                Parallel.ForEach(TreeBinaries(), new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, (f, state) =>
                {
                    if (!check.AnyPending) { state.Stop(); return; }
                    if (check.AddBinary(f)) holding.Add(f);
                });
                var stillMissing = new HashSet<string>(check.Missing(), StringComparer.Ordinal);
                var inBinaries = missing.Where(m => !stillMissing.Contains(m)).ToHashSet(StringComparer.Ordinal);
                if (inBinaries.Count > 0)
                {
                    roots = roots.Where(r => !inBinaries.Contains(r)).ToArray();
                    err.WriteLine($"  roots   : {inBinaries.Count:N0} entry point(s) are defined only in {holding.Count:N0} prebuilt binary file(s) "
                        + $"(no source the build compiles) -> not carved; the binaries are kept as they are, e.g. "
                        + $"{Path.GetRelativePath(dir, holding.First()).Replace('\\', '/')}");
                }
                summary["roots.entryPointsOnlyInBinaries"] = inBinaries.Count;
                summary["roots.binaryFilesHoldingEntryPoints"] = holding.Count;
                RootNamesPart("binaries");
            }
            if (check.AnyPending && notBuilt.Count > 0)
            {
                Scan(parseRels.Where(r => !bigRels.Contains(r) && notBuilt.Contains(r)).Select(r => fullByRel[r]));
                RootNamesPart("unbuilt");
            }
            missing = check.Missing();
            if (missing.Count > 0)
            {
                // Near misses from the built files' names followed by '(' (functions and function-like macros).
                var near = missing.ToDictionary(m => m, _ => new SortedSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
                var call = new System.Text.RegularExpressions.Regex(@"(?<![\w$])([A-Za-z_][\w$]*)\s*\(", System.Text.RegularExpressions.RegexOptions.Compiled);
                Parallel.ForEach(parseRels.Where(r => !bigRels.Contains(r) && !notBuilt.Contains(r)), rel =>
                {
                    string text;
                    try { text = CodeCarver.Core.Util.IoMeter.ReadAllText(fullByRel[rel]); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
                    foreach (System.Text.RegularExpressions.Match mt in call.Matches(text))
                    {
                        var w = mt.Groups[1].Value;
                        foreach (var m in missing)
                            if (Math.Abs(w.Length - m.Length) <= 2 && Distance(w, m) <= 2)
                                lock (near) near[m].Add(w);
                    }
                });
                foreach (var m in missing)
                    err.WriteLine($"  warn    : requested root '{m}' was NOT found: the name occurs nowhere in the tree, the build logs, the "
                        + "headers the build opened or a prebuilt binary, and no ## paste could build it"
                        + (near[m].Count > 0 ? $" — did you mean: {string.Join(", ", near[m].Take(3))}?" : ""));
                err.WriteLine($"{missing.Count} of {requested} entry point(s) can't resolve — failing before the graph is built. "
                    + "Fix or remove the name in entryPoints.");
                return 1;
            }
        }
        Mark("rootNames");
        // With a compiler to run and the build's commands, its own preprocessor decides the #if branches (see
        // CompilerPreprocess): config-header macros, #undef and include order included. Only GCC/Clang-style drivers run:
        // one named like a configured compiler runs as that compiler, another only from the full path the log gives.
        if (probeCompiler is not null && buildCmds.Count > 0 && lang is "c" or "cpp")
        {
            static string DriverName(string d) => Path.GetFileNameWithoutExtension(d.Replace('\\', '/').Split('/')[^1]).ToLowerInvariant();
            string? Resolve(string c)
            {
                if (File.Exists(c)) return Path.GetFullPath(c);
                foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
                    foreach (var ext in OperatingSystem.IsWindows() ? new[] { ".exe", "" } : new[] { "" })
                    {
                        try { var p = Path.Combine(d, c + ext); if (File.Exists(p)) return p; } catch (ArgumentException) { }
                    }
                return null;
            }
            var configured = cv.Compilers.Where(CompilerPreprocess.IsGccFamily)
                                         .Select(c => (Name: DriverName(c), Exe: Resolve(c))).Where(c => c.Exe is not null).ToList();
            var exeFor = new System.Collections.Concurrent.ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
            string? DriverFor(CompileCommand c)
            {
                if (c.Driver is not { } d) return configured.Count == 1 ? configured[0].Exe : null;
                return exeFor.GetOrAdd(d, d2 =>
                {
                    if (!CompilerPreprocess.IsGccFamily(d2)) return null;   // MSVC-style -E prints #line; other tools may do anything
                    var name = DriverName(d2);
                    return configured.FirstOrDefault(c2 => c2.Name == name).Exe ?? (Path.IsPathFullyQualified(d2) ? Resolve(d2) : null);
                });
            }
            var absCmds = RunOnce(buildCmds.Select(c => c with { Directory = Path.IsPathFullyQualified(c.Directory) ? c.Directory : Path.GetFullPath(Path.Combine(dir, c.Directory)) }));
            summary["world.preprocessed.duplicateCommands"] = buildCmds.Count - absCmds.Count;
            // Headers are decided only when every translation unit the build compiles has a command that ran.
            var tuExts = new[] { ".c", ".cc", ".cpp", ".cxx", ".c++", ".m", ".mm" };
            var units = parseRels.Where(r => !notBuilt.Contains(r) && tuExts.Any(e => r.EndsWith(e, StringComparison.OrdinalIgnoreCase)));
            exactPre = CompilerPreprocess.Run(absCmds, dir, DriverFor, CmdRel, units);
            exactPre.IncludedByAnother = includedCFiles.Contains;   // filled by the file scan below
            summary["world.preprocessed.commands"] = exactPre.Commands;
            summary["world.preprocessed.failed"] = exactPre.Failed;
            summary["world.preprocessed.failedMissingPaths"] = exactPre.MissingPaths;
            summary["world.preprocessed.refused"] = exactPre.Refused;
            summary["world.preprocessed.filesDecided"] = exactPre.FilesDecided;
            const long Mb = 1024 * 1024;
            summary["world.preprocessed.mem.budgetMb"] = exactPre.BudgetBytes / Mb;
            summary["world.preprocessed.mem.peakOneMb"] = exactPre.PeakChildBytes / Mb;
            summary["world.preprocessed.mem.peakAllMb"] = exactPre.PeakTotalBytes / Mb;
            summary["world.preprocessed.mem.peakRunning"] = exactPre.PeakRunning;
            summary["world.preprocessed.mem.rerunForMemory"] = exactPre.Evictions;
            summary["world.preprocessed.mem.overBudgetAlone"] = exactPre.OverBudgetAlone;
            err.WriteLine($"  config  : preprocessed {exactPre.Succeeded:N0} of {exactPre.Commands:N0} compile command(s) with the build's compiler -> "
                + $"#if branches of {exactPre.FilesDecided:N0} file(s) decided exactly"
                + (exactPre.Failed > 0 ? $"; {exactPre.Failed:N0} not run ({exactPre.MissingPaths:N0} name a path missing here, "
                                         + $"{exactPre.Refused:N0} refused), so headers keep the scanner's answer" : ""));
            err.WriteLine($"  config  : compiler memory: at most {exactPre.PeakTotalBytes / Mb:N0} MB in {exactPre.PeakRunning:N0} run(s) at once, {exactPre.PeakChildBytes / Mb:N0} MB in one, "
                + $"of a {exactPre.BudgetBytes / Mb:N0} MB budget (memoryStopMb less the carve's own)"
                + (exactPre.Evictions > 0 ? $"; {exactPre.Evictions:N0} stopped and run again to stay in it" : "")
                + (exactPre.OverBudgetAlone > 0 ? $"; {exactPre.OverBudgetAlone:N0} needed more than the budget alone and ran alone" : ""));
        }
        Mark("preprocess");
        static string UsedFor(int unitsWithout) => " -> the big headers keep only the defines the compiles used"
            + (unitsWithout > 0 ? $", in each stage whose kept source files all have a command ({unitsWithout:N0} in the tree have none)" : "");
        // What the build's compiles used, from -E -dU (docs/USED-MACROS.md): trusted only when every compile command has
        // its file, and then, in each stage, only when every source file the stage keeps has a command.
        IReadOnlySet<ulong>? usedMacros = null;
        IReadOnlySet<ulong>? usedFollow = null;   // names to keep with what their bodies name (pp-trace past a stubbed header)
        HashSet<string>? usedLogged = null;   // the source files the log's commands compile
        var usedTuExts = new[] { ".c", ".cc", ".cpp", ".cxx", ".c++", ".m", ".mm" };
        if (cv.UsedMacros.Count > 0)
        {
            if (buildCmds.Count == 0)
            {
                err.WriteLine("usedMacros needs the build log the files came from: set buildLogs in the same [builds.X].");
                return 2;
            }
            var um = CodeCarver.Core.Preprocess.UsedMacros.Read(cv.UsedMacros);
            var logged = buildCmds.Select(CmdRel).Where(r => r is not null).Select(r => r!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unitsWithout = parseRels.Count(r => !notBuilt.Contains(r) && usedTuExts.Any(e => r.EndsWith(e, StringComparison.OrdinalIgnoreCase)) && !logged.Contains(r));
            var cov = um.Check(RunOnce(buildCmds), dir, MapPath, 0);   // builds sharing a command share its file; source files without a command: checked per stage, kept ones only
            summary["world.usedMacros.files"] = um.Files;
            summary["world.usedMacros.incomplete"] = um.Incomplete;
            summary["world.usedMacros.noSource"] = um.NoSource;
            summary["world.usedMacros.noMacros"] = um.NoMacros;
            summary["world.usedMacros.duplicates"] = um.Duplicates;
            summary["world.usedMacros.names"] = um.Names.Count;
            summary["world.usedMacros.commands"] = cov.Commands;
            summary["world.usedMacros.commandsCovered"] = cov.Covered;
            summary["world.usedMacros.unitsWithoutCommand"] = unitsWithout;
            summary["world.usedMacros.trusted"] = cov.Complete ? 1 : 0;
            if (cov.Complete) { usedMacros = um.Names; usedLogged = logged; }
            err.WriteLine($"  config  : used macros: {um.Files:N0} file(s), {um.Names.Count:N0} name(s), {cov.Covered:N0} of {cov.Commands:N0} compile command(s) covered"
                + (cov.Complete ? UsedFor(unitsWithout)
                   : $"; NOT trusted ({string.Join(", ", new[] {
                         cov.Commands - cov.Covered > 0 ? $"{cov.Commands - cov.Covered:N0} command(s) without a file" : null,
                         um.Incomplete > 0 ? $"{um.Incomplete:N0} file(s) not ending in {CodeCarver.Core.Preprocess.UsedMacros.OkLine}" : null,
                         um.NoSource > 0 ? $"{um.NoSource:N0} naming no source" : null,
                         um.NoMacros > 0 ? $"{um.NoMacros:N0} with no #define (not -dU output?)" : null,
                     }.Where(x => x is not null))}), so the header carve models the paste macros itself"));
        }
        // The same names for a Clang build, from LLVM's pp-trace run here on the build log's commands (docs/USED-MACROS.md).
        if (cv.PpTraces.Count > 0)
        {
            if (cv.PpTraces.Count > 1 || cv.UsedMacros.Count > 0)
            {
                err.WriteLine(cv.PpTraces.Count > 1
                    ? $"the selected builds name {cv.PpTraces.Count} different ppTrace exes; one carve runs one: {string.Join(", ", cv.PpTraces)}"
                    : "ppTrace and usedMacros both say what the compiles used: set one of them.");
                return 2;
            }
            if (buildCmds.Count == 0)
            {
                err.WriteLine("ppTrace runs the build log's compile commands: set buildLogs in the same [builds.X].");
                return 2;
            }
            var exe = FindExe(cv.PpTraces[0])!;   // checked with the other inputs
            var absCmds = RunOnce(buildCmds.Select(c => c with { Directory = Path.IsPathFullyQualified(c.Directory) ? c.Directory : Path.GetFullPath(Path.Combine(dir, c.Directory)) }));
            summary["world.ppTrace.duplicateCommands"] = buildCmds.Count - absCmds.Count;
            var logged = buildCmds.Select(CmdRel).Where(r => r is not null).Select(r => r!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unitsWithout = parseRels.Count(r => !notBuilt.Contains(r) && usedTuExts.Any(e => r.EndsWith(e, StringComparison.OrdinalIgnoreCase)) && !logged.Contains(r));
            err.WriteLine($"  config  : running pp-trace on {absCmds.Count:N0} compile command(s) ...");
            var trace = CodeCarver.Core.Preprocess.PpTrace.Run(exe, absCmds, root: dir, dropOptions: cv.PpTraceDropOptions, extraArgs: cv.PpTraceArgs, treeFiles: parseRels);
            var trusted = trace.Complete;   // source files without a command: checked per stage, kept ones only
            summary["world.ppTrace.version"] = trace.Version ?? "unknown";
            summary["world.ppTrace.commands"] = trace.Commands;
            summary["world.ppTrace.notPreprocessed"] = trace.NotPreprocessed;
            summary["world.ppTrace.succeeded"] = trace.Succeeded;
            summary["world.ppTrace.succeeded.pastParseErrors"] = trace.SucceededPastParseErrors;
            summary["world.ppTrace.succeeded.pastWarningsAsErrors"] = trace.SucceededPastWarningsAsErrors;
            summary["world.ppTrace.succeeded.pastStubbedHeaders"] = trace.SucceededPastStubbedHeaders;
            summary["world.ppTrace.headersStubbed"] = trace.HeadersStubbed;
            foreach (var stop in Enum.GetValues<CodeCarver.Core.Preprocess.PpTrace.StubStop>().Skip(1))
                summary["world.ppTrace.stubStoppedBy." + char.ToLowerInvariant(stop.ToString()[0]) + stop.ToString()[1..]] = trace.StubStoppedBy[(int)stop];
            summary["world.ppTrace.failed"] = trace.Failed;
            summary["world.ppTrace.missingPaths"] = trace.MissingPaths;
            summary["world.ppTrace.missing.workDir"] = trace.MissingWorkDir;
            summary["world.ppTrace.missing.source"] = trace.MissingSource;
            summary["world.ppTrace.missing.forcedInclude"] = trace.MissingForcedInclude;
            summary["world.ppTrace.ranWithoutOutsideDirs"] = trace.RanWithoutOutsideDirs;
            summary["world.ppTrace.ranWithoutDirsInRoot"] = trace.RanWithoutDirsInRoot;
            summary["world.ppTrace.missingDirsInRoot"] = trace.MissingDirsInRoot;
            summary["world.ppTrace.missingDirsInRootFromBuild"] = trace.MissingDirsInRootFromBuild;
            summary["world.ppTrace.refused"] = trace.Refused;
            summary["world.ppTrace.incomplete"] = trace.Incomplete;
            summary["world.ppTrace.timedOut"] = trace.TimedOut;
            summary["world.ppTrace.failedBy.crash"] = trace.FailedCrash;
            summary["world.ppTrace.failedBy.headerNotFound"] = trace.FailedHeaderNotFound;
            summary["world.ppTrace.failedBy.headerNotFound.cLibrary"] = trace.FailedHeaderNotFoundCLibrary;
            summary["world.ppTrace.failedBy.option"] = trace.FailedOption;
            summary["world.ppTrace.failedBy.error"] = trace.FailedError;
            summary["world.ppTrace.failedBy.error.errorLimit"] = trace.FailedErrorLimit;
            summary["world.ppTrace.failedBy.error.hashError"] = trace.FailedHashError;
            summary["world.ppTrace.failedBy.error.preprocessor"] = trace.FailedPreprocessorError;
            summary["world.ppTrace.failedBy.error.preprocessor.noFlag"] = trace.FailedPreprocessorErrorNoFlag;
            summary["world.ppTrace.errorKinds"] = trace.ErrorKinds.Count == 0 ? "none" : string.Join(" | ", trace.ErrorKinds.Select(k => $"{k.Kind}:{k.Runs}"));
            summary["world.ppTrace.errorFlags"] = trace.ErrorFlags.Count == 0 ? "none" : string.Join(",", trace.ErrorFlags.Select(f => $"{f.Flag}:{f.Runs}"));
            summary["world.ppTrace.failedBy.error.other"] = trace.FailedOtherError;
            summary["world.ppTrace.failedBy.noMessage"] = trace.FailedNoMessage;
            summary["world.ppTrace.failedBy.notStarted"] = trace.FailedNotStarted;
            summary["world.ppTrace.headersNotFound"] = trace.HeadersNotFound;
            summary["world.ppTrace.headersNotFound.inTree"] = trace.HeadersNotFoundInTree;
            summary["world.ppTrace.headersNotFound.includedOutside"] = trace.HeadersNotFoundIncludedOutside;
            summary["world.ppTrace.headersNotFound.withoutBuildDir"] = trace.HeadersNotFoundWithoutBuildDir;
            summary["world.ppTrace.headersNotFound.withoutOutsideDir"] = trace.HeadersNotFoundWithoutOutsideDir;
            summary["world.ppTrace.optionErrors"] = trace.OptionErrors;
            summary["world.ppTrace.args"] = cv.PpTraceArgs.Count;
            summary["world.ppTrace.dropped.commands"] = trace.CommandsWithDropped;
            summary["world.ppTrace.dropped.options"] = trace.OptionsDropped;
            summary["world.ppTrace.dropped.patternsUnused"] = trace.DropPatternsUnused;
            summary["world.ppTrace.names"] = trace.Names.Count;
            summary["world.ppTrace.unitsWithoutCommand"] = unitsWithout;
            // A source file no command compiles that a compile read (a .c another one #includes): its macros are traced.
            var read = trace.FilesRead.Select(f => CmdRel(new CompileCommand { Directory = dir, File = f })).Where(r => r is not null).Select(r => r!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            summary["world.ppTrace.unitsWithoutCommandRead"] = parseRels.Count(r => !notBuilt.Contains(r) && usedTuExts.Any(e => r.EndsWith(e, StringComparison.OrdinalIgnoreCase))
                && !logged.Contains(r) && read.Contains(r));
            summary["world.ppTrace.trusted"] = trusted ? 1 : 0;
            const long Mb = 1024 * 1024;
            summary["world.ppTrace.mem.budgetMb"] = trace.BudgetBytes / Mb;
            summary["world.ppTrace.mem.peakOneMb"] = trace.PeakChildBytes / Mb;
            summary["world.ppTrace.mem.peakAllMb"] = trace.PeakTotalBytes / Mb;
            summary["world.ppTrace.mem.peakRunning"] = trace.PeakRunning;
            summary["world.ppTrace.mem.rerunForMemory"] = trace.Evictions;
            summary["world.ppTrace.mem.overBudgetAlone"] = trace.OverBudgetAlone;
            summary["world.ppTrace.namesPastStubs"] = trace.NamesPastStubs.Count;
            summary["world.ppTrace.filesPastStubs"] = trace.FilesPastStubs;
            if (trusted) { usedMacros = trace.Names; usedFollow = trace.NamesPastStubs; usedLogged = logged; usedLogged.UnionWith(read); }
            // Where the missing headers might be: this machine's console only (names and paths), never a summary key.
            foreach (var (header, dirs) in trace.HeadersNotFoundWhere.Take(20))
                err.WriteLine($"  warn    : pp-trace: '{header}' not found" + (dirs.Count == 0 ? "" :
                    $"; the commands failing on it name {dirs.Count:N0} include dir(s) outside the root that aren't on this machine (pathMap or ppTraceArgs): "
                    + string.Join(", ", dirs.Take(10)) + (dirs.Count > 10 ? $", +{dirs.Count - 10:N0} more" : "")));
            if (trace.SucceededPastStubbedHeaders > 0)
                err.WriteLine($"  config  : pp-trace: {trace.SucceededPastStubbedHeaders:N0} run(s) lacked only header(s) outside the tree that aren't on this machine "
                    + $"({trace.HeadersStubbed:N0} in all) and ran clean with an empty one in each one's place: the tree's macros they use are counted, and every name the tree's files they read hold, but on #define lines ({trace.NamesPastStubs.Count:N0} from {trace.FilesPastStubs:N0} file(s))");
            var ran = trace.Failed - trace.MissingPaths - trace.Refused - trace.Incomplete;
            err.WriteLine($"  config  : pp-trace ({trace.Version ?? "version unknown"}): {trace.Succeeded:N0} of {trace.Commands:N0} compile command(s) ran clean, {trace.Names.Count:N0} name(s)"
                + (trusted ? UsedFor(unitsWithout)
                   : $"; NOT trusted ({string.Join(", ", new[] {
                         trace.Commands == 0 ? "no command to run" : null,
                         ran > 0 ? $"{ran:N0} failed: " + string.Join(", ", new[] {
                             trace.TimedOut > 0 ? $"{trace.TimedOut:N0} over the time limit" : null,
                             trace.FailedHeaderNotFound > 0 ? $"{trace.FailedHeaderNotFound:N0} an include not found ({trace.HeadersNotFound:N0} header(s); {trace.FailedHeaderNotFoundCLibrary:N0} the C library's: its toolchain folders, pathMap or ppTraceArgs?; of the headers, {trace.HeadersNotFoundInTree:N0} in the tree elsewhere, {trace.HeadersNotFoundIncludedOutside:N0} included from outside the root, {trace.HeadersNotFoundWithoutBuildDir:N0} on a command without a directory the build writes)" : null,
                             trace.FailedErrorLimit > 0 ? $"{trace.FailedErrorLimit:N0} past Clang's error limit" : null,
                             trace.FailedHashError > 0 ? $"{trace.FailedHashError:N0} an #error fired (this Clang's macros differ from the build compiler's?)" : null,
                             trace.FailedPreprocessorError > 0 ? $"{trace.FailedPreprocessorError:N0} an error the preprocessor reported" : null,
                             trace.FailedOtherError > 0 ? $"{trace.FailedOtherError:N0} another error" : null,
                             trace.FailedOption > 0 ? $"{trace.FailedOption:N0} only an option the driver rejected" : null,
                             trace.FailedCrash > 0 ? $"{trace.FailedCrash:N0} pp-trace crashed" : null,
                             trace.FailedNoMessage > 0 ? $"{trace.FailedNoMessage:N0} no error printed" : null,
                             trace.FailedNotStarted > 0 ? $"{trace.FailedNotStarted:N0} didn't start" : null,
                         }.Where(x => x is not null)) : null,
                         trace.MissingPaths > 0 ? $"{trace.MissingPaths:N0} name a path missing here: " + string.Join(", ", new[] {
                             trace.MissingWorkDir > 0 ? $"{trace.MissingWorkDir:N0} the directory it ran in" : null,
                             trace.MissingSource > 0 ? $"{trace.MissingSource:N0} its source" : null,
                             trace.MissingForcedInclude > 0 ? $"{trace.MissingForcedInclude:N0} an -include/-imacros file" : null,
                         }.Where(x => x is not null)) : null,
                         trace.Refused > 0 ? $"{trace.Refused:N0} refused" : null,
                         trace.Incomplete > 0 ? $"{trace.Incomplete:N0} not fully in the log" : null,
                     }.Where(x => x is not null))}), so the header carve models the paste macros itself"));
            if (trace.SucceededPastParseErrors > 0)
                err.WriteLine($"  config  : pp-trace: {trace.SucceededPastParseErrors:N0} run(s) counted clean although the parse after preprocessing reported errors (a builtin, attribute or asm only the build's compiler knows)"
                    + (trace.SucceededPastWarningsAsErrors > 0 ? $" or -Werror made warnings errors ({trace.SucceededPastWarningsAsErrors:N0})" : "") + ": the preprocessor ran to the end");
            if (trace.OptionErrors > 0)
                err.WriteLine($"  config  : pp-trace: {trace.OptionErrors:N0} run(s) printed an option the driver rejected; that alone doesn't fail a run (ppTraceDropOptions takes one out)");
            if (cv.PpTraceDropOptions.Count > 0)
                err.WriteLine($"  config  : pp-trace: ppTraceDropOptions took {trace.OptionsDropped:N0} argument(s) out of {trace.CommandsWithDropped:N0} command(s)"
                    + (trace.DropPatternsUnused > 0 ? $"; {trace.DropPatternsUnused:N0} pattern(s) matched nothing" : ""));
            if (trace.MissingDirsInRoot > 0)
                err.WriteLine($"  config  : pp-trace: {trace.RanWithoutDirsInRoot:N0} command(s) ran without {trace.MissingDirsInRoot:N0} include director(ies) missing from the tree"
                    + $" ({trace.MissingDirsInRootFromBuild:N0} where the build writes its output), as Clang skips them; a header only they held fails its command");
            err.WriteLine($"  config  : pp-trace memory: at most {trace.PeakTotalBytes / Mb:N0} MB in {trace.PeakRunning:N0} run(s) at once, {trace.PeakChildBytes / Mb:N0} MB in one, "
                + $"of a {trace.BudgetBytes / Mb:N0} MB budget (memoryStopMb less the carve's own)"
                + (trace.Evictions > 0 ? $"; {trace.Evictions:N0} stopped and run again to stay in it" : "")
                + (trace.OverBudgetAlone > 0 ? $"; {trace.OverBudgetAlone:N0} needed more than the budget alone and ran alone" : ""));
        }
        if (perFileSpecs.Count > 0)
        {
            // D-B: translation units no compile command covers are resolved open-world; say how many.
            var tuExt = new[] { ".c", ".cc", ".cpp", ".cxx", ".c++", ".m", ".mm" };
            var unlogged = parseRels.Count(r => tuExt.Any(e => r.EndsWith(e, StringComparison.OrdinalIgnoreCase)) && !perFileSpecs.ContainsKey(r));
            diag.Set("unloggedSourceFiles", unlogged);
            summary["world.unloggedSourceFiles"] = unlogged;
            summary["world.incompleteDefineSetFiles"] = openWorldFiles.Count;
            if (unlogged > 0)
                err.WriteLine($"  build   : {unlogged} source file(s) appear in no compile command -> open-world for them (both #ifdef branches kept)");
            if (openWorldFiles.Count > 0)
                err.WriteLine($"  build   : {openWorldFiles.Count} logged file(s) have an incomplete define set (unreadable @response or forced include, or make -j printed the compile while several directories were open) -> open-world");
        }

        // STREAMING ingestion: instead of reading the whole tree's text into a list up front (peak memory = every
        // source byte at once), we read each file ON DEMAND via ReadRel and release it before the next. Returns ""
        // for a skip/keep-whole file (big/dense) — the front-end registers a File node and copies it verbatim,
        // never parsing it. A file that can't be read is ALSO kept whole (empty text) rather than silently dropped
        // — the sounder choice; the emitter's copy is best-effort so an unreadable kept file can't crash the emit.
        // ReadRel may be called more than once per file (a scope-macro pre-pass, the parse pass, include scans);
        // the OS file cache serves the re-reads, so peak memory — not I/O — is what this trades for.
        // Repetitive per-file warnings (one per unresolved include, one per front-end note) are capped on the
        // console and written in full to codecarver/warnings.txt in every stage (review RB10).
        const int WarnConsoleCap = 20;
        var warnLog = new List<string>();
        var warnShown = new Dictionary<string, int>(StringComparer.Ordinal);
        void CappedWarn(string category, string msg)
        {
            warnLog.Add(msg);
            var n = warnShown.GetValueOrDefault(category);
            warnShown[category] = n + 1;
            if (n < WarnConsoleCap) err.WriteLine("  warn    : " + msg);
        }
        void FlushCappedWarn(string category)
        {
            var n = warnShown.GetValueOrDefault(category);
            if (n > WarnConsoleCap) err.WriteLine($"  warn    : (+{n - WarnConsoleCap} more {category} warnings — all in codecarver/warnings.txt)");
        }
        var readErrors = 0;
        var readWarned = new HashSet<string>(StringComparer.Ordinal);
        // Read-ahead: every pass walks parseRels in order, so reading file i starts the next ReadAhead.Window on the
        // thread pool (a network drive waits a round trip per file: a work-shaped tree's macro pre-pass took 4.5 s on a
        // share against 0.15 s locally). At most a window of texts is held; a read out of order just reads.
        var relIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < parseRels.Count; i++) relIndex.TryAdd(parseRels[i], i);
        CodeCarver.Core.Util.ReadAhead.EnsureThreads();
        var ahead = new Dictionary<int, Task<(string? Text, Exception? Error)>>();
        var aheadAt = -1;   // the furthest file the parse has read
        var taken = new HashSet<int>();   // files near it already read (or being read)
        (string? Text, Exception? Error) Load(string full)
        {
            try { return (CodeCarver.Core.Util.IoMeter.ReadAllText(full), null); }
            catch (Exception ex) { return (null, ex); }
        }
        bool Readable(string rel) => !skipParse.Contains(rel) && !notBuilt.Contains(rel) && fullByRel.ContainsKey(rel);
        string ReadRel(string rel)
        {
            if (!Readable(rel)) return "";
            var full = fullByRel[rel];
            (string? Text, Exception? Error) got;
            Task<(string? Text, Exception? Error)>? pre = null;
            // The parse reads several files at once, in nearly path order: the read-ahead follows the furthest of them and
            // keeps what the ones just behind still need. A read well behind that (a header a template reads) is read alone.
            const int W = CodeCarver.Core.Util.ReadAhead.Window;
            if (relIndex.TryGetValue(rel, out var at))
                lock (ahead)
                    if (at >= aheadAt - 2 * W)
                    {
                        aheadAt = Math.Max(aheadAt, at);
                        foreach (var k in ahead.Keys.Where(k => k < aheadAt - 2 * W).ToList()) ahead.Remove(k);
                        taken.RemoveWhere(k => k < aheadAt - 2 * W);
                        ahead.Remove(at, out pre);
                        taken.Add(at);   // read now: not read ahead again for a file just behind
                        for (var j = at + 1; j < parseRels.Count && j <= at + W; j++)
                            if (!ahead.ContainsKey(j) && !taken.Contains(j) && Readable(parseRels[j]))
                            {
                                var next = fullByRel[parseRels[j]];
                                ahead[j] = Task.Run(() => Load(next));
                            }
                    }
            got = pre is not null ? pre.GetAwaiter().GetResult() : Load(full);
            if (got.Text is { } text) return text;
            var ex = got.Error!;
            lock (readWarned)
            {   // an unreadable/locked/odd file must not sink the whole run
                if (readWarned.Add(rel))
                {
                    readErrors++;
                    if (readErrors <= 12) err.WriteLine($"  warn    : could not read {rel} ({ex.GetType().Name}) — kept whole, not parsed");
                }
                return "";
            }
        }

        // Reference-only includes: local #included files with a NON-source extension (.inc/.def/generated
        // tables) that are textually part of a .c but which we don't parse as C. A function/global called only
        // from such a table (LLVM-style GenDisassemblerTables.inc) would otherwise be dropped and left dangling
        // once the emitter copies the include. Gather them (recursively) so the front-end keeps what they name.
        var refIncludes = new List<(string Rel, string Text)>();
        // The include scan reads every parsed file; the two scans after it (a logged .c #included by another file, and
        // the macro pre-pass) take what they need from that read rather than reading every file again (on a share each
        // read waits a round trip, and a big tree is read whole each time). By rel, each parsed file the scan read.
        var seeded = new Dictionary<string, (string[] SourceIncludes, string[] Quoted, int Computed)>(StringComparer.Ordinal);
        // The tree's quoted includes, for every emit of the run (check rounds, stages): the include scan's read gives each
        // parsed file's, so the emit doesn't read the file (or its copy, from the output) again.
        var includeScan = new FileTreeEmitter.IncludeScan();
        // So does the roots step's search for symbols placed in a section a linker script KEEPs: when the tree has a
        // linker script, each scanned file's placements, by rel (only files that have one).
        bool IsLinkerScript(string p) => Path.GetExtension(p).ToLowerInvariant() is ".ld" or ".lds" or ".ldscript";
        var sectionsWanted = lang is "c" or "cpp" && treeFiles.Any(p => IsLinkerScript(p) && !Excluded(p));
        var seededSections = new Dictionary<string, (string Symbol, string Section)[]>(StringComparer.Ordinal);
        var srcExts = new[] { ".c", ".cc", ".cpp", ".cxx", ".c++" };
        var macroFactsWanted = defines is not null && closedWorld && closureLang;
        var seedDefined = new HashSet<string>(StringComparer.Ordinal);
        var seedCond = new HashSet<string>(StringComparer.Ordinal);
        // PP1 (the macro pre-pass, below): every macro name #defined/#undef'd anywhere in the tree, and every name an #if
        // tests. Any directive spelling: #, the digraph %:, the trigraph ??=.
        // A comment may come first: `/* old */ #if X` (review W5).
        var hash = @"(?:/\*[^\r\n]*?\*/[ \t]*)*" + CodeCarver.Core.Preprocess.SourceText.DirectiveStart;
        var defRe = new System.Text.RegularExpressions.Regex(@"^\s*" + hash + @"\s*(?:define|undef)\s+([A-Za-z_]\w*)",
            System.Text.RegularExpressions.RegexOptions.Multiline);
        // The condition runs on over backslash-newline splices (`#if defined(A) && \` / `defined(B)`), and over a
        // comment open at the end of the line (`#if defined(A) /* ...` / `... */ && defined(B)`).
        var condRe = new System.Text.RegularExpressions.Regex(@"^\s*" + hash + @"\s*(?:if|ifdef|ifndef|elif|elifdef|elifndef)\b((?:\\\r?\n|/\*(?:[^*]|\*(?!/))*\*/|[^\r\n])*)",
            System.Text.RegularExpressions.RegexOptions.Multiline);
        var identRe = new System.Text.RegularExpressions.Regex(@"[A-Za-z_]\w*");
        // Review W1: by rel, what each scanned file's #ifs test and the basenames it #includes ("..." and <...>), so the
        // names a system header the tree lacks may define can be found per translation unit.
        var includeFacts = new Dictionary<string, (string[] Tested, string[] Quoted, string[] Angled)>(StringComparer.Ordinal);
        var incNameRe = new System.Text.RegularExpressions.Regex(@"^\s*#\s*include(?:_next)?\s*(?:""([^""]+)""|<([^>]+)>)",
            System.Text.RegularExpressions.RegexOptions.Multiline);
        Dictionary<string, List<string>>? includeRelsByBase = null;
        // The seeds and every scanned file they #include, transitively (by basename: over-approximate).
        HashSet<string> IncludeClosure(IEnumerable<string> seeds)
        {
            if (includeRelsByBase is null)
            {
                includeRelsByBase = new(StringComparer.OrdinalIgnoreCase);
                foreach (var rel in includeFacts.Keys)
                {
                    var bn = Path.GetFileName(rel);
                    if (!includeRelsByBase.TryGetValue(bn, out var rl)) includeRelsByBase[bn] = rl = new List<string>();
                    rl.Add(rel);
                }
            }
            var seen = new HashSet<string>(seeds, StringComparer.Ordinal);
            var queue = new Queue<string>(seen);
            while (queue.Count > 0)
            {
                if (!includeFacts.TryGetValue(queue.Dequeue(), out var f)) continue;
                foreach (var inc in f.Quoted.Concat(f.Angled.Select(a => Path.GetFileName(a))))
                    if (includeRelsByBase.TryGetValue(inc, out var rl))
                        foreach (var r in rl) if (seen.Add(r)) queue.Enqueue(r);
            }
            return seen;
        }
        var interned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Intern(string s) => interned.TryGetValue(s, out var i) ? i : interned[s] = s;
        void ScanMacroNames(string text, HashSet<string> defined, HashSet<string> tested, string? rel = null)
        {
            if (!text.Contains('#')) return;
            foreach (System.Text.RegularExpressions.Match m in defRe.Matches(text))
            {
                defined.Add(m.Groups[1].Value);
                if (m.ValueSpan.Contains("undef", StringComparison.Ordinal)) undefinedSomewhere.Add(m.Groups[1].Value);
            }
            var mine = rel is null ? null : new HashSet<string>(StringComparer.Ordinal);
            foreach (System.Text.RegularExpressions.Match m in condRe.Matches(text))
                foreach (System.Text.RegularExpressions.Match id in identRe.Matches(m.Groups[1].Value))
                {
                    tested.Add(id.Value);
                    mine?.Add(tested.TryGetValue(id.Value, out var t) ? t : id.Value);
                }
            if (rel is null || !text.Contains("include", StringComparison.Ordinal) && mine!.Count == 0) return;
            List<string> quotedNames = new(), angledNames = new();
            foreach (System.Text.RegularExpressions.Match m in incNameRe.Matches(text))
                if (m.Groups[1].Success) quotedNames.Add(Intern(Path.GetFileName(m.Groups[1].Value)));
                else angledNames.Add(Intern(m.Groups[2].Value.Trim()));
            if (mine!.Count > 0 || quotedNames.Count > 0 || angledNames.Count > 0)
                includeFacts[rel] = (mine.ToArray(), quotedNames.ToArray(), angledNames.ToArray());
        }
        // Quoted #includes, kept per file so the ones that leave the tree (or resolve nowhere) can be followed.
        var anyIncRe = new System.Text.RegularExpressions.Regex(@"^\s*#\s*include\s*(?:""([^""]+)""|<([^>]+)>|([A-Za-z_]\w*))",
            System.Text.RegularExpressions.RegexOptions.Multiline);
        (string[] Quoted, int Computed) QuotedIncludes(string text)
        {
            if (!text.Contains("include", StringComparison.Ordinal)) return (Array.Empty<string>(), 0);
            var q = new List<string>();
            var computed = 0;
            foreach (System.Text.RegularExpressions.Match m in anyIncRe.Matches(text))
                if (m.Groups[1].Success) q.Add(m.Groups[1].Value);
                else if (m.Groups[3].Success) computed++;
            return (q.ToArray(), computed);
        }
        // Directory listings shared by everything below that follows #includes (FileLookup).
        var fileLookup = new CodeCarver.Core.Util.FileLookup();
        if (closureLang && lang is "c" or "cpp")
        {
            var rootFull = Path.GetFullPath(dir);
            // "/repo2" is not under "/repo" (RB9); a drive root (X:\) keeps its one separator, or nothing was under it.
            var rootUnder = CodeCarver.Core.Util.PathComparer.DirectoryPrefix(rootFull, Path.DirectorySeparatorChar);
            var have = paths.Select(Path.GetFullPath).ToHashSet(CodeCarver.Core.Util.PathComparer.Default);
            var gathered = new HashSet<string>(CodeCarver.Core.Util.PathComparer.Default);
            var incRe = new System.Text.RegularExpressions.Regex("^\\s*#\\s*include\\s+\"([^\"]+)\"",
                System.Text.RegularExpressions.RegexOptions.Multiline);

            // Search dirs for non-sibling resolution: the -I/-isystem dirs from EVERY --build-log (the real build
            // finds an .inc via -I from ANOTHER subdirectory — resolving only beside the includer dropped it
            // silently and the carved tree wouldn't compile: eval-#4 BUG 1). Reuses the already-parsed buildCmds.
            //
            // CRITICAL: resolve each command's -I against THAT COMMAND'S working directory (compile_commands
            // 'directory', or a text log's leading `cd`), NOT the carve root. A relative `-Icfg` from
            // proj/src/app means proj/src/app/cfg — resolving it against the carve root would silently pick a
            // same-named proj/cfg and emit the WRONG include, making a DB-supplied carve LESS sound than the
            // basename fallback (eval-#9 HIGH). An absolute 'directory' (the JSON-DB norm) is used as-is; a
            // relative or "." directory is taken under the carve root. Out-of-tree resolutions are dropped by
            // the in-tree check in TryCand below, falling back to the (sound, warning) basename search.
            // Thousands of commands repeat the same -I list: each distinct directory is asked about once.
            var searchDirs = new List<string>();
            var askedDirs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var c in buildCmds)
            {
                string baseDir;
                try { baseDir = Path.IsPathFullyQualified(c.Directory) ? c.Directory : Path.GetFullPath(Path.Combine(dir, c.Directory)); }
                catch { baseDir = Path.GetFullPath(dir); }
                foreach (var incDir in c.Includes)
                    try { var f = Path.GetFullPath(Path.Combine(baseDir, incDir)); if (askedDirs.Add(f) && Directory.Exists(f)) searchDirs.Add(f); } catch { }
            }

            // Last-resort basename index of EVERY file in the tree (names only — cheap even on a huge tree),
            // built lazily on the first include that neither a sibling nor a -I dir resolves.
            Dictionary<string, List<string>>? byBase = null;
            Dictionary<string, List<string>> BaseIndex()
            {
                if (byBase is null)
                {
                    byBase = new(StringComparer.OrdinalIgnoreCase);
                    foreach (var f in treeFiles)
                    {
                        var bn = Path.GetFileName(f);
                        if (!byBase.TryGetValue(bn, out var l)) byBase[bn] = l = new List<string>();
                        l.Add(f);
                    }
                }
                return byBase;
            }

            var unresolved = new HashSet<(string, string)>();
            var refViaDirs = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            // Stream the include scan too: the queue holds PATHS, not text — each includer is read, scanned, and
            // released before the next, so this phase also never holds the whole tree in memory. Seeds are the
            // parsed source files (skip/keep-whole files aren't scanned for includes, matching the prior behavior).
            var queue = new Queue<string>();
            var seedRel = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var rel in parseRels)
                if (!skipParse.Contains(rel) && !notBuilt.Contains(rel)) { queue.Enqueue(fullByRel[rel]); seedRel.TryAdd(fullByRel[rel], rel); }
            // An included file was read when it was found (its text is kept in refIncludes): scanned from that text.
            var foundText = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            // A file this scan can't read or size has its #includes not followed: a file only it includes is then not
            // kept, and a run over a network share disagreed with one over a copy of the tree by one such file. Each read
            // is tried twice, and what still fails is a warning and include.readFailures, never a quiet difference.
            var includeReadFailures = 0;
            void ReadFailed(string full, Exception? ex)
            {
                includeReadFailures++;
                CappedWarn("includeRead", $"{Path.GetRelativePath(dir, full).Replace('\\', '/')}: could not be read{(ex is null ? "" : $" ({ex.GetType().Name})")} "
                    + "to follow its quoted #includes — a non-code file only it includes is not kept as code (it is still copied); check it is readable and run again");
            }
            static T Twice<T>(Func<T> read)
            {
                try { return read(); }
                catch (IOException) { Thread.Sleep(250); return read(); }   // a network drive's hiccup: once more
            }
            (string? Text, Exception? Error) TryRead(string full)
            {
                if (foundText.TryRemove(full, out var known)) return (known, null);
                try { return (Twice(() => CodeCarver.Core.Util.IoMeter.ReadAllText(full)), null); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, ex); }
            }
            while (queue.Count > 0)
            {
                // Everything queued now, read ahead in order (what it adds is queued behind it, as one at a time would).
                var batch = queue.ToList();
                queue.Clear();
                foreach (var (fromFull, read) in CodeCarver.Core.Util.ReadAhead.Map(batch, TryRead))
                {
                    if (read.Text is not { } text) { ReadFailed(fromFull, read.Error); continue; }
                    var fromDir = Path.GetDirectoryName(fromFull) ?? dir;
                    if (seedRel.Remove(fromFull, out var seedOf))
                    {
                        var sourceIncludes = perFileSpecs.Count == 0 || !text.Contains("#include", StringComparison.Ordinal) ? Array.Empty<string>()
                            : incRe.Matches(text).Select(m => Path.GetFileName(m.Groups[1].Value))
                                .Where(b => srcExts.Any(e => b.EndsWith(e, StringComparison.OrdinalIgnoreCase))).ToArray();
                        var (q, computed) = macroFactsWanted ? QuotedIncludes(text) : (Array.Empty<string>(), 0);
                        if (macroFactsWanted) ScanMacroNames(text, seedDefined, seedCond, seedOf);
                        seeded[seedOf] = (sourceIncludes, q, computed);
                        includeScan.Know(seedOf, text);
                        if (sectionsWanted && LinkerSectionRootProvider.SectionPlacements(text).ToArray() is { Length: > 0 } placed)
                            seededSections[seedOf] = placed;
                    }
                    foreach (System.Text.RegularExpressions.Match m in incRe.Matches(text))
                    {
                        var inc = m.Groups[1].Value;
                        if (exts.Any(e => inc.EndsWith(e, StringComparison.OrdinalIgnoreCase))) continue; // .h: parsed already
    
                        // Resolve in order: beside the includer, then each -I dir, then (last resort) by basename
                        // anywhere in the tree. Over-approximate: take every in-tree match (sound for building).
                        // Existence comes from directory listings, and each name's -I search runs once.
                        var cands = new List<string>();
                        if (fileLookup.Probe(fromDir, inc) is { } beside && beside.StartsWith(rootUnder, StringComparison.OrdinalIgnoreCase)) cands.Add(beside);
                        if (!refViaDirs.TryGetValue(inc, out var viaDirs))
                            refViaDirs[inc] = viaDirs = searchDirs.Select(sd => fileLookup.Probe(sd, inc))
                                .OfType<string>().Where(f => f.StartsWith(rootUnder, StringComparison.OrdinalIgnoreCase)).ToList();
                        cands.AddRange(viaDirs);
                        if (cands.Count == 0 && BaseIndex().TryGetValue(Path.GetFileName(inc), out var hits))
                        {
                            cands.AddRange(hits);
                            // The basename fallback is over-approximate: if a name occurs in several dirs it emits
                            // ALL of them (sound for building, but a source of bloat). Note it so an over-keep is
                            // attributable -- supply -I via --build-log to resolve it exactly.
                            if (hits.Count > 1 && unresolved.Add(("ambig:" + Path.GetFileName(inc), inc)))
                                CappedWarn("include", $"#include \"{inc}\" matched {hits.Count} files by basename "
                                                        + "(kept all — sound but may over-keep; a build log with -I flags (buildLogs) disambiguates)");
                        }
    
                        if (cands.Count == 0)
                        {
                            var fromRel = Path.GetRelativePath(dir, fromFull).Replace('\\', '/');
                            if (unresolved.Add((fromRel, inc)))
                                CappedWarn("include", $"{fromRel}: #include \"{inc}\" resolved to no file in the tree — "
                                                        + "the carved tree may not compile (a build log with -I flags (buildLogs) resolves it)");
                            continue;
                        }
                        foreach (var target in cands)
                        {
                            // The candidates come from directory listings or the tree walk: they exist. No second
                            // existence check here (on a share a hiccup there dropped the file with no word).
                            if (have.Contains(target) || !gathered.Add(target)) continue;
                            long tlen;
                            try { tlen = Twice(() => SafeLength(target) is var l && l != long.MaxValue ? l : new FileInfo(target).Length); }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ReadFailed(target, ex); continue; }
                            if (tlen > maxParseBytes) continue;   // too big to scan: copied as it is
                            var (read2, readErr) = TryRead(target);
                            if (read2 is not { } itext) { ReadFailed(target, readErr); continue; }
                            refIncludes.Add((Path.GetRelativePath(dir, target).Replace('\\', '/'), itext));
                            foundText[target] = itext;
                            queue.Enqueue(target); // an .inc may include another
                        }
                    }
                }
            }
            summary["include.readFailures"] = includeReadFailures;
        }

        FlushCappedWarn("include");
        FlushCappedWarn("includeRead");

        using ICarveFrontEnd fe = lang switch
        {
            "cpp" => new CppFrontEnd(),
            "csharp" or "cs" => new CSharpFrontEnd(),
            _ => new CFrontEnd(),
        };

        // eval-#11 fix #1: a logged .c that is #included by ANOTHER TU (unity/jumbo, or "#include the .c") is
        // compiled under that includer's config too, so its own per-file define set is unsound. Detect such
        // files (any source-extension local include whose basename matches a logged file) and route them to the
        // universal set via includedCFiles. Over-approximate by basename = sound (universal keeps both branches).
        if (perFileSpecs.Count > 0)
        {
            var keysByBase = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var k in perFileSpecs.Keys)
            {
                var b = Path.GetFileName(k);
                if (!keysByBase.TryGetValue(b, out var l)) keysByBase[b] = l = new List<string>();
                l.Add(k);
            }
            var incRe = new System.Text.RegularExpressions.Regex("^\\s*#\\s*include\\s+\"([^\"]+)\"",
                System.Text.RegularExpressions.RegexOptions.Multiline);
            CodeCarver.Core.Util.Activity.Begin("tree files scanned", parseRels.Count);
            foreach (var rel in parseRels)
            {
                CodeCarver.Core.Util.Activity.Tick();
                IEnumerable<string> bases;
                if (seeded.TryGetValue(rel, out var facts)) bases = facts.SourceIncludes;
                else
                {
                    var text = ReadRel(rel);
                    if (text.Length == 0 || !text.Contains("#include", StringComparison.Ordinal)) continue;
                    bases = incRe.Matches(text).Select(m => Path.GetFileName(m.Groups[1].Value));
                }
                foreach (var incBase in bases)
                {
                    if (!srcExts.Any(e => incBase.EndsWith(e, StringComparison.OrdinalIgnoreCase))) continue;
                    if (keysByBase.TryGetValue(incBase, out var keys))
                        foreach (var k in keys) if (!string.Equals(k, rel, StringComparison.OrdinalIgnoreCase)) includedCFiles.Add(k);
                }
            }
            if (includedCFiles.Count > 0)
                err.WriteLine($"  build   : {includedCFiles.Count} logged .c file(s) are #included by another TU "
                    + "-> using the universal #ifdef config for them (unity/jumbo-safe)");
        }

        // The tree's own build scripts (makefiles, shell scripts, linker scripts...): their -D renames and link flags
        // count even when no build log was given.
        // Also the C source templates the build fills in (table.c.in, config.h.in): see GeneratedCode.
        var buildFiles = new List<(string Rel, string Path)>();
        var shebang = new HashSet<string>(StringComparer.Ordinal);   // extensionless files starting with "#!", by path
        if (lang is "c" or "cpp")
        {
            var cands = treeFiles.Select(p => (Rel: Path.GetRelativePath(dir, p).Replace('\\', '/'), Path: p))
                .Where(f => (LinkFlags.IsBuildScript(f.Rel) || GeneratedCode.IsTemplate(f.Rel) || Path.GetExtension(f.Rel).Length == 0)
                            && !Excluded(f.Path) && SafeLength(f.Path) <= maxParseBytes).ToList();
            // Each extensionless file is opened for its first two bytes: many at a time, as each open over a share waits.
            var bare = cands.Where(f => !LinkFlags.IsBuildScript(f.Rel) && !GeneratedCode.IsTemplate(f.Rel)).Select(f => f.Path).ToList();
            var isShebang = CodeCarver.Core.Util.ReadAhead.Each(bare, Shebang);
            for (var i = 0; i < bare.Count; i++) if (isShebang[i]) shebang.Add(bare[i]);
            buildFiles = cands.Where(f => IsScript(f) || GeneratedCode.IsTemplate(f.Rel)).ToList();
        }
        var buildScripts = buildFiles.Where(IsScript).ToList();
        // A build script by name, or an extensionless file starting with "#!" (a generator: tools/mkhooks).
        bool IsScript((string Rel, string Path) f) => LinkFlags.IsBuildScript(f.Rel) || (Path.GetExtension(f.Rel).Length == 0 && shebang.Contains(f.Path));
        static bool Shebang(string path)
        {
            try
            {
                using var s = File.OpenRead(path);
                return s.ReadByte() == '#' && s.ReadByte() == '!';
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
        var templates = buildFiles.Where(f => GeneratedCode.IsTemplate(f.Rel)).ToList();
        // Build scripts and templates are read by several steps (macros here; link flags, generated code and the files
        // the build names later): read once, many at a time, as each read over a share waits a round trip. Held while
        // they total 256 MB or less; past that, or for a file that failed here, each step reads its own.
        var buildFileText = new Dictionary<string, string>(StringComparer.Ordinal);
        if (buildFiles.Sum(f => SafeLength(f.Path)) <= 256L << 20)
        {
            var texts = CodeCarver.Core.Util.ReadAhead.Each(buildFiles, f =>
            {
                try { return CodeCarver.Core.Util.IoMeter.ReadAllText(f.Path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            });
            for (var i = 0; i < buildFiles.Count; i++)
                if (texts[i] is { } t) buildFileText[buildFiles[i].Path] = t;
        }
        string BuildFileText(string p) => buildFileText.TryGetValue(p, out var t) ? t : SafeRead(p);
        var commandLineMacros = CodeCarver.Core.Preprocess.CommandLineMacros.FromSpecs(
            buildCmds.SelectMany(c => c.Defines).Concat(buildScripts.SelectMany(f => CodeCarver.Core.Preprocess.CommandLineMacros.SpecsInScript(BuildFileText(f.Path)))));

        if (fe is TreeSitterFrontEnd tsfe)
        {
            tsfe.Log = err;
            if (commandLineMacros.Count > 0) tsfe.CommandLineMacros = commandLineMacros;
            var commandLineValues = CodeCarver.Core.Preprocess.CommandLineMacros.ValuesFromSpecs(buildCmds.SelectMany(c => c.Defines));
            if (commandLineValues.Count > 0) tsfe.CommandLineValues = commandLineValues;
            tsfe.UnresolvedIncludeCandidates = buildOpenedRels;
            if (parseTimeoutMs is not null) tsfe.ParseBudgetMs = parseTimeoutMs.Value;
            if (maxSymbolsPerFile is not null) tsfe.PerFileSymbolBudget = maxSymbolsPerFile.Value;
            if (cv.SplitParseChars is long spc and > 0) tsfe.SplitMinChars = (int)spc;
            if (refIncludes.Count > 0) tsfe.ReferenceOnlyIncludes = refIncludes;
            if (perFileDefines is not null) tsfe.PerFileDefines = perFileDefines; // per-TU #ifdef config from the build log
            if (exactPre is not null) tsfe.ExactDeadLines = exactPre.DeadLines;
            // P1: each logged file's own -I search path (exact), and the union of all of them for headers and
            // unlogged files. Directories outside the carve root are left out (nothing there is a graph file).
            if (buildCmds.Count > 0)
            {
                var incByFile = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var incUnion = new List<string>();
                // Sets beside the ordered lists, and each (directory, -I) resolved once: thousands of commands repeat one
                // -I list, and Contains on the union list was a scan per include (review CPU C3).
                var inUnion = new HashSet<string>(StringComparer.Ordinal);
                var mineSets = new Dictionary<List<string>, HashSet<string>>(ReferenceEqualityComparer.Instance);
                var resolved = new Dictionary<(string, string), string?>();
                var rootFullI = Path.GetFullPath(dir);
                foreach (var cc in buildCmds)
                {
                    if (CmdRel(cc) is not { } rel) continue;
                    string baseDir;
                    try { baseDir = Path.IsPathFullyQualified(cc.Directory) ? cc.Directory : Path.GetFullPath(Path.Combine(dir, cc.Directory)); }
                    catch { continue; }
                    if (!incByFile.TryGetValue(rel, out var mine)) { incByFile[rel] = mine = new List<string>(); mineSets[mine] = new(StringComparer.Ordinal); }
                    var mineSet = mineSets[mine];
                    foreach (var inc in cc.Includes)
                    {
                        if (!resolved.TryGetValue((baseDir, inc), out var relDir))
                        {
                            try
                            {
                                relDir = Path.GetRelativePath(rootFullI, Path.GetFullPath(Path.Combine(baseDir, inc))).Replace('\\', '/');
                                if (relDir == ".") relDir = "";
                                if (relDir.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relDir)) relDir = null;
                            }
                            catch { relDir = null; }
                            resolved[(baseDir, inc)] = relDir;
                        }
                        if (relDir is null) continue;
                        if (mineSet.Add(relDir)) mine.Add(relDir);
                        if (inUnion.Add(relDir)) incUnion.Add(relDir);
                    }
                }
                // A file compiled by several commands with different -I lists gets the union, not "exact".
                var multi = buildCmds.Select(CmdRel).Where(r => r is not null).GroupBy(r => r!, StringComparer.OrdinalIgnoreCase)
                                     .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                tsfe.IncludeSearch = f => incByFile.TryGetValue(f, out var own) && !multi.Contains(f) && !includedCFiles.Contains(f)
                    ? (own, true)
                    : (incUnion, false);
            }
        }
        Mark("input+refscan"); // reference includes, unity-build .c detection, build scripts

        // Sign of life for a large tree so a multi-minute analyze isn't a silent black box (and you can see
        // how far it got if it's interrupted). CODECARVER_TIMING=1 adds a per-phase + slow-file breakdown.
        // Byte total from file SIZES (not held text) — the parsed files are those not skipped/oversized.
        var scanBytes = parseRels.Where(r => !skipParse.Contains(r) && !notBuilt.Contains(r)).Sum(r => sizeByRel.TryGetValue(r, out var s) ? s : 0L);
        var scanFiles = parseRels.Count(r => !skipParse.Contains(r) && !notBuilt.Contains(r));
        if (scanFiles > 500 || scanBytes > 50_000_000)
            err.WriteLine($"  scanning: {scanFiles:N0} files (~{scanBytes / 1_000_000.0:N0} MB)"
                                    + (bigFiles.Count > 0 ? $" + {bigFiles.Count} big-file(s) kept whole" : "")
                                    + (denseFiles.Count > 0 ? $" + {denseFiles.Count} dense-header(s) kept whole" : "") + " -- analyzing...");

        // Live parse progress for a large tree, with an ETA measured on this run (see ParseEta: rolling window,
        // bytes and files blended, no number until it has warmed up). Printed to stderr ~every 3 s so it never
        // pollutes --dump-spans / manifest stdout.
        if (fe is TreeSitterFrontEnd tsp && (scanFiles > 500 || scanBytes > 50_000_000))
        {
            var psw = System.Diagnostics.Stopwatch.StartNew();
            var eta = new ParseEta();
            var lastPrint = 0.0;
            tsp.OnParseProgress = (filesDone, filesTotal, bytesDone, bytesTotal) =>
            {
                var el = psw.Elapsed.TotalSeconds;
                var last = filesDone >= filesTotal;
                if (bytesDone <= 0 || el <= 0.001) return;
                if (!last && el - lastPrint < 3.0) return;     // throttle; always emit the final 100% line
                lastPrint = el;
                var (rate, etaSec) = eta.Update(el, filesDone, filesTotal, bytesDone, bytesTotal);
                err.WriteLine($"  parsing : {100.0 * bytesDone / bytesTotal,3:N0}% "
                    + $"({filesDone:N0}/{filesTotal:N0} files, {rate / 1_000_000.0:N1} MB/s) -- ETA "
                    + (etaSec < 0 ? "estimating..." : FormatEta(etaSec)));
            };
        }
        var outsideNames = new HashSet<string>(StringComparer.Ordinal);   // identifiers in headers read outside the root
        // Review M1: their #define lines that may make a keep or register macro (function-like, or not a plain value).
        var outsideDefines = new System.Text.StringBuilder();
        // Every #define they hold, for the header carve: a paste macro, or what a paste's argument expands to.
        var outsideDefineTexts = new HashSet<string>(StringComparer.Ordinal);
        var outsideDefineRe = new System.Text.RegularExpressions.Regex(@"^[ \t]*#[ \t]*define[ \t]+[A-Za-z_]\w*(?<fn>\()?(?:\\r?\n|[^\r\n])*",
            System.Text.RegularExpressions.RegexOptions.Multiline);
        void OutsideDefines(string text)
        {
            if (!text.Contains("define", StringComparison.Ordinal)) return;
            foreach (System.Text.RegularExpressions.Match m in outsideDefineRe.Matches(text))
            {
                outsideDefineTexts.Add(m.Value);
                if (m.Groups["fn"].Success || !m.ValueSpan.ContainsAny("0123456789") || m.ValueSpan.Contains("__attribute__", StringComparison.Ordinal)
                    || m.ValueSpan.Contains("__declspec", StringComparison.Ordinal) || m.ValueSpan.Contains("[[", StringComparison.Ordinal)
                    || m.ValueSpan.Contains("ragma", StringComparison.Ordinal))
                    outsideDefines.Append(m.ValueSpan).Append('\n');
            }
        }
        // What ExternalIncluders reads of each outside header the macro scan already read: not read a second time.
        var outsideIncludeLines = new Dictionary<string, List<string>>(CodeCarver.Core.Util.PathComparer.Default);
        if (defines is not null && closedWorld && closureLang)
        {
            // pre-parse is often the longest phase on a product tree: say which part.
            var ppSw = System.Diagnostics.Stopwatch.StartNew();
            void PreParsePart(string part) { summary[$"time.pre-parse.{part}.ms"] = ppSw.ElapsedMilliseconds; ppSw.Restart(); Progress($"pre-parse {part}"); }
            // PP1 (patterns above): every macro name #defined/#undef'd anywhere in the tree. Parsed files were scanned as
            // the include scan read them; the big/dense headers the parser skips are streamed, keeping only names some
            // #if actually tests.
            var condIdents = new HashSet<string>(StringComparer.Ordinal);
            void ScanText(string text, string? rel = null) => ScanMacroNames(text, ambientMacros, condIdents, rel);
            var quoted = new List<(string FromDir, string Raw)>();
            var computedIncludes = 0;
            void Includes(string fromDir, string text)
            {
                var (q, computed) = QuotedIncludes(text);
                foreach (var raw in q) quoted.Add((fromDir, raw));
                computedIncludes += computed;
            }
            CodeCarver.Core.Util.Activity.Begin("tree files scanned for macros", parseRels.Count);
            foreach (var rel in parseRels)
            {
                CodeCarver.Core.Util.Activity.Tick();
                var fromDir = Path.GetDirectoryName(fullByRel[rel]) ?? dir;
                if (!seeded.TryGetValue(rel, out var facts))
                {
                    var text = ReadRel(rel);
                    ScanText(text, rel);
                    Includes(fromDir, text);
                    continue;
                }
                foreach (var raw in facts.Quoted) quoted.Add((fromDir, raw));
                computedIncludes += facts.Computed;
            }
            ambientMacros.UnionWith(seedDefined);
            condIdents.UnionWith(seedCond);
            foreach (var (refRel, text) in refIncludes) ScanText(text, refRel);
            PreParsePart("treeMacros");

            // Headers the build reads that the walk didn't: outside the root (an SDK, generated config) or in an
            // excluded directory. A trace of every build says exactly which; otherwise every header under the build
            // log's include dirs is read, and quoted #includes that leave the tree are followed. Only names some #if
            // tests are kept. Anything that can't be seen makes the names nothing visible defines unknown.
            var scannedFull = new HashSet<string>(fullByRel.Values.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
            var headerExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { ".h", ".hh", ".hpp", ".hxx", ".h++", ".inc", ".def", ".inl", ".ipp", ".tcc", ".tpp", ".c", ".cc", ".cpp", ".cxx", "" };
            var outsideScanned = 0;
            var notHere = 0;                      // headers the trace says the build opened that aren't on this machine
            var unseen = new List<string>();      // why some header can't be read: shown on the config line
            // Whether to read it: once, a header, and on this machine.
            bool Wanted(string full)
            {
                if (!scannedFull.Add(full) || !headerExt.Contains(Path.GetExtension(full))) return false;
                // tools/capture records successful opens only, so a missing one is a path from another machine
                // (a WSL or CI path with no pathMap): its macros can't be seen.
                if (!fileLookup.Exists(full)) { if (Path.GetExtension(full).Length > 0) notHere++; return false; }
                return true;
            }
            // Its text, or null when it can't be read; extensionless paths are mostly programs, not headers.
            static (string? Text, bool Unreadable) ReadOutside(string full)
            {
                try
                {
                    if (Path.GetExtension(full).Length == 0 && new FileInfo(full).Length > 4_000_000) return (null, false);  // not a header
                    return (CodeCarver.Core.Util.IoMeter.ReadAllText(full), false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, true); }
            }
            void ScanFile(string full)
            {
                if (Wanted(full)) ScanRead(full, ReadOutside(full));
            }
            void ScanRead(string full, (string? Text, bool Unreadable) read)
            {
                if (read.Unreadable) { unseen.Add("an unreadable header"); return; }
                if (read.Text is not { } text) return;
                {
                    outsideScanned++;
                    outsideIncludeLines[full] = ExternalIncluders.RelevantLines(text);
                    // What it names may be a macro a carved big header defines (an SDK header testing a config
                    // macro): header carving must keep those.
                    foreach (var m in Identifier.EnumerateMatches(text)) outsideNames.Add(text.Substring(m.Index, m.Length));
                    OutsideDefines(text);
                    foreach (System.Text.RegularExpressions.Match m in defRe.Matches(text))
                        if (condIdents.Contains(m.Groups[1].Value))
                        {
                            ambientMacros.Add(m.Groups[1].Value);
                            if (m.ValueSpan.Contains("undef", StringComparison.Ordinal)) undefinedSomewhere.Add(m.Groups[1].Value);
                        }
                    Includes(Path.GetDirectoryName(full) ?? dir, text);
                }
            }
            var incDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cc in buildCmds)
            {
                var bd = Path.IsPathFullyQualified(cc.Directory) ? cc.Directory : Path.Combine(dir, cc.Directory);
                foreach (var inc in cc.Includes)
                    try { incDirs.Add(Path.GetFullPath(Path.IsPathFullyQualified(inc) ? inc : Path.Combine(bd, inc))); }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
            }
            var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            CodeCarver.Core.Util.Activity.Begin("outside headers read");
            if (buildOpenedOutside is not null)
            {
                foreach (var (f, read) in CodeCarver.Core.Util.ReadAhead.Map(buildOpenedOutside.Concat(buildOpenedUnwalked).Where(Wanted).ToList(), ReadOutside)) ScanRead(f, read);
                if (notHere > 0) unseen.Add($"{notHere} header(s) the build trace opened aren't on this machine (system headers of another OS, or paths that need pathMap)");
            }
            else
            {
                var missingDirs = 0;
                foreach (var d in incDirs)
                {
                    if (!Directory.Exists(d)) { missingDirs++; continue; }
                    // A dir that contains the root (-I.. ) would mean the whole disk: its top level only.
                    var holdsRoot = rootFull.StartsWith(CodeCarver.Core.Util.PathComparer.DirectoryPrefix(d, Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
                    var opt = new EnumerationOptions { RecurseSubdirectories = !holdsRoot, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };
                    var inDir = Directory.EnumerateFiles(d, "*", opt).Where(f => Path.GetExtension(f).Length > 0).Select(Path.GetFullPath).Where(Wanted).ToList();
                    foreach (var (f, read) in CodeCarver.Core.Util.ReadAhead.Map(inDir, ReadOutside)) ScanRead(f, read);
                }
                if (missingDirs > 0) unseen.Add($"{missingDirs} include dir(s) from the build log don't exist here");
            }
            PreParsePart("outsideHeaders");
            // Quoted includes: follow the ones that leave the tree; one that resolves nowhere hides its macros. With a
            // trace of every build there is nothing to follow: the trace names every header the builds opened outside
            // the tree, and those were read above. Following them anyway looked up one directory after another across
            // every -I dir, a round trip each on a network drive: a whole-tree run waited on it for over 13 minutes.
            var basenames = new HashSet<string>(fullByRel.Keys.Select(r => Path.GetFileName(r)), StringComparer.OrdinalIgnoreCase);
            var unresolved = 0;
            // Each (dir, name) once, and each name's -I search once: thousands of files x hundreds of -I dirs.
            var seenQuoted = new HashSet<(string, string)>();
            var viaIncDirs = new Dictionary<string, string?>(StringComparer.Ordinal);
            CodeCarver.Core.Util.Activity.Begin("#include lookups");
            for (var qi = 0; buildOpenedOutside is null && qi < quoted.Count; qi++)
            {
                CodeCarver.Core.Util.Activity.Tick();
                var (fromDir, raw) = quoted[qi];
                if (!seenQuoted.Add((fromDir, raw))) continue;
                var hit = fileLookup.Probe(fromDir, raw);
                if (hit is null && !viaIncDirs.TryGetValue(raw, out hit))
                    viaIncDirs[raw] = hit = incDirs.Select(d => fileLookup.Probe(d, raw)).FirstOrDefault(p => p is not null);
                if (hit is not null) { ScanFile(hit); continue; }
                if (!basenames.Contains(Path.GetFileName(raw))) unresolved++;
            }
            PreParsePart("quotedIncludes");
            if (buildOpenedOutside is null)
            {
                if (unresolved > 0) unseen.Add($"{unresolved} #include \"...\"(s) resolve to no file here");
                if (computedIncludes > 0) unseen.Add($"{computedIncludes} computed #include(s)");
            }
            if (outsideScanned > 0)
                err.WriteLine($"  config  : read {outsideScanned:N0} header(s) outside the carve root or excluded for macros #if tests");
            summary["world.headersOutsideRootScanned"] = outsideScanned;
            if (unseen.Count > 0)
            {
                // What can't be seen may define any name that nothing visible defines: those stay unknown.
                var dashD = new HashSet<string>(buildCmds.SelectMany(c => c.Defines).Select(SpecName).Concat(manualDefines.Select(SpecName)), StringComparer.Ordinal);
                var invisible = condIdents.Where(n => !ambientMacros.Contains(n) && !dashD.Contains(n)).ToList();
                ambientMacros.UnionWith(invisible);
                if (invisible.Count > 0)
                    err.WriteLine($"  config  : {invisible.Count:N0} #if name(s) defined nowhere visible stay unknown ({string.Join("; ", unseen.Distinct())}). "
                    + "A build trace makes this exact; so does mapping the include dir(s) with [advanced] pathMap.");
                summary["world.invisibleMacroNames"] = invisible.Count;
            }
            // Review W1: an angled #include that neither the tree nor an -I dir has is a system header nothing here read
            // (no trace names it). Unless it is a standard header whose macros are all listed, it may define any name:
            // the names its translation units test that nothing visible defines stay unknown. Every file of such a
            // unit: the includers of the file that names it, up to the TU, and everything those include.
            if (buildOpenedOutside is null && includeFacts.Count > 0)
            {
                var hiddenByName = new Dictionary<string, bool>(StringComparer.Ordinal);
                bool Hidden(string raw)
                {
                    if (!hiddenByName.TryGetValue(raw, out var h))
                        hiddenByName[raw] = h = !CodeCarver.Core.Preprocess.MacroTable.IsListedStandardHeader(raw)
                            && !basenames.Contains(Path.GetFileName(raw))
                            && !incDirs.Any(d => { try { return scannedFull.Contains(Path.GetFullPath(Path.Combine(d, raw))); } catch { return false; } });
                    return h;
                }
                var includers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);   // basename -> rels
                var reach = new Queue<string>();
                var unit = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (rel, facts) in includeFacts)
                {
                    foreach (var inc in facts.Quoted.Concat(facts.Angled.Select(a => Path.GetFileName(a))))
                    {
                        if (!includers.TryGetValue(inc, out var il)) includers[inc] = il = new List<string>();
                        il.Add(rel);
                    }
                    if (facts.Angled.Any(Hidden) && unit.Add(rel)) reach.Enqueue(rel);
                }
                var systemFiles = unit.Count;
                while (reach.Count > 0)   // up: whoever includes it
                    if (includers.TryGetValue(Path.GetFileName(reach.Dequeue()), out var il))
                        foreach (var r in il) if (unit.Add(r)) reach.Enqueue(r);
                unit = IncludeClosure(unit);   // down: what those include
                var dashD = new HashSet<string>(buildCmds.SelectMany(c => c.Defines).Select(SpecName).Concat(manualDefines.Select(SpecName)), StringComparer.Ordinal);
                var mayBeSystem = unit.SelectMany(r => includeFacts[r].Tested).Where(n => !ambientMacros.Contains(n) && !dashD.Contains(n))
                                      .Distinct(StringComparer.Ordinal).ToList();
                ambientMacros.UnionWith(mayBeSystem);
                if (mayBeSystem.Count > 0)
                    err.WriteLine($"  config  : {mayBeSystem.Count:N0} #if name(s) tested by {unit.Count:N0} file(s) that reach a system header not read here "
                        + $"({systemFiles:N0} file(s) include one) stay unknown. A build trace makes this exact.");
                summary["world.systemHeaderMacroNames"] = mayBeSystem.Count;
            }
            if (openTU is not null)
            {
                openHeaders = IncludeClosure(includeFacts.Keys.Where(r => openTU(r) && !includedCFiles.Contains(r)));
                openHeaders.RemoveWhere(r => openTU(r));
                summary["world.headersOfUnloggedFiles"] = openHeaders.Count;
            }
            // The big and dense headers the parser skips: the names they #define that some #if tests, or null when one
            // can't be read (then every tested name might come from it). A big one is read in pieces at once.
            var definedScan = new CodeCarver.Core.Preprocess.DefinedNameScan(condIdents);
            long SizeOf(string rel) => sizeByRel.TryGetValue(rel, out var size) ? size : 0;
            // The biggest first: the step lasts at least as long as its biggest file, so that one starts at once.
            var unparsedToRead = skipParse.Where(r => !skipParseNotOpened.Contains(r))
                .OrderByDescending(SizeOf).ThenBy(r => r, StringComparer.Ordinal).ToList();
            if (skipParseNotOpened.Count > 0)
                err.WriteLine($"  config  : {skipParseNotOpened.Count:N0} of {skipParse.Count:N0} unparsed header(s) were not opened by the traced build(s) -> not read for macro names");
            summary["world.unparsedHeadersNotOpenedSkipped"] = skipParseNotOpened.Count;
            CodeCarver.Core.Util.Activity.Begin("unparsed headers read", unparsedToRead.Count);
            // In any order (the names go into a set): in file order, one header of hundreds of MB held up every read
            // behind it, and only a few stayed in flight on the share.
            // Handed out one at a time in that order (a list is otherwise split into ranges up front).
            CodeCarver.Core.Util.ReadAhead.EnsureThreads();
            long slowestMs = 0, slowestBytes = 0, unreadable = 0, fromCache = 0, fromCacheBytes = 0;
            // What the last run read from these headers, for the ones unchanged since (size and last-write time): a
            // rerun over the same tree reads none of them again. Only with [advanced] cacheEnabled, in the cacheDirectory
            // folder of this tree (the one a mirror copies: a run over the copy and one over the tree share it), so a new
            // output directory doesn't quietly start with none and two trees never answer for each other.
            string? cachePath = null;
            if (cv.CacheDirectory is { } cdir && unparsedToRead.Count > 0)
            {
                var tree = cv.MirrorOf ?? dir;
                var treeCache = CodeCarver.Core.Preprocess.DefinedNameCache.TreeDirectory(cdir, tree);
                cachePath = Path.Combine(treeCache, "unparsed-headers.bin");
                try { Directory.CreateDirectory(treeCache); File.WriteAllText(Path.Combine(treeCache, "tree.txt"), Path.GetFullPath(tree) + Environment.NewLine); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                err.WriteLine($"  config  : header cache for this tree: {treeCache}");
            }
            var cache = cachePath is not null ? new CodeCarver.Core.Preprocess.DefinedNameCache(cachePath, condIdents) : null;
            if (cv.CacheDirectory is null && unparsedToRead.Count > 0)
                err.WriteLine($"  config  : no header cache ([advanced] cacheEnabled) -> the {unparsedToRead.Count:N0} unparsed header(s) ({unparsedToRead.Sum(SizeOf) / (1024 * 1024):N0} MB) are read again on every run");
            Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(unparsedToRead, System.Collections.Concurrent.EnumerablePartitionerOptions.NoBuffering),
                new ParallelOptions { MaxDegreeOfParallelism = CodeCarver.Core.Util.ReadAhead.Window }, rel =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                long size = -1, ticks = -1;
                if (cache is not null)
                    try { var fi = new FileInfo(fullByRel[rel]); size = fi.Length; ticks = fi.LastWriteTimeUtc.Ticks; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { size = -1; }
                var names = size >= 0 ? cache!.TryGet(rel, size, ticks) : null;
                var cached = names is not null;
                if (!cached)
                {
                    names = definedScan.Read(fullByRel[rel]);
                    if (names is not null && size >= 0) cache!.Put(rel, size, ticks, names);
                }
                var ms = sw.ElapsedMilliseconds;
                lock (ambientMacros)
                {
                    if (cached) { fromCache++; fromCacheBytes += SizeOf(rel); }
                    ambientMacros.UnionWith(names ?? (IEnumerable<string>)condIdents);
                    if (names is null) unreadable++;
                    if (ms > slowestMs) { slowestMs = ms; slowestBytes = SizeOf(rel); }
                }
                CodeCarver.Core.Util.Activity.Tick(SizeOf(rel));
            });
            summary["world.unparsedHeadersRead"] = unparsedToRead.Count;
            summary["world.unparsedHeadersReadBytes"] = unparsedToRead.Sum(SizeOf);
            summary["world.unparsedHeadersUnreadable"] = unreadable;
            summary["world.unparsedHeadersSlowestMs"] = slowestMs;
            summary["world.unparsedHeadersSlowestBytes"] = slowestBytes;
            summary["world.unparsedHeadersFromCache"] = fromCache;
            summary["world.unparsedHeadersFromCacheBytes"] = fromCacheBytes;
            if (fromCache > 0)
                err.WriteLine($"  config  : {fromCache:N0} of {unparsedToRead.Count:N0} unparsed header(s) unchanged since the last run -> names reused, not read ({fromCacheBytes / (1024 * 1024):N0} MB)");
            if (cache is not null && !cache.Save(cachePath!))
                err.WriteLine($"  warn    : could not write the unparsed-header cache '{cachePath}' (the next run reads them all again)");
            PreParsePart("unparsedHeaders");
            err.WriteLine($"  config  : {ambientMacros.Count:N0} macro name(s) #defined in the tree stay unknown unless the build defines them");
            summary["world.ambientMacros"] = ambientMacros.Count;
        }
        // Everything before the parse (file walk, build logs, traces, macro scans) is its own phase.
        Mark("pre-parse");
        if (fe is TreeSitterFrontEnd tsKeep)
        {
            // Review M1: -D specs as #define lines ("F(a)=body" -> "#define F(a) body"), then the outside headers'.
            foreach (var spec in buildCmds.SelectMany(c => c.Defines).Concat(manualDefines).Distinct(StringComparer.Ordinal))
                if (spec.IndexOf('=') is var eq and > 0)
                    outsideDefines.Append("#define ").Append(spec.AsSpan(0, eq)).Append(' ').Append(spec.AsSpan(eq + 1)).Append('\n');
            if (outsideDefines.Length > 0) tsKeep.ExternalMacroText = outsideDefines.ToString();
            outsideDefines.Clear();
        }
        var graph = fe.BuildGraph(parseRels, ReadRel, defines, closedWorld);
        // The reference-only includes' texts were for the graph, and nothing reads them after it, but the front-end held
        // them for the run: on bigtree they were 130 MB of the 161 MB live after build-graph.
        if (fe is TreeSitterFrontEnd tsRef) tsRef.ReferenceOnlyIncludes = Array.Empty<(string, string)>();
        refIncludes.Clear();
        refIncludes.TrimExcess();
        if (fe is TreeSitterFrontEnd tsTiming)
            foreach (var (k, v) in tsTiming.Timing)
                summary[k.StartsWith("files.", StringComparison.Ordinal) ? "parse." + k : $"time.build-graph.{k}.ms"] = v;
        // Files kept whole without extraction: the parser never saw them (big / macro-dense) or gave up on them.
        // verify uses this to say when a failure comes from such a file (cause useInUnparsedFile).
        var unparsedFiles = new HashSet<string>(skipParse, CodeCarver.Core.Util.PathComparer.Default);
        if (fe is TreeSitterFrontEnd tsUnparsed) unparsedFiles.UnionWith(tsUnparsed.UnparsedFiles);
        if (fe is TreeSitterFrontEnd tsComputed)
        {
            var unresolved = tsComputed.UnresolvedComputedIncludes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            summary["includes.computedUnresolved"] = unresolved.Count;
            summary["includes.computedUnresolved.definedNowhere"] = tsComputed.UnresolvedComputedIncludesDefinedNowhere.Distinct(StringComparer.Ordinal).Count();
            if (unresolved.Count > 0)
                err.WriteLine($"  include : WARNING - {unresolved.Count:N0} file(s) have a computed #include that names no header with the macros the carve "
                    + $"sees (from a forced include, the toolchain, or a flag the log doesn't show), e.g. {string.Join(", ", unresolved.Take(3))}. Each is taken to "
                    + (buildOpenedRels is null ? "include every file (add a build trace to narrow it to what the build opened)." : "include every file the traced build opened."));
        }
        foreach (var (k, v) in graph.Census()) summary[$"census.graph.{k}"] = v;
        // Nothing adds edges after this, so the de-duplication sets and the lists' spare room go before the step's live
        // memory is taken (census.graph.trimmed.* is the census after).
        graph.TrimForReads();
        if (fe is TreeSitterFrontEnd tsDone) tsDone.ReleaseParseState();   // the parse-only tables (review R1)
        foreach (var (k, v) in graph.Census()) if (k.EndsWith("EstMb", StringComparison.Ordinal) || k == "edgeRoom") summary[$"census.graph.trimmed.{k}"] = v;
        Mark("build-graph");
        // Where the roots step goes: time.roots.<part>.ms, roots.cpu.<part>.ms, roots.io.<part>.<kind>.*.
        var rootsSw = System.Diagnostics.Stopwatch.StartNew();
        var rootsIo = CodeCarver.Core.Util.IoMeter.Now();
        var rootsCpu = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime;
        void RootsPart(string part)
        {
            summary[$"time.roots.{part}.ms"] = rootsSw.ElapsedMilliseconds;
            summary[$"mem.roots.{part}.liveMb"] = LiveMb($"roots.{part}");   // which part of the roots keeps memory
            rootsSw.Restart();
            CpuAndIo("roots.", part, ref rootsIo, ref rootsCpu);
            Progress($"roots {part}");
        }
        if (readErrors > 12) err.WriteLine($"  warn    : (+{readErrors - 12} more unreadable files kept whole)");

        // Non-fatal diagnostics (kept-whole fragments, unresolved/ambiguous .cmm DO). Surfacing these avoids
        // the "silent 100% smaller" trap. Capped so a tree with hundreds of dynamic DOs doesn't flood output.
        if (fe.Warnings.Count > 0)
        {
            foreach (var w in fe.Warnings) CappedWarn("front-end", w);
            FlushCappedWarn("front-end");
        }
        foreach (var w in fe.Warnings) diag.Warn(w); // full set (uncapped) into the diagnostic package

        var explicitRoots = new ExplicitRootProvider(symbols: roots).Discover(graph).ToList();
        // Per-root resolution. A firmware root set is a long hand-maintained list of ISRs/exported API
        // ("the whole game", WORKREPO.md §0); a SINGLE typo among valid names would otherwise carve that
        // symbol away silently and look like a clean success plus a bigger size win. So report every
        // requested name that resolved to nothing, and fail the run (with near-miss names to fix the typo).
        var resolvedNames = new HashSet<string>(
            explicitRoots.Where(r => r.Kind == RootKind.ExplicitSymbol && r.Note is not null).Select(r => r.Note!),
            StringComparer.Ordinal);
        var unresolvedRoots = roots.Where(r => !resolvedNames.Contains(r)).ToList();
        // Assembly files that define an entry point (Reset_Handler in a startup .S, the linker script's ENTRY): the
        // assembly scan below always reads them, whatever the build log names or their size, so what they call is rooted.
        var asmEntryFiles = new List<string>();
        if (unresolvedRoots.Count > 0)
        {
            var near = NearMisses(graph, unresolvedRoots);
            // Why a name isn't a node: look for its definition in the text itself (only on this failure path). One read of
            // the tree answers every name: a run with 85 such names once re-read the whole tree 85 times on the drive.
            var why = new Dictionary<string, string>(StringComparer.Ordinal);
            var unresolvedSet = new HashSet<string>(unresolvedRoots, StringComparer.Ordinal);
            var anyName = new System.Text.RegularExpressions.Regex(@"\b(?:" + string.Join("|", unresolvedRoots.Select(System.Text.RegularExpressions.Regex.Escape)) + @")\b",
                System.Text.RegularExpressions.RegexOptions.Compiled);   // it tests every file of the tree
            long checkFiles = 0, checkHits = 0, checkHitChars = 0, checkDeadMaps = 0;
            void FindDefs(List<string> rels, Func<string, string> read, bool checkDead)
            {
                (string Text, bool Hit) Load(string rel)
                {
                    try { var t = read(rel); return anyName.IsMatch(t) ? (t, true) : ("", false); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ("", false); }
                }
                foreach (var (rel, got) in CodeCarver.Core.Util.ReadAhead.Map(rels, Load))
                {
                    checkFiles++;
                    if (!got.Hit) continue;
                    checkHits++;
                    checkHitChars += got.Text.Length;
                    bool[]? dl = null;
                    var deadDone = false;
                    foreach (var def in EmittedLinkCheck.Scan(got.Text, EmittedLinkCheck.IsHeader(rel)).Definitions)
                    {
                        if (def.Name is null || why.ContainsKey(def.Name) || !unresolvedSet.Contains(def.Name)) continue;
                        if (checkDead && !deadDone)
                        {
                            deadDone = true;
                            checkDeadMaps++;
                            dl = exactPre?.DeadLines(rel, got.Text) ?? ((perFileDefines?.Invoke(rel) ?? defines) is { } t
                                ? PreprocessorScanner.DeadLineMap(got.Text, t, closedWorld) : null);
                        }
                        why[def.Name] = !checkDead
                            ? $"it is defined only in {rel}, a file the traced build never compiled — it isn't part of this build (another target or component?)"
                            : dl is not null && def.Line < dl.Length && dl[def.Line]
                                ? $"it is defined at {rel}:{def.Line} inside an #if branch this build's configuration turns off — it isn't compiled in this build"
                                : $"it is defined at {rel}:{def.Line} but the parser didn't recognise the definition (see --why {def.Name})";
                    }
                    if (why.Count == unresolvedRoots.Count) return;
                }
            }
            FindDefs(parseRels.Where(Readable).ToList(), r => CodeCarver.Core.Util.IoMeter.ReadAllText(fullByRel[r]), true);
            if (why.Count < unresolvedRoots.Count && notBuilt.Count > 0)
                FindDefs(parseRels.Where(notBuilt.Contains).ToList(), r => CodeCarver.Core.Util.IoMeter.ReadAllText(fullByRel[r]), false);
            var reasonCounts = new int[4];   // off #if branch, not recognised, only in unbuilt files, nowhere
            foreach (var u in unresolvedRoots)
                reasonCounts[!why.TryGetValue(u, out var w) ? 3 : w.Contains("turns off") ? 0 : w.Contains("didn't recognise") ? 1 : 2]++;
            // A name the source only declares or calls, defined nowhere in it, may be defined in a prebuilt binary the
            // tree carries: like a name only a binary holds (before the graph), it has no source to carve. Noted, not failed.
            var nowhere = unresolvedRoots.Where(u => !why.ContainsKey(u)).ToList();
            summary["roots.check.unresolved"] = unresolvedRoots.Count;
            summary["roots.check.definedNowhereInText"] = nowhere.Count;
            summary["roots.check.filesRead"] = checkFiles;
            summary["roots.check.filesNamingOne"] = checkHits;
            summary["roots.check.filesNamingOneMb"] = checkHitChars >> 20;
            summary["roots.check.deadLineMaps"] = checkDeadMaps;
            RootsPart("checkText");
            var inBinaries = new HashSet<string>(StringComparer.Ordinal);
            if (nowhere.Count > 0 && closureLang)
            {
                var bcheck = new CodeCarver.Core.Preprocess.RootNameCheck(nowhere.ToArray());
                var holding = new System.Collections.Concurrent.ConcurrentBag<string>();
                Parallel.ForEach(TreeBinaries(), new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, (f, state) =>
                {
                    if (!bcheck.AnyPending) { state.Stop(); return; }
                    if (bcheck.AddBinary(f)) holding.Add(f);
                });
                var stillMissing = new HashSet<string>(bcheck.Missing(), StringComparer.Ordinal);
                inBinaries.UnionWith(nowhere.Where(n => !stillMissing.Contains(n)));
                if (inBinaries.Count > 0)
                {
                    roots = roots.Where(r => !inBinaries.Contains(r)).ToArray();
                    unresolvedRoots = unresolvedRoots.Where(r => !inBinaries.Contains(r)).ToList();
                    reasonCounts[3] -= inBinaries.Count;
                    err.WriteLine($"  roots   : {inBinaries.Count:N0} entry point(s) the source only declares or calls are defined in {holding.Count:N0} prebuilt "
                        + "binary file(s) (no source the build compiles) -> not carved; the binaries are kept as they are");
                }
                summary["roots.entryPointsCalledButDefinedInBinaries"] = inBinaries.Count;
            }
            // An entry point the tree defines only in assembly has no C body for the graph: the code it calls is what
            // the carve keeps, and the assembly scan roots that. Taken from a label (`Reset_Handler:`) in any tree
            // assembly file, read whatever its size.
            var inAsm = new HashSet<string>(StringComparer.Ordinal);
            if (unresolvedRoots.Count > 0 && closureLang)
            {
                var pending = unresolvedRoots.ToHashSet(StringComparer.Ordinal);
                foreach (var f in treeFiles.Where(p => EmittedLinkCheck.IsAssembly(p) && !Excluded(p)))
                {
                    var hit = false;
                    foreach (var text in SafeLength(f) <= maxParseBytes ? new[] { SafeRead(f) } : BigTextChunks(f))
                        foreach (var n in pending)
                            if (AsmLabel(n).IsMatch(text)) { inAsm.Add(n); hit = true; }
                    if (hit) { asmEntryFiles.Add(f); pending.ExceptWith(inAsm); }
                    if (pending.Count == 0) break;
                }
                if (inAsm.Count > 0)
                {
                    roots = roots.Where(r => !inAsm.Contains(r)).ToArray();
                    unresolvedRoots = unresolvedRoots.Where(r => !inAsm.Contains(r)).ToList();
                    reasonCounts[3] -= inAsm.Count;
                    err.WriteLine($"  roots   : {inAsm.Count:N0} entry point(s) are defined in {asmEntryFiles.Count:N0} assembly file(s) -> "
                        + "what they reference is rooted from that assembly");
                }
            }
            summary["roots.entryPointsDefinedInAssembly"] = inAsm.Count;
            foreach (var u in unresolvedRoots)
                err.WriteLine($"  warn    : requested root '{u}' was NOT found as a symbol — nothing rooted for it: "
                              + (why.TryGetValue(u, out var w) ? w : "it is not defined anywhere in the tree or a prebuilt binary (typo? defined by a macro? in an excluded directory?)")
                              + (near.TryGetValue(u, out var cands) && cands.Count > 0 ? $" — did you mean: {string.Join(", ", cands)}?" : ""));
            if (unresolvedRoots.Count > 0)
                err.WriteLine($"  roots   : unresolved by reason: {reasonCounts[0]} in an #if branch turned off, {reasonCounts[1]} not recognised by the parser, "
                    + $"{reasonCounts[2]} only in files the build never compiled, {reasonCounts[3]} defined nowhere");
            RootsPart("checkBinaries");
            // --why still answers (review U8): explaining a symbol is how you debug a missing root.
            if (whySymbol is null && unresolvedRoots.Count > 0)
            {
                err.WriteLine($"{unresolvedRoots.Count} of {roots.Length} entry point(s) unresolved — failing so a typo can't silently carve "
                    + "the symbol away. Fix or remove the name in entryPoints.");
                return 1;
            }
        }
        // Implicit roots (constructor/used/init-array) are ALWAYS added: the runtime/linker keep them
        // regardless of any call, so a from-main closure that dropped them would ship a broken image.
        var implicitRoots = new AttributeRootProvider().Discover(graph).ToList();

        // Guarded read for the root-discovery scans below. Like ReadRel, an unreadable/locked/vanished file must
        // not sink the run: a bare File.ReadAllText inside these LAZY projections would throw mid-Discover (after
        // the graph was already built) on a file locked between the walk and the read — routine on a live tree.
        IEnumerable<string> BigTextChunks(string full)
        {
            IEnumerable<string> lines;
            try { lines = CodeCarver.Core.Util.IoMeter.ReadLines(full); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (readWarned.Add(full)) err.WriteLine($"  warn    : could not read {Path.GetFileName(full)} for root scan ({ex.GetType().Name}) — skipped");
                yield break;
            }
            foreach (var chunk in CodeCarver.Core.Util.TextChunks.WithoutBlockComments(lines)) yield return chunk;
        }
        static System.Text.RegularExpressions.Regex AsmLabel(string name) =>
            new(@"(?m)^[ 	]*" + System.Text.RegularExpressions.Regex.Escape(name) + @"[ 	]*:");
        string SafeRead(string full)
        {
            try { return CodeCarver.Core.Util.IoMeter.ReadAllText(full); }
            catch (Exception ex)
            {
                if (readWarned.Add(full)) err.WriteLine($"  warn    : could not read {Path.GetFileName(full)} for root scan ({ex.GetType().Name}) — skipped");
                return "";
            }
        }

        // A symbol placed in a custom section that the linker script KEEP()s (initcall / registration
        // tables) is collected by the linker, never called — root it so a from-main closure can't drop it.
        // Gated on a linker script actually being present, so non-embedded trees pay nothing.
        var sectionRoots = new List<Root>();
        if (lang is "c" or "cpp")
        {
            var linkerScripts = treeFiles
                .Where(IsLinkerScript)
                .Where(p => !Excluded(p))
                .Select(p => SafeLength(p) <= maxParseBytes ? SafeRead(p) : string.Concat(BigTextChunks(p))).ToList();
            if (linkerScripts.Count > 0)
            {
                // Stream the source text one file at a time — the provider consumes this lazily; a .ToList() here
                // materialised the whole tree's text at once (~1.6 GB UTF-16 on the death corpus) and OOM'd after
                // the graph was already built. Reuse the SAME filter + hardened, cache-hot reader as the graph
                // scan: skip the big/dense headers (skipParse) — ReadRel returns "" for them, they carry no
                // section attributes, and re-reading + regex-scanning them here was a second full-tree pass over
                // exactly the multi-MB files skipParse exists to avoid (the ~20 GB / 70+ min blowup shape).
                // The include scan kept each file's placements from its own read: only a file it didn't read is read here.
                var reread = 0;
                IEnumerable<(string Symbol, string Section)> Placements(string rel)
                {
                    if (seededSections.TryGetValue(rel, out var placed)) return placed;
                    if (seeded.ContainsKey(rel)) return Array.Empty<(string, string)>();
                    reread++;
                    return LinkerSectionRootProvider.SectionPlacements(ReadRel(rel));
                }
                var placements = parseRels.Where(r => !skipParse.Contains(r)).Select(Placements);
                sectionRoots = new LinkerSectionRootProvider(placements, linkerScripts).Discover(graph).ToList();
                summary["roots.sections.filesRead"] = reread;
            }
        }
        RootsPart("sections");

        // A linker takes an archive member only when the image refers to it, and its kept sections and used/constructor
        // code come with it. So for a file the log's link lines take only from an archive, those roots hold once the
        // carve keeps the file (a self-registering driver the image doesn't link stays out). Anything the log doesn't
        // settle keeps them, as without a link line.
        var heldUntilLinked = new Dictionary<string, List<Root>>(StringComparer.Ordinal);
        LinkModel? links = null;
        if (linkSteps.Count > 0)
        {
            links = new LinkModel(buildCmds, linkSteps,
                d => Path.IsPathFullyQualified(d) ? d : Path.Combine(dir, d), CmdRel, dir);
            summary["link.links"] = links.Links;
            summary["link.archivesSearched"] = links.ArchivesSearched;
            summary["link.inputsNotFromLog"] = links.InputsNotFromLog;
            summary["link.coversTheImages"] = links.CoversTheImages ? 1 : 0;
            summary["link.archivesNotFromLog"] = links.ArchivesNotFromLog;
            summary["link.unresolvedLibraries"] = links.UnresolvedLibraries;
            // Each log on its own: an incremental or partial log links objects no compile in it wrote. Several logs
            // summed can't say which one, and a small build is no evidence either way, so this is the per-log check.
            if (perLog.Count > 1)
            {
                // An object or archive member no source in the tree is named for can't be a compile the log skipped: it
                // was shipped built (a vendor library, a prebuilt blob). One a source is named for may be.
                var sourceStems = treeFiles.Where(f => SourceStemExts.Contains(Path.GetExtension(f)))
                    .Select(f => Path.GetFileNameWithoutExtension(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var members = new Dictionary<string, List<string>?>(StringComparer.Ordinal);
                bool MayBeSkippedCompile(string full)
                {
                    if (!Path.GetExtension(full).Equals(".a", StringComparison.OrdinalIgnoreCase) && !Path.GetExtension(full).Equals(".lib", StringComparison.OrdinalIgnoreCase))
                        return sourceStems.Contains(ObjectStem(Path.GetFileName(full)));
                    if (!members.TryGetValue(full, out var names)) members[full] = names = ArchiveMembers.Names(full);
                    return names is null || names.Any(n => sourceStems.Contains(ObjectStem(n)));   // unreadable: may be
                }
                var notWhole = 0; var prebuiltOnly = 0;
                for (var i = 0; i < perLog.Count; i++)
                {
                    var (log, cmds, steps) = perLog[i];
                    var one = new LinkModel(cmds, steps, d => Path.IsPathFullyQualified(d) ? d : Path.Combine(dir, d), CmdRel, dir);
                    summary[$"buildLog.{i + 1}.commands"] = cmds.Count;
                    summary[$"buildLog.{i + 1}.links"] = one.Links;
                    summary[$"buildLog.{i + 1}.inputsNotFromLog"] = one.InputsNotFromLog;
                    summary[$"buildLog.{i + 1}.inputsFromToolchain"] = one.InputsFromToolchain;
                    if (one.InputsNotFromLog <= 0) continue;
                    var suspectFiles = one.InputFilesNotFromLog.Where(MayBeSkippedCompile).ToList();
                    var suspect = suspectFiles.Count + one.UnresolvedLibraries;
                    summary[$"buildLog.{i + 1}.inputsWithSourceInTree"] = suspectFiles.Count;
                    summary[$"buildLog.{i + 1}.unresolvedLibraries"] = one.UnresolvedLibraries;
                    if (suspect > 0)
                    {
                        notWhole++;
                        // Named here (local output only), so the log's owner can see which inputs to look at.
                        var named = suspectFiles.Select(f => Path.GetRelativePath(dir, f))
                            .Concat(one.UnresolvedLibraryNames.Select(n => $"-l{n} (found nowhere)")).ToList();
                        var what = string.Join(" and ", new[]
                        {
                            suspectFiles.Count > 0 ? $"{suspectFiles.Count:N0} object(s) or archive(s) no compile in it wrote, named for a source in the tree" : null,
                            one.UnresolvedLibraries > 0 ? $"{one.UnresolvedLibraries:N0} -l librar(ies) found nowhere, searched in the build's own directories" : null,
                        }.Where(s => s is not null));
                        err.WriteLine($"  build   : WARNING - build log {i + 1} ('{log}'): its links take {what}. "
                            + "Likely an incremental or partial log (or one that links "
                            + "another build's output): capture a clean, full build. They are: "
                            + string.Join(", ", named.Take(10)) + (named.Count > 10 ? $", and {named.Count - 10:N0} more" : "") + ".");
                    }
                    else
                    {
                        prebuiltOnly++;
                        @out.WriteLine($"  build   : build log {i + 1} ('{log}') links {one.InputsNotFromLog:N0} prebuilt object(s) or archive(s) "
                            + "no source in the tree is named for (shipped built), so it reads as whole.");
                    }
                }
                summary["link.logsNotWhole"] = notWhole;
                summary["link.logsLinkingOnlyPrebuilt"] = prebuiltOnly;
            }
            bool Held(Root r) => graph.GetNode(r.Node).FilePath is { } f && links.StatusOf(f) == LinkStatus.ArchiveOnly;
            foreach (var r in implicitRoots.Concat(sectionRoots).Where(Held))
            {
                var f = graph.GetNode(r.Node).FilePath!;
                if (!heldUntilLinked.TryGetValue(f, out var l)) heldUntilLinked[f] = l = new List<Root>();
                l.Add(r);
            }
            if (heldUntilLinked.Count > 0)
            {
                implicitRoots = implicitRoots.Where(r => !Held(r)).ToList();
                sectionRoots = sectionRoots.Where(r => !Held(r)).ToList();
            }
        }
        Func<string, IEnumerable<Root>>? HeldIn() =>
            heldUntilLinked.Count == 0 ? null : f => heldUntilLinked.TryGetValue(f, out var l) ? l : Enumerable.Empty<Root>();

        // C++ constructors run on every instantiation (untraceable), so a needed one must be rooted: the
        // constructor AND whatever it calls in its init-list/body must survive (a real pugixml dangling bug).
        // Review P5: root a class's constructors only once its name appears in text that will be emitted — every
        // header (kept whole when included) up front, then each file the carve keeps, to a fixpoint inside the
        // plan's closure. A fresh gate per plan: what a stage emits decides what it roots.
        var ctorHeaders = new List<string>();
        var ctorGoverned = 0;
        IEnumerable<(NodeId, string)> Companions() =>
            fe is TreeSitterFrontEnd tsc ? tsc.ClassCompanions : Array.Empty<(NodeId, string)>();
        if (lang is "cpp")
        {
            ctorGoverned = new ConstructorGate(graph, Companions()).ConstructorCount;
            if (ctorGoverned > 0)
                ctorHeaders = treeFiles.Where(p => !Excluded(p))
                    .Select(p => Path.GetRelativePath(dir, p).Replace('\\', '/'))
                    .Where(EmittedLinkCheck.IsHeader).OrderBy(r => r, StringComparer.Ordinal).ToList();
        }
        (ConstructorGate? Gate, List<Root> Initial) NewCtorGate()
        {
            if (ctorGoverned == 0) return (null, new List<Root>());
            var gate = new ConstructorGate(graph, Companions());
            var initial = ctorHeaders.SelectMany(r => gate.ReleasedByFile(r, Path.Combine(dir, r), maxParseBytes))
                                     .Select(id => new Root(id, RootKind.Constructor, $"constructor {graph.GetNode(id).Name}")).ToList();
            return (gate, initial);
        }
        Func<string, IEnumerable<NodeId>>? CtorsIn(ConstructorGate? gate) =>
            gate is null ? null : f => gate.ReleasedByFile(f, Path.Combine(dir, f), maxParseBytes);

        // A file whose extraction threw was kept whole (not analysed) — root it so its code is emitted intact
        // rather than silently dropped. Sound over-approximation for the "couldn't parse it" case.
        var forceKeep = fe is TreeSitterFrontEnd tsk ? tsk.ForceKeepFiles : Array.Empty<string>();
        var forceKeepRoots = forceKeep.Count > 0
            ? new ExplicitRootProvider(files: forceKeep).Discover(graph).ToList() : new List<Root>();
        // A source file the carve never looked inside (over maxParseBytes, macro-dense, unreadable): what it defines is
        // unknown, so it is kept whole rather than dropped. Headers come with their includers.
        List<string> blindUnits;
        lock (readWarned)
            blindUnits = skipParse.Concat(readWarned).Where(r => !EmittedLinkCheck.IsHeader(r) && fullByRel.ContainsKey(r))
                                  .Distinct(StringComparer.Ordinal).ToList();
        if (blindUnits.Count > 0)
        {
            forceKeepRoots.AddRange(new ExplicitRootProvider(files: blindUnits).Discover(graph));
            summary["roots.unparsedUnitsKeptWhole"] = blindUnits.Count;
        }

        // Runtime trace (functions a real run executed): root them so the carve is guaranteed to keep what ran,
        // including dynamic-dispatch / function-pointer edges static reachability can't see. Trace names are
        // machine-generated (many external/libc), so they do NOT go through the per-entry-point checks;
        // instead the summary reports how many resolved in-scope.
        RootsPart("constructors");
        var traceRoots = new List<Root>();
        var traceTotal = 0;
        var observedFunctions = new HashSet<string>(StringComparer.Ordinal);   // what ran: never stubbed
        if (traceList.Count > 0)
        {
            // Union the function names across every trace (the files were validated/pruned up front).
            var traceNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tp in traceList)
            {
                if (!File.Exists(tp)) continue; // defensive; missing ones were already handled
                var recs = TraceFile.Parse(CodeCarver.Core.Util.IoMeter.ReadAllText(tp), null, out var bad);
                foreach (var n in TraceFile.FunctionNames(recs)) traceNames.Add(n);
                if (bad > 0) err.WriteLine($"  warn    : {bad} line(s) of function trace '{Path.GetFileName(tp)}' had no readable function name");
            }
            traceTotal = traceNames.Count;
            observedFunctions.UnionWith(traceNames);
            traceRoots = new ExplicitRootProvider(symbols: traceNames).Discover(graph).ToList();
            if (traceTotal == 0)
                err.WriteLine("  warn    : runTraceLogs produced 0 function names (expected one function name per line, optionally `file:line`)");
        }

        // File-access traces: the files the OS actually opened under the repo during a real build/run. The OS
        // reports the CONCRETE path regardless of how it was computed, so this captures the loader/orchestration +
        // data layer (CMM scripts, loaded binaries, data tables) that a function trace can't see and static
        // analysis can't resolve (&var paths). Every candidate path is mapped to a carve-relative file and kept
        // only if it is UNDER the carve root and exists — that selective filter turns a tolerant extraction
        // (ProcMon CSV / strace / plain list) into "repo files genuinely touched", dropping all the process-name /
        // out-of-tree noise. Observed CODE files become file-level roots (keep the file + its closure); the whole
        // observed set is threaded into the emitter (never garbage-prune an observed file) and the report
        // (attribution + flag the kept-but-unobserved infra as drop-candidates).
        RootsPart("runTraces");
        var observedRel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var runObservedRel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);     // opened by a RUN (only these root their file)
        var buildObservedRel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // opened by a BUILD (what it compiled)
        var fileTraceRoots = new List<Root>();
        int externalTu = 0, externalHeaders = 0;   // source files that EXIST outside the carve root (missing dependency?)
        // Compiler/system include trees are never "missing dependencies" (review T4), nor code that uses the module.
        var systemDirs = new List<string> { "/usr/", "/opt/", "/lib/", "/etc/", "/proc/", "/sys/", "/dev/" };
        foreach (var sf in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                                   Environment.SpecialFolder.Windows, Environment.SpecialFolder.CommonApplicationData })
            try { var f = Environment.GetFolderPath(sf); if (f.Length > 0) systemDirs.Add(CodeCarver.Core.Util.PathComparer.DirectoryPrefix(f)); } catch { }
        if (probeCompiler is not null)
            try
            {
                var exe = File.Exists(probeCompiler) ? Path.GetFullPath(probeCompiler)
                    : (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                        .Select(d => { try { return Path.Combine(d, probeCompiler); } catch { return ""; } })
                        .FirstOrDefault(c => File.Exists(c) || File.Exists(c + ".exe"));
                // <toolchain>/bin/gcc -> <toolchain>/
                // (Not a whole drive: a compiler in C:\bin or /bin doesn't make every file there the system.)
                if (!string.IsNullOrEmpty(exe) && Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(exe))) is { } tc
                    && !string.Equals(Path.TrimEndingDirectorySeparator(tc), Path.TrimEndingDirectorySeparator(Path.GetPathRoot(tc) ?? ""), StringComparison.OrdinalIgnoreCase))
                    systemDirs.Add(CodeCarver.Core.Util.PathComparer.DirectoryPrefix(tc));
            }
            catch { /* best effort */ }
        var isSystemPath = SystemPathTest(systemDirs, Path.GetFullPath(dir));
        if (buildFileTraces.Count + runFileTraces.Count > 0)
        {
            var rootFull = Path.GetFullPath(dir);
            var rootPrefix = CodeCarver.Core.Util.PathComparer.DirectoryPrefix(rootFull);
            var tuExts = new[] { ".c", ".cc", ".cpp", ".cxx", ".c++", ".s", ".asm" };

            // Returns false (after printing why) when a trace can't be used: unreadable, or nothing in it maps here.
            bool Ingest(List<string> traces, string kind)
            {
                foreach (var tp in traces)
                {
                    IReadOnlyCollection<string> cands;
                    // Streamed (File.ReadLines): a multi-GB raw capture is never one string. A trace that can't be
                    // read is an error like a missing one — carving on with fewer roots would be silent (review T2).
                    try { cands = FileAccessTrace.Paths(CodeCarver.Core.Util.IoMeter.ReadLines(tp)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OutOfMemoryException)
                    { err.WriteLine($"{kind} file-trace '{tp}' could not be read ({ex.GetType().Name}: {ex.Message})."); return false; }
                    var inTree = 0;
                    var absoluteMisses = new List<string>();
                    foreach (var cand0 in cands)
                    {
                        var cand = MapPath(cand0);
                        string full;
                        try { full = Path.IsPathFullyQualified(cand) ? Path.GetFullPath(cand) : Path.GetFullPath(Path.Combine(rootFull, cand)); }
                        catch { continue; } // not a usable path token (noise)
                        // A trace names every path the build touched, many times over: existence from directory listings.
                        if (full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) && fileLookup.Exists(full))
                        {
                            var obs = Path.GetRelativePath(rootFull, full).Replace('\\', '/');
                            observedRel.Add(obs);
                            (kind == "build" ? buildObservedRel : runObservedRel).Add(obs);
                            inTree++;
                            continue;
                        }
                        if (Path.IsPathRooted(cand) && absoluteMisses.Count < 400) absoluteMisses.Add(cand);
                        if (!exts.Concat(tuExts).Any(e => cand.EndsWith(e, StringComparison.OrdinalIgnoreCase))) continue;
                        if (full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) || !fileLookup.Exists(full)) continue;
                        if (isSystemPath(full)) continue;
                        if (tuExts.Any(e => full.EndsWith(e, StringComparison.OrdinalIgnoreCase))) externalTu++; else externalHeaders++;
                    }
                    if (cands.Count > 0 && inTree == 0)
                    {
                        // T3: a capture from another checkout (CI agent path, other drive, WSL vs Windows) matches
                        // nothing. Say so, and suggest the prefix to map.
                        var hint = SuggestPathMap(absoluteMisses, rootFull);
                        var msg = $"{kind} file-trace '{tp}': none of its {cands.Count} path(s) is a file under '{rootFull}'"
                            + (hint is null ? " — was it captured in a different checkout location?"
                                            : $" — it looks captured under '{hint}'. Add [advanced] pathMap = [{{ from = \"{hint.Replace('\\', '/')}\", to = \".\" }}]");
                        if (!cv.AllowUnmatchedTraces)
                        { err.WriteLine(msg + " (or set [advanced] allowUnmatchedTraces = true)."); return false; }
                        err.WriteLine("  warn    : " + msg);
                    }
                }
                return true;
            }
            if (!Ingest(buildFileTraces, "build") || !Ingest(runFileTraces, "run")) return 2;

            // T5: match observed files to the walk's own spelling (case-insensitive file systems report whatever
            // case the opener used), so rooting — which compares exactly — finds them.
            var walkByLower = fullByRel.Keys.GroupBy(k => k, StringComparer.OrdinalIgnoreCase)
                                       .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var observedCode = runObservedRel.Select(r => walkByLower.TryGetValue(r, out var w) ? w : null)
                                             .Where(r => r is not null).Select(r => r!).Distinct(StringComparer.Ordinal).ToList();
            // D-D: a code file a RUN opened roots its FILE node only. The file is kept (and, file-level, closed over
            // whole by EmitClosure); the pruned stage can still remove functions no entry point reaches. A BUILD's
            // opens are not roots: a build compiles files nothing reachable calls, and keeping those defeats the carve.
            // They are what the build compiled — a dropped one is emitted as a placeholder (see PlaceholderTus).
            var wantFiles = new HashSet<string>(observedCode, StringComparer.Ordinal);
            foreach (var n in graph.Nodes)
                if (n.Kind == NodeKind.File && wantFiles.Contains(n.Name))
                    fileTraceRoots.Add(new Root(n.Id, RootKind.ExplicitFile, "observed"));
            err.WriteLine($"  files   : {observedRel.Count} observed in-tree from {buildFileTraces.Count} build + {runFileTraces.Count} run file-trace(s)"
                + $" ({(summary["traces.codeFilesRooted"] = fileTraceRoots.Count)} code file(s) rooted)"
                + (externalTu + externalHeaders > 0
                    ? $"; {externalTu} translation unit(s) + {externalHeaders} header(s) read OUTSIDE the carve root (missing dependency?)" : ""));
            diag.Set("observedOutsideTu", externalTu); diag.Set("observedOutsideHeaders", externalHeaders);
            summary["traces.observedInTree"] = observedRel.Count;
            summary["traces.outsideRootTranslationUnits"] = externalTu;
            summary["traces.outsideRootHeaders"] = externalHeaders;
        }

        RootsPart("fileTraces");
        // Headers in the root that code OUTSIDE it includes (shared glue using the module's API): the rest of the
        // build compiles against them, so they are kept whole in every stage. Evidence: outside sources the build log
        // compiles and outside files the build trace opened. With a complete trace, only headers the build opened.
        var includedFromOutside = new HashSet<string>(StringComparer.Ordinal);
        if (lang is "c" or "cpp")
        {
            var rootFullX = Path.GetFullPath(dir);
            var outsideCode = new List<string>();
            var logIncDirs = new List<string>();
            var outsideForced = new List<(string Dir, string Raw)>();
            foreach (var cc in buildCmds)
            {
                var bd = Path.IsPathFullyQualified(cc.Directory) ? cc.Directory : Path.Combine(dir, cc.Directory);
                foreach (var inc in cc.Includes)
                    try { logIncDirs.Add(Path.GetFullPath(Path.IsPathFullyQualified(inc) ? inc : Path.Combine(bd, inc))); }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
                if (CmdRel(cc) is not null) continue;
                try
                {
                    outsideCode.Add(Path.GetFullPath(Path.IsPathFullyQualified(cc.File) ? cc.File : Path.Combine(bd, cc.File)));
                    var fullBd = Path.GetFullPath(bd);
                    foreach (var fi in cc.ForcedIncludes) outsideForced.Add((fullBd, fi));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
            }
            outsideCode.AddRange(buildTraceFull);
            summary["roots.includedFromOutside"] = 0;
            if (outsideCode.Count + outsideForced.Count > 0)
            {
                var extSw = System.Diagnostics.Stopwatch.StartNew();
                var ext = ExternalIncluders.Find(outsideCode, logIncDirs, rootFullX, fullByRel.Keys, isSystemPath, p => CodeCarver.Core.Util.IoMeter.ReadLines(p), fileLookup,
                                                 forcedIncludes: outsideForced,
                                                 cachedLines: p => outsideIncludeLines.TryGetValue(p, out var l) ? l : null);
                summary["time.outsideIncludes.ms"] = extSw.ElapsedMilliseconds;
                summary["outsideIncludes.filesRead"] = ext.FilesScanned;
                summary["outsideIncludes.capped"] = ext.Capped;
                if (ext.Capped)
                    err.WriteLine($"  warn    : stopped following outside #includes at the limit of {ext.Followed:N0} included file(s) ({ext.FilesScanned:N0} file(s) read) — headers outside code includes past that may be missed");
                var traced = cv.EveryBuildTraced && buildFileTraces.Count > 0;
                foreach (var h in ext.Headers)
                    if (fullByRel.ContainsKey(h) && !Excluded(fullByRel[h]) && (!traced || buildObservedRel.Contains(h)))
                        includedFromOutside.Add(h);
                summary["roots.includedFromOutside"] = includedFromOutside.Count;
                if (includedFromOutside.Count > 0)
                    err.WriteLine($"  outside : {includedFromOutside.Count} header(s) here are #included by code outside the carve root "
                        + $"({ext.FilesScanned:N0} outside file(s) read) — kept whole: the rest of the build compiles against them");
            }
        }
        var outsideRoots = includedFromOutside.Count == 0 ? new List<Root>()
            : graph.Nodes.Where(n => n.FilePath is { } fp && includedFromOutside.Contains(fp))
                   .Select(n => new Root(n.Id, RootKind.Exported, "included from outside the carve root")).ToList();
        if (lang is "c" or "cpp") summary["roots.namedFromOutsideHeaders"] = 0;
        if (includedFromOutside.Count > 0)
        {
            // Outside code reaches module functions and data through these headers: prototypes it calls, extern
            // objects it reads, macros that expand to either. A declaration is no graph node, and a header too big or
            // macro-dense to parse has none at all, so everything with linkage the header's text names is rooted
            // (sound: one named only in a comment is kept too). A file-local static function can't be what it means.
            var byName = graph.Nodes.Where(n => n.Kind is NodeKind.Function or NodeKind.Global && (n.Flags & NodeFlags.FileLocal) == 0)
                              .ToLookup(n => n.Name, StringComparer.Ordinal);
            var hashes = byName.Select(g => string.GetHashCode(g.Key.AsSpan())).ToHashSet();
            var named = new HashSet<string>(StringComparer.Ordinal);
            foreach (var h in includedFromOutside)
                try
                {
                    // Generated register headers run to millions of identifiers: a string only for a likely name.
                    foreach (var line in CodeCarver.Core.Util.IoMeter.ReadLines(fullByRel[h]))
                        foreach (var m in Identifier.EnumerateMatches(line))
                        {
                            var span = line.AsSpan(m.Index, m.Length);
                            if (hashes.Contains(string.GetHashCode(span)) && span.ToString() is var name && byName.Contains(name)) named.Add(name);
                        }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            foreach (var name in named)
                foreach (var n in byName[name])
                    outsideRoots.Add(new Root(n.Id, RootKind.Exported, "named in a header code outside the carve root includes"));
            summary["roots.namedFromOutsideHeaders"] = named.Count;
        }

        // Assembly startup (.s/.S) references C handlers by name (vector table `.word Handler`) — root them.
        RootsPart("outsideHeaders");
        var asmText = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // AsmTexts
        long asmTextChars = 0;
        Dictionary<string, List<string>>? asmByName = null;   // BySuffix
        var asmIncludeHits = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);   // AsmIncludes
        var asmRoots = new List<Root>();
        var asmFilesInTree = new List<string>();   // every in-scope assembly file (verify reads their symbols)
        if (lang is "c" or "cpp")
        {
            asmFilesInTree = treeFiles.Where(p => EmittedLinkCheck.IsAssembly(p)).Where(p => !Excluded(p)).ToList();
            var asmPaths = asmFilesInTree
                .Where(p => Path.GetExtension(p).ToLowerInvariant() is ".s" or ".asm" or ".sx")
                .Where(p => !Excluded(p))
                .ToList(); // paths only (cheap); texts are streamed one file at a time below, never all held at once
            // P6: when the build's own evidence names assembly files (a build log compiling them, or a build trace
            // that opened them), only those are startup code for THIS image — another target's startup file would
            // root its handlers. Without such evidence every .s counts (sound default).
            var asmEvidence = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cc in buildCmds)
                if (CmdRel(cc) is { } r && Path.GetExtension(r).ToLowerInvariant() is ".s" or ".asm" or ".sx") asmEvidence.Add(r);
            foreach (var r in observedRel)
                if (Path.GetExtension(r).ToLowerInvariant() is ".s" or ".asm" or ".sx") asmEvidence.Add(r);
            if (asmEvidence.Count > 0)
            {
                var before = asmPaths.Count;
                asmPaths = asmPaths.Where(p => asmEvidence.Contains(Path.GetRelativePath(dir, p).Replace('\\', '/'))).ToList();
                if (asmPaths.Count < before)
                    err.WriteLine($"  asm     : {asmPaths.Count} of {before} assembly file(s) used for roots (the others are not in the build log/trace)");
            }
            foreach (var f in asmEntryFiles)
                if (!asmPaths.Contains(f)) asmPaths.Add(f);
            if (asmPaths.Count > 0)
            {
                // What the startup code includes names handlers too; a C header's prototypes would root everything it
                // declares, so only its assembler directives count.
                // Streamed: the provider takes each text's names and lets it go. Held in a list, every assembly file and
                // what it includes stayed live for the rest of the run (a work run kept 9 GB from here to its stop).
                var asmIncs = AsmIncludes(asmPaths);
                static string AsmPart(string path, string text) =>
                    Path.GetExtension(path).ToLowerInvariant() is ".h" or ".hh" or ".hpp" or ".hxx"
                        ? string.Join('\n', text.Split('\n').Where(l => l.TrimStart().StartsWith('.')))
                        : text;
                // What they include is read first for its .macro and #define definitions, so a name the assembly
                // pastes from them (def_vec USART1, H(UART)) is rooted too. That one read also keeps each include's
                // assembly part (a header's directive lines; 64M chars in all) for after the assembly files: read for
                // each, a tree's register headers came over the share twice more (15 GB of 19 read again). A file past
                // maxParseBytes, or past the budget, is read again in its place.
                var bigIncs = asmIncs.Where(p => SafeLength(p) > maxParseBytes).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var incParts = new List<(string Path, string? Part)>();
                long incPartChars = 0;
                IEnumerable<string> Definitions()
                {
                    foreach (var (path, text) in AsmTexts(asmIncs))
                    {
                        var part = bigIncs.Contains(path) ? null : AsmPart(path, text);
                        if (part is not null && incPartChars + part.Length > 64L << 20) part = null;
                        if (part is not null) incPartChars += part.Length;
                        // A big file's pieces: read again once, whole.
                        if (part is not null || incParts.Count == 0 || incParts[^1] != (path, null))
                            incParts.Add((path, part));
                        yield return text;
                    }
                }
                IEnumerable<string> IncParts()
                {
                    foreach (var (path, part) in incParts)
                        if (part is not null) yield return part;
                        else foreach (var t in AsmTexts(new[] { path })) yield return AsmPart(t.Path, t.Text);
                }
                // The provider takes every definition before the first assembly text, so the parts are all in by then.
                var asmTexts = AsmTexts(asmPaths).Select(t => t.Text).Concat(IncParts());
                asmRoots = new AsmReferenceRootProvider(asmTexts, Definitions()).Discover(graph).ToList();
                incParts.Clear();
            }
            // Every assembly file is copied whole, so the headers it includes are kept whole (review S1, D10).
            var asmIncludedFiles = AsmIncludes(asmFilesInTree)
                .Select(p => Path.GetRelativePath(dir, p).Replace('\\', '/')).Where(r => fullByRel.ContainsKey(r)).ToList();
            if (asmIncludedFiles.Count > 0)
            {
                asmRoots.AddRange(new ExplicitRootProvider(files: asmIncludedFiles).Discover(graph));
                summary["roots.assemblyIncludedFiles"] = asmIncludedFiles.Count;
            }
        }

        // Review S1: what assembly pulls in with `.include "x"` or `#include "x"` (a vector table in a .inc, a register
        // header), transitively. Resolved beside the includer, else by path suffix anywhere in the tree (over-approximate).
        // What each file includes, resolved, is kept: the walk over every assembly file reuses what the walk from the
        // startup files read (it read them all again).
        List<string> AsmIncludes(IEnumerable<string> asmPaths)
        {
            var includeRe = new System.Text.RegularExpressions.Regex(@"^[ \t]*(?:#[ \t]*include|\.include)[ \t]*[""<]([^"">\r\n]+)["">]",
                System.Text.RegularExpressions.RegexOptions.Multiline);
            var seen = new HashSet<string>(asmPaths, StringComparer.OrdinalIgnoreCase);
            var queue = new List<string>(seen);
            var found = new List<string>();
            while (queue.Count > 0)
            {
                // Everything queued, read ahead; scanned in queue order, so what it adds is queued as before.
                var batch = queue;
                queue = new List<string>();
                foreach (var (path, text) in AsmTexts(batch.Where(p => !asmIncludeHits.ContainsKey(p)).ToList()))
                {
                    if (!asmIncludeHits.TryGetValue(path, out var all)) asmIncludeHits[path] = all = new List<string>();
                    foreach (System.Text.RegularExpressions.Match m in includeRe.Matches(text))
                    {
                        var raw = m.Groups[1].Value.Trim().Replace('\\', '/');
                        string? beside = null;
                        try { beside = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path) ?? dir, raw)); } catch { }
                        var inTree = beside is not null && !Path.GetRelativePath(dir, beside).StartsWith("..", StringComparison.Ordinal);
                        all.AddRange(inTree && fileLookup.Exists(beside!) && !Excluded(beside!)
                            ? new List<string> { beside! }
                            : BySuffix(raw.TrimStart('.', '/')));
                    }
                }
                // In the order a read gives them (a file past maxParseBytes first), as when each walk read them all.
                foreach (var path in batch.Where(p => SafeLength(p) > maxParseBytes).Concat(batch.Where(p => SafeLength(p) <= maxParseBytes)))
                    if (asmIncludeHits.TryGetValue(path, out var hits))
                        foreach (var hit in hits)
                            if (seen.Add(hit)) { queue.Add(hit); found.Add(hit); }
            }
            return found;
        }
        // In-tree files whose path ends with the include's spelling, found through their file name.
        List<string> BySuffix(string tail)
        {
            if (asmByName is null)
            {
                asmByName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in treeFiles)
                {
                    var bn = Path.GetFileName(p);
                    if (!asmByName.TryGetValue(bn, out var l)) asmByName[bn] = l = new List<string>();
                    l.Add(p);
                }
            }
            return asmByName.TryGetValue(Path.GetFileName(tail), out var named)
                ? named.Where(p => !Excluded(p) && ("/" + p.Replace('\\', '/')).EndsWith("/" + tail, StringComparison.OrdinalIgnoreCase)).ToList()
                : new List<string>();
        }
        // Assembly files and what they include are read by the include walk and by the roots: many at a time (a share's
        // round trips), in order, and what is read ahead held under 256 MB. Texts totalling 128M chars are kept for the
        // second read and let go when this part ends. Read all at once, a batch of the tree's assembly was held whole.
        // A file past maxParseBytes is read too (its calls and KEEPs are the only ones for what it names), a piece at a
        // time and without its /* */ comments, after the others.
        IEnumerable<(string Path, string Text)> AsmTexts(IReadOnlyList<string> all)
        {
            var files = all.Where(p => SafeLength(p) <= maxParseBytes).ToList();
            foreach (var p in all.Where(p => SafeLength(p) > maxParseBytes))
                foreach (var chunk in BigTextChunks(p))
                    yield return (p, chunk);
            foreach (var (p, read) in CodeCarver.Core.Util.ReadAhead.Prefetch(files, p =>
            {
                lock (asmText) if (asmText.TryGetValue(p, out var t)) return t;
                try { return CodeCarver.Core.Util.IoMeter.ReadAllText(p); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            }, t => (t?.Length ?? 0) * 2L, maxWeight: 256L << 20))
            {
                if (read is { } t)
                    lock (asmText)
                        if (!asmText.ContainsKey(p) && asmTextChars + t.Length <= 128L << 20)
                        {
                            asmText[p] = t;
                            asmTextChars += t.Length;
                        }
                yield return (p, read ?? SafeRead(p));   // failed: read alone, warned once
            }
        }
        // forceKeepFiles (review K1): resolve each glob once. A forced code file is an ExplicitFile root, so its
        // callees and includes come with it; a forced .cmm seeds the .cmm closure; everything forced is copied
        // even when the carve dropped it.
        var forcedRel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var glob in auxGlobs)
        {
            if (BuildSupportEmitter.GlobEscapesRoot(glob))
            { err.WriteLine($"forceKeepFiles '{glob}' refused: contains '..' or an absolute path"); return 2; }
            var n = 0;
            foreach (var p in BuildSupportEmitter.MatchGlob(dir, glob, treeFiles)) { forcedRel.Add(Path.GetRelativePath(dir, p).Replace('\\', '/')); n++; }
            err.WriteLine(n == 0 ? $"  warn    : forceKeepFiles '{glob}' matched no file (a bare pattern like '*.inc' searches all subdirectories)"
                                 : $"  force   : forceKeepFiles '{glob}' -> {n} file(s) kept");
        }
        // The roots are found: the texts kept for a second read and the tree by file name go.
        asmText.Clear();
        asmText.TrimExcess();
        asmTextChars = 0;
        asmIncludeHits.Clear();
        asmIncludeHits.TrimExcess();
        asmByName = null;
        RootsPart("asmAndForceKeep");
        var forcedGraphFiles = forcedRel.Where(r => fullByRel.ContainsKey(r)).ToList();
        var forcedRoots = forcedGraphFiles.Count > 0
            ? new ExplicitRootProvider(files: forcedGraphFiles).Discover(graph).ToList() : new List<Root>();

        // Symbols the LINK needs (--defsym's right side, --undefined, --entry, a linker script's EXTERN/PROVIDE...):
        // named on a link line or in the tree's build scripts, never in C. Rooted, and verify counts them as uses.
        var linkUses = new List<(string Name, string Rel, int Line)>();
        var wrapped = new HashSet<string>(StringComparer.Ordinal);   // --wrap=X: every call to X goes to __wrap_X
        if (lang is "c" or "cpp")
        {
            foreach (var bl in buildLogs.Distinct())
            {
                var text = SafeRead(bl);
                foreach (var (n, l) in LinkFlags.RequiredSymbols(text, linkerScript: false))
                    linkUses.Add((n, Path.GetFileName(bl), l));
                wrapped.UnionWith(LinkFlags.WrappedSymbols(text));
            }
            foreach (var (rel, p) in buildScripts)
            {
                var text = BuildFileText(p);
                foreach (var (n, l) in LinkFlags.RequiredSymbols(text, LinkFlags.IsLinkerScript(rel)))
                    linkUses.Add((n, rel, l));
                wrapped.UnionWith(LinkFlags.WrappedSymbols(text));
            }
        }
        var linkRoots = linkUses.Count > 0
            ? new ExplicitRootProvider(symbols: linkUses.Select(u => u.Name).Distinct(StringComparer.Ordinal)).Discover(graph)
                .Select(r => r with { Kind = RootKind.LinkerKeep, Note = "named by the link" }).ToList()
            : new List<Root>();
        summary["roots.linkFlags"] = linkRoots.Count;
        RootsPart("linkFlags");
        // Calls in code the build GENERATES into its build directory (a table.c.in filled in by sed, C printed by a
        // generator script): the generated file is outside the tree, so its calls are seen only here.
        var genUses = new List<(string Name, string Rel, int Line)>();
        if (lang is "c" or "cpp")
        {
            foreach (var (rel, p) in buildScripts)
                foreach (var (n, l) in GeneratedCode.Calls(BuildFileText(p), template: false)) genUses.Add((n, rel, l));
            foreach (var (rel, p) in templates)
                foreach (var (n, l) in GeneratedCode.Calls(BuildFileText(p), template: true)) genUses.Add((n, rel, l));
        }
        var genNames = genUses.Select(u => u.Name).ToHashSet(StringComparer.Ordinal);
        var genRoots = genUses.Count > 0
            ? new ExplicitRootProvider(symbols: genNames).Discover(graph)
                .Where(r => graph.GetNode(r.Node).Kind == NodeKind.Function)
                .Select(r => r with { Kind = RootKind.LinkerKeep, Note = "called by generated code" }).ToList()
            : new List<Root>();
        summary["roots.generatedCode"] = genRoots.Count;
        linkRoots.AddRange(genRoots);
        var definedFns = genRoots.Select(r => graph.GetNode(r.Node).Name).ToHashSet(StringComparer.Ordinal);
        linkUses.AddRange(genUses.Where(u => definedFns.Contains(u.Name)));
        RootsPart("generatedCode");
        // Calls from a prebuilt binary the tree carries into the tree's own code: the binary is kept as it is, and its
        // calls are seen nowhere else, so a carve that dropped their targets would fail only at the final link. Every
        // function or global whose name a binary holds as a whole word is rooted. A symbol table lists what the binary
        // defines as well as what it calls; rooting one of those keeps a little more, never less.
        var binaryRoots = new List<Root>();
        if (lang is "c" or "cpp")
        {
            var wanted = graph.Nodes.Where(n => n.Kind is NodeKind.Function or NodeKind.Global).Select(n => n.Name)
                                    .ToHashSet(StringComparer.Ordinal);
            var binaries = wanted.Count > 0 ? TreeBinaries() : new List<string>();
            if (binaries.Count > 0)
            {
                var maxLen = wanted.Max(n => n.Length);
                var wantedSet = new CodeCarver.Core.Util.NameSet(wanted);
                var usedBy = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
                Parallel.ForEach(binaries, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, f =>
                {
                    foreach (var n in CodeCarver.Core.Util.BinaryText.NamesIn(f, wantedSet, maxLen))
                        usedBy.TryAdd(n, Path.GetRelativePath(dir, f).Replace('\\', '/'));
                });
                if (!usedBy.IsEmpty)
                {
                    binaryRoots = new ExplicitRootProvider(symbols: usedBy.Keys.OrderBy(n => n, StringComparer.Ordinal)).Discover(graph)
                        .Where(r => graph.GetNode(r.Node).Kind is NodeKind.Function or NodeKind.Global)
                        .Select(r => r with { Kind = RootKind.LinkerKeep, Note = "named by a prebuilt binary" }).ToList();
                    linkUses.AddRange(usedBy.Select(u => (u.Key, u.Value, 0)));
                    err.WriteLine($"  roots   : {usedBy.Count:N0} function/global name(s) of the tree appear in {binaries.Count:N0} prebuilt binary file(s) "
                        + "-> kept (the binaries may call them)");
                }
            }
            summary["files.prebuiltBinaries"] = binaries.Count;
        }
        summary["roots.namedByBinaries"] = binaryRoots.Count;
        RootsPart("binaries");
        linkRoots.AddRange(binaryRoots);

        var rootSet = explicitRoots.Concat(implicitRoots).Concat(asmRoots).Concat(sectionRoots).Concat(linkRoots)
                                   .Concat(forceKeepRoots).Concat(forcedRoots).Concat(traceRoots).Concat(fileTraceRoots).Concat(outsideRoots).ToList();
        // What named each root, for the header carve's count of uncompiled files a named root keeps.
        var rootSourceOf = new Dictionary<NodeId, string>();
        foreach (var (src, rs) in new[] { ("config", explicitRoots), ("assembly", asmRoots), ("link", linkRoots), ("keptWhole", forceKeepRoots),
                                          ("keepFiles", forcedRoots), ("functionTrace", traceRoots), ("fileTrace", fileTraceRoots) })
            foreach (var r in rs) rootSourceOf.TryAdd(r.Node, src);
        if (rootSet.Count == 0)
        {
            err.WriteLine("no roots to carve from: list the entry symbols in [common] entryPoints");
            return 1;
        }

        Mark("roots");
        // The reachability plan (before closing over emitted text). For C++ it includes the constructor gate over
        // the files reachability keeps, so it already roots every constructor the kept code instantiates.
        var baseGate = NewCtorGate();
        var plan = baseGate.Gate is null && heldUntilLinked.Count == 0
            ? ReachabilityEngine.Compute(graph, rootSet)
            : EmitClosure.Close(graph, rootSet.Concat(baseGate.Initial), (_, _) => Array.Empty<NodeId>(),
                                constructorsIn: CtorsIn(baseGate.Gate), rootsIn: HeldIn());
        var ctorRootCount = baseGate.Gate is null ? 0
            : graph.Nodes.Count(n => n.Kind == NodeKind.Function && baseGate.Gate.ReleasedTypes.Contains(n.Name) && plan.IsKept(n.Id));
        Mark("reachability");
        var s = plan.Stats;
        summary["world.closed"] = closedWorld;
        summary["world.compileCommands"] = buildCmds.Count;
        summary["world.compilerProbed"] = probeBase is not null;
        summary["graph.nodes"] = s.TotalNodes;
        summary["graph.files"] = s.TotalFiles;
        foreach (var g in graph.Nodes.GroupBy(n => n.Kind)) summary[$"graph.nodes.{g.Key}"] = g.Count();
        summary["reach.keptNodes"] = s.ReachedNodes;
        summary["reach.keptFiles"] = s.KeptFiles;
        summary["roots.entryPointsResolved"] = resolvedNames.Count;
        summary["roots.entryPointsUnresolved"] = unresolvedRoots.Count;
        summary["roots.implicit"] = implicitRoots.Count;
        summary["roots.assembly"] = asmRoots.Count;
        summary["roots.linkerSection"] = sectionRoots.Count;
        summary["roots.heldUntilLinked"] = heldUntilLinked.Values.Sum(l => l.Count);
        summary["roots.heldUntilLinkedReleased"] = heldUntilLinked.Values.SelectMany(l => l).Count(r => plan.IsKept(r.Node));
        summary["roots.constructor"] = ctorRootCount;
        summary["roots.constructorNotRooted"] = ctorGoverned - ctorRootCount;
        summary["roots.parseFailedKeptWhole"] = forceKeepRoots.Count;
        summary["roots.forceKeepFiles"] = forcedRoots.Count;
        summary["roots.functionTrace"] = traceRoots.Count;
        summary["roots.fileTrace"] = fileTraceRoots.Count;
        summary["traces.functionNames"] = traceTotal;
        summary["files.bigKeptWhole"] = bigFiles.Count;
        summary["files.denseHeadersKeptWhole"] = denseFiles.Count;
        if (fe is TreeSitterFrontEnd scanFe) summary["parse.definitionsRecoveredByScan"] = scanFe.DefinitionsRecoveredByScan;
        // Why the kept code is kept (numbers only): where a carve could get tighter. A diagnostic: never fails the carve.
        try
        {
            foreach (var (k, v) in PrecisionStats.Compute(graph, plan, rootSet, rel => sizeByRel.TryGetValue(rel, out var sz) ? sz : 0L))
                summary[k] = v;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { diag.Warn("precision stats: " + ex.GetType().Name); }
        Mark("precision");

        // Close each stage's plan over what that stage's emitter WRITES (review F1, owner decision D-A): an
        // unreached definition the emitter keeps anyway (whole kept file; a span the pruner can't remove) is
        // rooted, so everything it uses is kept and the carved tree links without --gc-sections. C/C++ only
        // (C# carves file-level with its own front-end; .cmm is not linked code).
        var closeOverEmit = lang is "c" or "cpp";
        var defsByFile = closeOverEmit ? EmitClosure.DefinitionsByFile(graph) : null;
        string? SourceText(string rel)
        {
            try
            {
                var full = Path.Combine(dir, rel);
                var fi = new FileInfo(full);
                return fi.Exists && fi.Length <= maxParseBytes ? CodeCarver.Core.Util.IoMeter.ReadAllText(full, System.Text.Encoding.Latin1) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
        // Kinds of stage plan: whole files (0), source contents carved (1), and carved with the bodies of functions the
        // run never executed stubbed (2, stubUnexecuted).
        const int FileLevel = 0, Carved = 1, Stubbed = 2;
        int KindOf(ResolvedStage s) => !s.CarveSourceFileContents || lang is not ("c" or "cpp") ? FileLevel : s.StubUnexecuted ? Stubbed : Carved;
        var stagePlans = new Dictionary<int, CarvePlan>();
        // Definitions the link check found emitted code using after a stage's plan left them out (see the stage loop):
        // rooted in every later plan of the same kind, so the next stage of that kind starts from them.
        var checkRoots = new Dictionary<int, List<Root>> { [FileLevel] = new(), [Carved] = new(), [Stubbed] = new() };
        // What those roots were for: counts by cause (and shape) and the KEPT lines, per kind of stage.
        var checkCauses = new[] { FileLevel, Carved, Stubbed }.ToDictionary(k => k, _ => new Dictionary<string, int>(StringComparer.Ordinal));
        var checkLog = new Dictionary<int, List<string>> { [FileLevel] = new(), [Carved] = new(), [Stubbed] = new() };

        // Stubs: per file, the bodies to replace (StubBodies). A C function the run trace never names, not a root and not
        // force-kept; with its #if-split twins (one body, several names) only when none of them ran; never one holding
        // another definition. Asked by the plan (what a stubbed body no longer uses) and the emitter alike.
        var rootIds = rootSet.Concat(heldUntilLinked.Values.SelectMany(l => l)).Select(r => r.Node).ToHashSet();
        var stubCache = new Dictionary<string, Dictionary<NodeId, StubBodies.Body>>(StringComparer.Ordinal);
        // What ran, as definitions. A trace names linker symbols; the source may write another name: an object-like
        // rename macro (`#define summon_fn real_summon`), an asm label or `#pragma redefine_extname` (an Alias node calls
        // the definition), a -D rename. A traced name that matches no definition at all is counted: one CodeCarver could
        // not map back would leave what ran unspared (eldritch oracle: four such functions were stubbed and the run hung).
        HashSet<NodeId>? spared = null;
        var traceNamesWithoutDefinition = 0;
        var unmappedTraceNames = new List<string>();   // for stubs.txt (local: real names)
        HashSet<NodeId> Spared()
        {
            if (spared is not null) return spared;
            var byName = new Dictionary<string, List<NodeId>>(StringComparer.Ordinal);
            foreach (var n in graph.Nodes)
                if (n.Kind == NodeKind.Function)
                {
                    if (!byName.TryGetValue(n.Name, out var l)) byName[n.Name] = l = new List<NodeId>();
                    l.Add(n.Id);
                }
            spared = new HashSet<NodeId>();
            var work = new Queue<NodeId>();
            foreach (var symbol in observedFunctions)
            {
                var names = fe is TreeSitterFrontEnd tsf ? tsf.SourceNamesOf(symbol).Prepend(symbol) : new[] { symbol };
                var found = false;
                foreach (var name in names)
                    if (byName.TryGetValue(name, out var ids))
                        foreach (var id in ids) { found = true; if (spared.Add(id)) work.Enqueue(id); }
                if (!found) { traceNamesWithoutDefinition++; unmappedTraceNames.Add(symbol); }
            }
            while (work.Count > 0)
            {
                var id = work.Dequeue();
                if ((graph.GetNode(id).Flags & NodeFlags.Alias) == 0) continue;
                foreach (var e in graph.OutEdges(id))
                    if (e.Kind == EdgeKind.Calls && graph.GetNode(e.To).Kind == NodeKind.Function && spared.Add(e.To)) work.Enqueue(e.To);
            }
            return spared;
        }
        HashSet<string>? macroNames = null;
        bool IsMacro(string name) => (macroNames ??= graph.Nodes.Where(n => n.Kind == NodeKind.Macro).Select(n => n.Name).ToHashSet(StringComparer.Ordinal)).Contains(name);
        StubBodies.Body? StubOf(NodeId id)
        {
            var n = graph.GetNode(id);
            if (n.Kind != NodeKind.Function || n.FilePath is not { } f || !f.EndsWith(".c", StringComparison.OrdinalIgnoreCase)) return null;
            if (!stubCache.TryGetValue(f, out var m)) stubCache[f] = m = StubsIn(f);
            return m.TryGetValue(id, out var b) ? b : null;
        }
        Dictionary<NodeId, StubBodies.Body> StubsIn(string f)
        {
            var m = new Dictionary<NodeId, StubBodies.Body>();
            var text = SourceText(f);
            var defs = defsByFile?.GetValueOrDefault(f);
            if (text is null || defs is null || text.Length > 1 && (text[0] == 'ÿ' && text[1] == 'þ' || text[0] == 'þ' && text[1] == 'ÿ'))
                return m;
            var src = new StubBodies.Source(text);
            foreach (var n in defs)
            {
                if (n.Kind != NodeKind.Function || !n.Span.IsKnown) continue;
                var twins = defs.Where(o => o.Span == n.Span).ToList();
                if (twins.Any(o => Spared().Contains(o.Id) || rootIds.Contains(o.Id) || (o.Flags & NodeFlags.Keep) != 0)) continue;
                if (defs.Any(o => o.Span.IsKnown && o.Span != n.Span && o.Span.StartLine >= n.Span.StartLine && o.Span.EndLine <= n.Span.EndLine))
                    continue;
                if (StubBodies.Find(src, n.Span.StartLine, n.Span.EndLine, n.Name, IsMacro) is { } b) m[n.Id] = b;
            }
            return m;
        }

        // Cold paths ([runs.X] runLineCoverage): the arms of kept functions no run executed, and what removing them would
        // free. A report only: the carve is unchanged. Names stay in cold-paths.txt; the summary gets the counts.
        string? coldText = null;
        if (cv.RunLineCoverage.Count > 0)
        {
            var rootFull = Path.GetFullPath(dir);
            var rootPrefix = CodeCarver.Core.Util.PathComparer.DirectoryPrefix(rootFull);
            var executed = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
            int located = 0, outside = 0, unreadable = 0;
            var misses = new List<string>();
            foreach (var cp in cv.RunLineCoverage)
            {
                var recs = LineCoverage.Parse(CodeCarver.Core.Util.IoMeter.ReadLines(cp), out var bad);
                unreadable += bad;
                foreach (var rec in recs)
                {
                    var cand = MapPath(rec.File);
                    string full;
                    try { full = Path.IsPathFullyQualified(cand) ? Path.GetFullPath(cand) : Path.GetFullPath(Path.Combine(rootFull, cand)); }
                    catch { outside++; continue; }
                    if (!full.StartsWith(rootPrefix, CodeCarver.Core.Util.PathComparer.Comparison))
                    {
                        outside++;
                        if (Path.IsPathRooted(cand) && misses.Count < 400) misses.Add(cand);
                        continue;
                    }
                    var rel = Path.GetRelativePath(rootFull, full).Replace('\\', '/');
                    if (!executed.TryGetValue(rel, out var set)) executed[rel] = set = new HashSet<int>();
                    for (var l = rec.From; l <= rec.To; l++) set.Add(l);
                    located++;
                }
            }
            summary["cold.coverageLocations"] = located;
            summary["cold.coverageOutsideRoot"] = outside;
            summary["cold.coverageUnreadableLines"] = unreadable;
            if (located == 0)
            {
                var hint = SuggestPathMap(misses, rootFull);
                err.WriteLine($"  warn    : runLineCoverage: none of its locations is under '{rootFull}'"
                    + (hint is null ? " — no cold-path report" : $" — it looks captured under '{hint}'. Add [advanced] pathMap = [{{ from = \"{hint.Replace('\\', '/')}\", to = \".\" }}]"));
            }
            else
            {
                var cold = ColdPaths.Analyze(graph, rootSet, plan.IsKept, executed, SourceText, IsMacro);
                summary["cold.coveredFiles"] = cold.CoveredFiles;
                summary["cold.functionsRan"] = cold.FunctionsRan;
                summary["cold.functionsNeverRan"] = cold.FunctionsNeverRan;
                summary["cold.functionsNeverRanLines"] = cold.NeverRanLines;
                summary["cold.functionsInUncoveredFiles"] = cold.FunctionsInUncoveredFiles;
                summary["cold.bodiesUnread"] = cold.BodiesUnread;
                summary["cold.armsJudged"] = cold.ArmsJudged;
                summary["cold.armsNotJudged"] = cold.ArmsNotJudged;
                summary["cold.arms"] = cold.Cold.Count;
                summary["cold.armLines"] = cold.ColdLines;
                summary["cold.freedFunctions"] = cold.Freed.Count(n => n.Kind == NodeKind.Function);
                summary["cold.freedGlobals"] = cold.Freed.Count(n => n.Kind == NodeKind.Global);
                summary["cold.freedLines"] = cold.FreedLines;
                @out.WriteLine($"  cold    : {cold.Cold.Count:N0} of {cold.ArmsJudged:N0} judged branch arm(s) in functions that ran never ran "
                    + $"({cold.ColdLines:N0} lines); removing them would free {cold.Freed.Count:N0} function(s)/global(s) ({cold.FreedLines:N0} lines). "
                    + $"{cold.FunctionsNeverRan:N0} kept function(s) never ran ({cold.NeverRanLines:N0} lines). Report only: nothing removed");
                var sb = new System.Text.StringBuilder();
                sb.Append("# Cold paths: what the carve keeps that the line coverage says never ran. Report only; nothing was removed.\n")
                  .Append("# Names paths and symbols — keep it local. Only as true as the coverage is complete (every scenario,\n")
                  .Append("# every target), and optimized code can map lines loosely: check an arm before removing it.\n\n")
                  .Append($"## Cold arms ({cold.Cold.Count}): in functions that ran, a case group or braced if/else block none of whose lines ran\n");
                foreach (var a in cold.Cold)
                    sb.Append($"{a.Function.FilePath}:{a.StartLine}-{a.EndLine}  {a.Kind.ToString().ToLowerInvariant()}  in {a.Function.Name}\n");
                sb.Append($"\n## Freed ({cold.Freed.Count}): reached now, and only through cold arms\n");
                foreach (var n in cold.Freed)
                    sb.Append($"{n.FilePath}:{n.Span}  {n.Kind.ToString().ToLowerInvariant()}  {n.Name}\n");
                sb.Append($"\n## Kept functions that never ran ({cold.NeverRan.Count}), in files the coverage covers\n");
                foreach (var n in cold.NeverRan)
                    sb.Append($"{n.FilePath}:{n.Span}  {n.Name}\n");
                coldText = sb.ToString();
            }
            Mark("coldPaths");
        }

        CarvePlan PlanFor(int kind)
        {
            if (!closeOverEmit) return plan;
            if (stagePlans.TryGetValue(kind, out var sp)) return sp;
            var (gate, initial) = NewCtorGate();
            sp = EmitClosure.Close(graph, rootSet.Concat(initial).Concat(checkRoots[kind]),
                (f, kept) => FileTreeEmitter.RetainedWhenEmitted(f, defsByFile!.GetValueOrDefault(f), kept, SourceText, kind != FileLevel),
                constructorsIn: CtorsIn(gate), stubbed: kind == Stubbed ? id => StubOf(id) is not null : null, rootsIn: HeldIn());
            return stagePlans[kind] = sp;
        }
        var whyPlan = PlanFor(!cv.AnalysisOnly && cv.Stages.Count > 0 ? KindOf(cv.Stages[0]) : FileLevel);

        // --why <symbol>: explain the keep-chain (or that it was carved) for a named symbol — for debugging
        // a carve against a real tree ("why is this huge thing still here?" / "why did this get dropped?").
        if (whySymbol is not null)
        {
            // Nodes carry the unqualified name, so `ns::Widget::draw` is looked up as `draw`.
            var lookup = whySymbol.Contains("::") ? whySymbol[(whySymbol.LastIndexOf("::") + 2)..] : whySymbol;
            var matches = graph.Nodes.Where(n => n.Kind != NodeKind.File && n.Name == lookup).ToList();
            if (matches.Count == 0)
            {
                err.WriteLine($"no symbol named '{lookup}' was found: no definition of it became a graph node. Either it is "
                              + "defined in a file that was not parsed (outside the scanned languages, excluded, or kept whole "
                              + "unparsed), or only declared, or defined in a shape the parser does not recognise "
                              + "(a verify failure for it reports definitionNotRecognized)");
                return 1;
            }
            // Each stage keeps differently: answer for every one, labeled (review E9).
            var whyStages = !cv.AnalysisOnly && cv.Stages.Count > 1 ? cv.Stages.Select(s => (Label: $"stage {s.Name}: ", Plan: PlanFor(KindOf(s)))).ToList()
                                                                    : new() { (Label: "", Plan: whyPlan) };
            foreach (var n in matches.OrderBy(n => n.FilePath, StringComparer.Ordinal).ThenBy(n => n.Span.StartLine))
            {
                @out.WriteLine($"  {n.Kind} {n.Name} @ {n.FilePath}:{n.Span}");
                foreach (var (label, p) in whyStages) @out.WriteLine($"    {label}{p.Explain(n.Id)}");
            }
            return 0;
        }

        // Size accounting uses the sizeByRel map + originalBytes computed once during the input scan above
        // (the whole scanned source vs. what the carve keeps — the headline number). Support-file bytes are
        // added to originalBytes below so verbatim-copied .ld/.s are delta-neutral.

        @out.WriteLine($"CodeCarver {Version()} — carve of {dir}");
        // Show what actually rooted; call out unresolved names inline so a partial resolution can't read as
        // a clean success (see the per-root warnings above).
        var rootedInC = string.Join(", ", roots.Where(resolvedNames.Contains));
        @out.WriteLine($"  roots   : {(rootedInC.Length > 0 ? rootedInC : "(none in C source; entry points in assembly or binaries are above)")}"
                          + (unresolvedRoots.Count > 0 ? $"   [{unresolvedRoots.Count} UNRESOLVED: {string.Join(", ", unresolvedRoots)}]" : ""));
        if (implicitRoots.Count > 0)
            @out.WriteLine($"  implicit: {implicitRoots.Count} constructor/used/init-array symbol(s) auto-kept: "
                              + Summarize(implicitRoots.Select(r => r.Note ?? r.Node.ToString()).Distinct().ToList()));
        if (asmRoots.Count > 0)
            @out.WriteLine($"  asm     : {asmRoots.Count} symbol(s) referenced from .s startup auto-kept: "
                              + Summarize(asmRoots.Select(r => r.Note ?? r.Node.ToString()).Distinct().ToList()));
        if (sectionRoots.Count > 0)
            @out.WriteLine($"  section : {sectionRoots.Count} symbol(s) in linker KEEP()'d section(s) auto-kept: "
                              + Summarize(sectionRoots.Select(r => r.Note ?? r.Node.ToString()).Distinct().ToList()));
        if (heldUntilLinked.Count > 0)
            @out.WriteLine($"  link    : {heldUntilLinked.Values.Sum(l => l.Count)} kept-section/used symbol(s) in {heldUntilLinked.Count} file(s) "
                + "the link takes only from an archive: kept only with their file "
                + $"({heldUntilLinked.Values.SelectMany(l => l).Count(r => plan.IsKept(r.Node))} were)");
        if (traceList.Count > 0)
        {
            var traceResolved = traceRoots.Select(r => r.Note).Where(n => n is not null).Distinct().Count();
            @out.WriteLine($"  trace   : {traceTotal} function(s) from {traceList.Count} trace(s) rooted; {traceResolved} resolved in-scope"
                              + (traceTotal > traceResolved ? $", {traceTotal - traceResolved} not found (external/inlined/not captured)" : ""));
        }
        if (defines is not null)
            @out.WriteLine($"  config  : {defineSpecs.Distinct().Count()} define(s), #ifdef resolution ON" +
                              (closedWorld ? " (closed-world: absent macros treated as undefined)" : " (open-world: unknown branches kept)"));
        @out.WriteLine($"  nodes   : {s.ReachedNodes}/{s.TotalNodes} kept ({s.NodeKeepRatio:0%}), {s.DroppedNodes} carved");
        // A stage prints its own files/dropped once its plan is final (review B11); an analysis-only run prints the plan here.
        if (cv.AnalysisOnly) @out.WriteLine($"  files   : {s.KeptFiles}/{s.TotalFiles} kept, {s.DroppedFiles} dropped");
        if (bigFiles.Count > 0)
            @out.WriteLine($"  big     : {bigFiles.Count} file(s) > {maxParseBytes:N0} B not parsed (kept whole via #include-closure): "
                              + Summarize(bigFiles.OrderByDescending(b => b.Bytes).Select(b => $"{b.Rel} ({b.Bytes:N0} B)").ToList()));
        if (denseFiles.Count > 0)
            @out.WriteLine($"  dense   : {denseFiles.Count} macro-dense header(s) auto-kept-whole (skipped parse — would explode parser memory): "
                              + Summarize(denseFiles.OrderByDescending(d => d.Bytes).Select(d => $"{d.Rel} ({d.Bytes:N0} B)").ToList()));
        var budgetKept = fe is TreeSitterFrontEnd tsb ? tsb.SymbolBudgetKeptWhole : Array.Empty<(string Path, int Symbols)>();
        if (budgetKept.Count > 0)
            @out.WriteLine($"  budget  : {budgetKept.Count} file(s) over the per-file symbol budget auto-kept-whole (would explode the graph — a shape the dense/big skips missed): "
                              + Summarize(budgetKept.OrderByDescending(b => b.Symbols).Select(b => $"{b.Path} ({b.Symbols:N0} symbols)").ToList()));
        if (cv.AnalysisOnly && plan.DroppedFiles.Count > 0)
            @out.WriteLine("  dropped : " + Summarize(plan.DroppedFiles));

        // --- Secondary .cmm trace-seeded closure (infrastructure tightening) --------------------------------
        // TRACE32 .cmm scripts are orchestration, not linked code — kept as infrastructure. A RUN trace lets us
        // tighten: the observed scripts seed the static DO/GOSUB closure CmmFrontEnd builds, and any .cmm neither
        // observed nor reachable from one is dropped. No run trace (or no observed .cmm) => keep them all (sound;
        // we can't prove which ran). Dynamic `DO &var` and oversized kept-whole scripts are surfaced, never
        // silently dropped.
        var cmmDropped = new List<string>();
        if (runFileTraces.Count > 0)
        {
            var rootFullC = Path.GetFullPath(dir);
            var relToFull = new Dictionary<string, string>(CodeCarver.Core.Util.PathComparer.Default);
            var allCmm = new List<(string Rel, long Bytes)>();
            foreach (var p in treeFiles)
            {
                if (!p.EndsWith(".cmm", StringComparison.OrdinalIgnoreCase)) continue;
                var rel = Path.GetRelativePath(rootFullC, p).Replace('\\', '/');
                var len = LengthOf(p);
                allCmm.Add((rel, len));
                relToFull[rel] = p;
            }
            if (allCmm.Count > 0)
            {
                var observedCmm = observedRel.Where(r => r.EndsWith(".cmm", StringComparison.OrdinalIgnoreCase))
                    .Concat(forcedRel.Where(r => r.EndsWith(".cmm", StringComparison.OrdinalIgnoreCase)))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var cc = CmmTraceClosure.Compute(allCmm, observedCmm, rel => CodeCarver.Core.Util.IoMeter.ReadAllText(relToFull[rel]), maxParseBytes,
                                                 cv.DropUnobservedCmm);
                cmmDropped = cc.Dropped.ToList();
                var unobserved = cc.Total - cc.ObservedSeeds - cc.ClosureAdded;
                if (cc.ObservedSeeds == 0)
                    @out.WriteLine($"  cmm     : {allCmm.Count} .cmm kept whole — run trace opened none, can't tighten without an observed seed");
                else if (!cv.DropUnobservedCmm)
                    @out.WriteLine($"  cmm     : {cc.Total} script(s) kept; {cc.ObservedSeeds} observed + {cc.ClosureAdded} via DO/GOSUB closure, "
                        + $"{unobserved} neither (kept: one run is one scenario — set [runs.X] dropUnobservedCmm = true to drop them)");
                else
                    @out.WriteLine($"  cmm     : {cc.Kept.Count}/{cc.Total} script(s) kept ({cc.ObservedSeeds} observed + {cc.ClosureAdded} via DO/GOSUB closure), {cc.Dropped.Count} dropped"
                        + (cc.OversizedKeptWhole > 0 ? $"; {cc.OversizedKeptWhole} oversized kept-whole" : ""));
                foreach (var w in cc.Warnings) { err.WriteLine($"  warn    : cmm {w}"); diag.Warn("cmm " + w); }
                diag.Set("cmmTotal", cc.Total); diag.Set("cmmKept", cc.Kept.Count); diag.Set("cmmDropped", cc.Dropped.Count);
                summary["cmm.total"] = cc.Total; summary["cmm.observed"] = cc.ObservedSeeds;
                summary["cmm.viaClosure"] = cc.ClosureAdded; summary["cmm.dropped"] = cc.Dropped.Count;
            }
        }
        // Dropped .cmm are infrastructure, not modelled code — fold them into the emitter's drop set so they
        // aren't copied, but keep plan.DroppedFiles (dead CODE) distinct for the report's accounting.
        IReadOnlyCollection<string> InfraDropped(CarvePlan p) => cmmDropped.Count == 0
            ? p.DroppedFiles
            : p.DroppedFiles.Concat(cmmDropped).ToList();

        // --- Soundness checks. (1) The internal graph check: a kept function calling an in-scope dropped one.
        // It shares the call list the edges were built from, so it is a consistency check only and is printed
        // only when it fires. (2) The real gate is EmittedLinkCheck, run per stage over the EMITTED tree with a
        // tokenizer that never consults the graph (review V1). ---
        var verifyFailed = false;
        var linkCheck = lang is "c" or "cpp";
        if (!linkCheck)
            @out.WriteLine($"  verify  : (emitted-tree link check is C/C++ only; skipped for language '{lang}')");
        // Dead-line classification for the link check: the same #ifdef model the front-end used per file.
        var originalHash = new System.Collections.Concurrent.ConcurrentDictionary<string, (int Length, int Hash)?>(StringComparer.Ordinal);
        Func<string, string, bool[]?>? deadLinesFor = defines is null && perFileDefines is null ? null
            : (rel, text) => (IsOriginal(rel, text) ? exactPre!.DeadLines(rel, text) : null)
                             ?? ((perFileDefines?.Invoke(rel) ?? defines) is { } t ? PreprocessorScanner.DeadLineMap(text, t, closedWorld) : null);
        // The compiles' line numbers are the original file's: a pruned emitted file has lines removed, so it takes the
        // scanner's answer. Original = the same text as the source file read the way verify reads it (Latin-1).
        bool IsOriginal(string rel, string text)
        {
            if (exactPre is null || !exactPre.Decides(rel) || !fullByRel.TryGetValue(rel, out var src)) return false;
            var o = originalHash.GetOrAdd(rel, _ =>
            {
                try { var s = CodeCarver.Core.Util.IoMeter.ReadAllText(src, System.Text.Encoding.Latin1); return (s.Length, s.GetHashCode()); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            });
            return o is { } h && h.Length == text.Length && h.Hash == text.GetHashCode();
        }
        // Lines live in only some configurations: none, where the compiles decided the file.
        bool[] UncertainLines(string rel, string text)
            => IsOriginal(rel, text) ? new bool[text.Count(c => c == '\n') + 2]
               : PreprocessorScanner.UncertainLineMap(text, (perFileDefines?.Invoke(rel) ?? defines) ?? new MacroTable(), closedWorld);
        // Runs the emitted-tree check, prints the verdict, writes codecarver/verify.txt; true when it failed.
        string summaryStage = "run";   // key prefix for the stage being verified ("run" in analysis-only mode)
        // What the failure write-ups (FailureCases) need from this run.
        FailureCases.Context CasesContext(CarvePlan p, bool pruned) => new()
        {
            Root = Path.GetFullPath(dir),
            FullPath = rel => fullByRel.TryGetValue(rel, out var fp) ? fp : Path.Combine(dir, rel),
            Graph = graph, Plan = p, BuildCommands = buildCmds,
            BuildOpened = buildFileTraces.Count > 0 ? buildObservedRel : null,
            BuildTraceAll = buildFileTraces.Count > 0 ? buildTraceFull : null,
            LinkNames = linkUses.Select(u => u.Name).Distinct(StringComparer.Ordinal).ToList(),
            Wrapped = wrapped.ToList(),
            NotBuilt = notBuilt, Unparsed = unparsedFiles,
            LineMaps = (rel, text) => (deadLinesFor?.Invoke(rel, text), UncertainLines(rel, text)),
            Languages = cv.Languages, ManualDefines = cv.Defines,
            CarveSource = pruned, CarveHeaders = pruned && pruneHeaders,
            Advanced = new[] { $"maxParseBytes = {maxParseBytes}", $"skipFilesNotBuilt = {(cv.SkipFilesNotBuilt ? "true" : "false")}",
                               $"allowUnmatchedTraces = {(cv.AllowUnmatchedTraces ? "true" : "false")}" }
                .Concat(maxSymbolsPerFile is { } msfc ? new[] { $"maxSymbolsPerFile = {msfc}" } : Array.Empty<string>())
                .Concat(cv.SplitParseChars is { } spcc ? new[] { $"splitParseChars = {spcc}" } : Array.Empty<string>())
                .Concat(cv.ParseTimeout is { } ptc ? new[] { $"parseTimeout = {ptc}" } : Array.Empty<string>()).ToList(),
        };
        // The drop-in: the output of building this stage's carved tree, saved as <stage>/build-output.txt. Its errors
        // are written up like verify's failures, in codecarver/debug-build/.
        void BuildOutputCases(CarvePlan p, string baseDir, string carvedDir, string ccDir, bool pruned)
        {
            var path = Path.Combine(baseDir, BuildOutputFile);
            if (FailureCases.Replaying || !File.Exists(path) || lang is not ("c" or "cpp")) return;
            try
            {
                var buildLog = CodeCarver.Core.Util.IoMeter.ReadAllText(path);
                // What kind of errors, as counts (and the -Werror warning names, compiler flags): enough to tell from a
                // summary alone whether a cut broke the text, left a declaration behind, or dropped a definition.
                foreach (var g in CodeCarver.Core.Diagnostics.BuildErrors.Parse(buildLog).GroupBy(e => e.Kind))
                {
                    summary[$"{summaryStage}.buildErrors.{g.Key}"] = g.Count();
                    foreach (var w in g.Select(CodeCarver.Core.Diagnostics.BuildErrors.WerrorFlagOf).Where(f => f is not null).GroupBy(f => f!))
                        summary[$"{summaryStage}.buildErrors.{g.Key}.{w.Key}"] = w.Count();
                }
                var fc = FailureCases.WriteBuildErrors(CasesContext(p, pruned), buildLog, carvedDir, ccDir);
                @out.WriteLine($"  build   : {BuildOutputFile}: {fc.Cases} error(s) written up, {fc.Reproduced} reproduce in their anonymized bundle");
                if (fc.AnonZip is { } z) @out.WriteLine($"            send: {z}  (anonymized, safe to share)");
                @out.WriteLine($"            keep: {Path.Combine(ccDir, "debug-build", "raw")}  (real names: stays on this machine)");
                summary[$"{summaryStage}.buildErrors.cases"] = fc.Cases;
                summary[$"{summaryStage}.buildErrors.reproduced"] = fc.Reproduced;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                err.WriteLine($"  warn    : could not write up {BuildOutputFile} ({ex.GetType().Name})");
            }
        }
        const int MaxCheckRounds = 8;
        var keptByCheckLog = new List<string>();   // this stage's KEPT lines for verify.txt
        // The link check over one stage's emitted files: hard failures, #ifdef-dead-only uses, and uses whose only
        // definitions are in files the build never compiled (notes, not failures).
        // The source tree doesn't change during the run (the output is outside it): what the check read from it in one
        // round or stage serves the next.
        var sourceRoot = CodeCarver.Core.Util.PathComparer.DirectoryPrefix(Path.GetFullPath(dir), Path.DirectorySeparatorChar);
        var linkCache = new LinkCheckCache(p =>
        {
            try { return Path.GetFullPath(p).StartsWith(sourceRoot, StringComparison.OrdinalIgnoreCase); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        });
        // A file-level stage before a pruned one: the names the pruned stage drops from kept files are graph functions and
        // globals, so the check keeps their uses too and the pruned stage's first round serves its unchanged files from it.
        IReadOnlySet<string>? checkAlsoWanted = null;
        HashSet<string>? graphNames = null;
        (LinkCheckResult R, List<LinkViolation> Hard, List<LinkViolation> NotBuiltOnly) CheckEmitted(
            CarvePlan p, IReadOnlyList<(string Rel, string Path)> emittedFiles, bool pruned, IReadOnlySet<string>? verbatim = null)
        {
            var droppedForCheck = p.DroppedFiles.Select(r => (r, Path.Combine(dir, r)));
            var r = EmittedLinkCheck.Run(emittedFiles, droppedForCheck, deadLinesFor, maxParseBytes,
                                         original: pruned ? rel => Path.Combine(dir, rel) : null,
                                         definerMacros: (fe as TreeSitterFrontEnd)?.DefinerSet, linkUses: linkUses,
                                         commandLineMacros: commandLineMacros, c99InlineFns: (fe as TreeSitterFrontEnd)?.C99InlineFunctions,
                                         wrapped: wrapped, cache: linkCache, verbatim: verbatim, alsoWanted: checkAlsoWanted,
                                         // Summed over the stage's rounds; a "Max" key keeps its largest.
                                         report: (k, v) =>
                                         {
                                             var had = summary.TryGetValue($"{summaryStage}.check.{k}", out var was) && was is long l ? l : 0L;
                                             // shape.* describe the tree, reported as each loop ends: summed they read 8x (C24: walkedPct 468).
                                             summary[$"{summaryStage}.check.{k}"] = k.Contains("Max", StringComparison.Ordinal) || k.StartsWith("shape.", StringComparison.Ordinal) ? Math.Max(had, v) : had + v;
                                         });
            var hard = r.Hard.ToList();
            // Defined only in files the traced build never compiled, with the build log confirming the trace is
            // complete: the real build linked without those files, so dropping them can't break it. The name comes
            // from somewhere else (another build or a prebuilt library, an alias, a macro). A note, not a failure.
            // A WEAK reference (declared weak, no definition kept) links as null even when the trace can't be checked;
            // its only definitions being in never-compiled files means the real build left it null too.
            // With a trace but no build log the trace can't be checked, but a use that sits in an #if branch the model
            // can't decide (no -D to say which) and names only never-opened files is the branch the build didn't take.
            var emittedByRel = emittedFiles.GroupBy(f => f.Rel, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Path, StringComparer.Ordinal);
            bool UseUncertain(LinkViolation v)
            {
                if (buildCmds.Count > 0 || !emittedByRel.TryGetValue(v.ReferencedIn, out var path)) return false;
                var text = SafeRead(path);
                var map = UncertainLines(v.ReferencedIn, text);
                return v.Line > 0 && v.Line < map.Length && map[v.Line];
            }
            var notBuiltOnly = hard.Where(v => (traceMissedCompiled == 0 || v.Weak || UseUncertain(v))
                                               && v.DefinedInAll.Count > 0 && v.DefinedInAll.All(notBuilt.Contains)).ToList();
            hard.RemoveAll(notBuiltOnly.Contains);
            return (r, hard, notBuiltOnly);
        }
        // Definitions the emitted code uses that this stage left out (the graph missed the use): what to root so the
        // next plan keeps them. A node defined in that file, or the file itself when its definition is no node. Never
        // for a file the build didn't compile (keeping it can't be what the real build linked). Counted by cause.
        Dictionary<string, NodeId>? fileNodeOf = null;
        (List<Root> Roots, List<LinkViolation> Kept) RootsForMissing(CarvePlan p, List<LinkViolation> hard, Dictionary<string, int> byCause,
                                                                     IReadOnlyList<(string Rel, string Path)> emitted)
        {
            // Every file that defines the name, not just the one reported: with several build variants the reported one
            // may be a variant the build doesn't use. Never a header (compiled only where it is included: keeping one
            // links nothing) or a file the build never compiled.
            List<string> Defining(LinkViolation v) => (v.DefinedInAll.Count > 0 ? v.DefinedInAll : new[] { v.DefinedIn })
                .Where(f => !notBuilt.Contains(f) && !EmittedLinkCheck.IsHeader(f)).Distinct(StringComparer.Ordinal).ToList();
            var missing = hard.Where(v => Defining(v).Count > 0).ToList();
            if (missing.Count == 0) return (new List<Root>(), new List<LinkViolation>());
            var why = ClassifyViolations(graph, p, missing, unparsedFiles);
            var keptSet = p.KeptFiles.ToHashSet(StringComparer.Ordinal);
            var files = missing.SelectMany(Defining).ToHashSet(StringComparer.Ordinal);
            var names = missing.Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
            var defNodes = new Dictionary<(string, string), List<Node>>();
            foreach (var n in graph.Nodes)
                if (n.Kind is NodeKind.Function or NodeKind.Global && n.FilePath is { } f && files.Contains(f) && names.Contains(n.Name))
                {
                    if (!defNodes.TryGetValue((n.Name, f), out var l)) defNodes[(n.Name, f)] = l = new List<Node>();
                    l.Add(n);
                }
            fileNodeOf ??= graph.Nodes.Where(n => n.Kind == NodeKind.File).GroupBy(n => n.Name, StringComparer.Ordinal)
                                      .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);
            var add = new List<Root>();
            var kept = new List<LinkViolation>();
            foreach (var v in missing)
            {
                var before = add.Count;
                foreach (var f in Defining(v))
                {
                    if (defNodes.TryGetValue((v.Name, f), out var ns))
                        add.AddRange(ns.Where(n => !p.IsKept(n.Id)).Select(n => new Root(n.Id, RootKind.EmittedWhole, "used by emitted code")));
                    else if (fileNodeOf.TryGetValue(f, out var fid) && !p.IsKept(fid))
                        add.Add(new Root(fid, RootKind.EmittedWhole, "used by emitted code"));
                }
                if (add.Count == before) continue;   // nothing new to keep: it stays a failure
                kept.Add(v);
                var cause = keptSet.Contains(v.DefinedIn) ? "prunedFromKeptFile" : why[v];
                byCause[cause] = byCause.GetValueOrDefault(cause) + 1;
                // What the graph made of the use, under the cut: prunedFromKeptFile alone says only where the definition was.
                if (cause != why[v]) byCause[$"{cause}.{why[v]}"] = byCause.GetValueOrDefault($"{cause}.{why[v]}") + 1;
                // And where the use sits in the emitted text (work eval, 1.0.195: 8 kept, no clue which use was missed).
                var usePath = emitted.FirstOrDefault(e => string.Equals(e.Rel, v.ReferencedIn, StringComparison.Ordinal)).Path;
                string useText;
                try { useText = usePath is null ? "" : CodeCarver.Core.Util.IoMeter.ReadAllText(usePath, System.Text.Encoding.Latin1); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { useText = ""; }
                var useShapes = useText.Length == 0 ? new[] { "fileNotRead" } : CodeCarver.Core.Diagnostics.UseShape.Describe(useText, v.Line, v.Name,
                    fe is TreeSitterFrontEnd tsm ? tsm.FunctionMacro : null);
                if (EmittedLinkCheck.IsHeader(v.ReferencedIn)) useShapes = useShapes.Append("inHeader").ToArray();
                foreach (var s in useShapes) byCause[$"{cause}.use.{s}"] = byCause.GetValueOrDefault($"{cause}.use.{s}") + 1;
                // What an unrecognised definition looks like, as for a failure (the parser gap stays visible).
                if (cause == "definitionNotRecognized" && fe is TreeSitterFrontEnd ts && v.DefinedLine > 0 && ReadRel(v.DefinedIn) is { Length: > 0 } defText)
                {
                    IEnumerable<string> shapes;
                    try { shapes = ts.DiagnoseDefinition(v.DefinedIn, defText, v.DefinedLine, v.Name); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { shapes = new[] { "diagnosisFailed" }; }
                    foreach (var s in shapes.DefaultIfEmpty("noKnownShape").Distinct())
                        byCause[$"{cause}.{s}"] = byCause.GetValueOrDefault($"{cause}.{s}") + 1;
                }
            }
            return (add.DistinctBy(r => r.Node).ToList(), kept);
        }
        bool VerifyEmitted(CarvePlan p, IReadOnlyList<(string Rel, string Path)> emittedFiles, string ccDir, bool pruned = false,
                           (LinkCheckResult R, List<LinkViolation> Hard, List<LinkViolation> NotBuiltOnly)? checkedAlready = null)
        {
            if (!linkCheck) return false;
            var (r, hard, notBuiltOnly) = checkedAlready ?? CheckEmitted(p, emittedFiles, pruned);
            var soft = r.DeadOnly;
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"# CodeCarver emitted-tree verify — {r.FilesChecked} file(s) checked, {r.FilesSkipped} too large/unreadable");
            sb.AppendLine("# A violation: emitted code uses a function or variable that only a DROPPED file defines (or one removed from a kept file).");
            foreach (var k in keptByCheckLog) sb.AppendLine(k);
            // Why each failure happened, as counts (summary.txt stays source-free), so a remote eval can say which
            // part of the tool missed without sending a name or a path. Per-violation causes go to verify.txt.
            var why = hard.Count == 0 ? new Dictionary<LinkViolation, string>() : ClassifyViolations(graph, p, hard, unparsedFiles);
            // Defined only in a file the traced build never opened: the trace is incomplete (partial or incremental
            // build, a build step outside it), or the use is in code the real build doesn't compile.
            foreach (var v in hard) if (notBuilt.Contains(v.DefinedIn)) why[v] = "definedInFileNotBuilt";
            // Removed from a file this stage KEPT (content carving): the pruning missed a use.
            var keptSet = p.KeptFiles.ToHashSet(StringComparer.Ordinal);
            foreach (var v in hard) if (keptSet.Contains(v.DefinedIn)) why[v] = "prunedFromKeptFile";
            var causes = why.Values.GroupBy(c => c).OrderBy(g => g.Key, StringComparer.Ordinal)
                            .ToDictionary(g => g.Key, g => g.Count());
            // A definition that never became a node: what its head looks like and what the parser made of it, as fixed
            // shape names (work eval, 1.0.162: three such failures cost a long hunt in the wrong place).
            var shapes = new Dictionary<LinkViolation, List<string>>();
            if (fe is TreeSitterFrontEnd ts)
                foreach (var v in hard)
                {
                    if (why[v] != "definitionNotRecognized" || v.DefinedLine <= 0) continue;
                    var defText = ReadRel(v.DefinedIn);
                    if (defText.Length == 0) continue;
                    List<string> list;
                    try { list = ts.DiagnoseDefinition(v.DefinedIn, defText, v.DefinedLine, v.Name).ToList(); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { list = new List<string> { "diagnosisFailed" }; }
                    if (deadLinesFor?.Invoke(v.DefinedIn, defText) is { } dl && v.DefinedLine < dl.Length && dl[v.DefinedLine])
                        list.Add("inDeadIfdefBranch");
                    if (list.Count == 0) list.Add("noKnownShape");
                    shapes[v] = list;
                }
            var shapeCounts = shapes.Values.SelectMany(s => s.Distinct()).GroupBy(s => s)
                                    .OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count());
            foreach (var v in hard)
                sb.AppendLine($"FAIL {v.Name}\tused {v.ReferencedIn}:{v.Line}\tdefined only in dropped {v.DefinedIn}:{v.DefinedLine}\tcause {why[v]}"
                              + (shapes.TryGetValue(v, out var sh) ? "\tshape " + string.Join('+', sh) : ""));
            foreach (var v in soft) sb.AppendLine($"DEAD {v.Name}\tused {v.ReferencedIn}:{v.Line} (#ifdef-dead line)\tdefined only in dropped {v.DefinedIn}");
            foreach (var v in notBuiltOnly) sb.AppendLine($"NOTE {v.Name}\tused {v.ReferencedIn}:{v.Line}\tdefined only in never-compiled {string.Join(", ", v.DefinedInAll)}");
            Directory.CreateDirectory(ccDir);
            WriteArtifact(Path.Combine(ccDir, "verify.txt"), sb.ToString(), "verifylog");
            if (hard.Count == 0 && r.FilesChecked == 0 && r.FilesSkipped == 0)
                // Not "0 file(s) checked", which reads as a check that didn't run (review B11).
                @out.WriteLine("  verify  : OK — no file was dropped and no definition removed, so no use can be left without one");
            else if (hard.Count == 0)
                @out.WriteLine($"  verify  : OK — emitted code uses no function or variable defined only in a dropped file ({r.FilesChecked} file(s) checked)");
            else
            {
                @out.WriteLine($"  verify  : FAILED — emitted code uses {hard.Count} function(s) or variable(s) defined only in dropped files (the carved tree will not link):");
                foreach (var v in hard.Take(20)) @out.WriteLine($"            {v.Name}  used {v.ReferencedIn}:{v.Line}, defined only in dropped {v.DefinedIn}");
                if (hard.Count > 20) @out.WriteLine($"            (+{hard.Count - 20} more in verify.txt)");
                @out.WriteLine("            causes: " + string.Join(", ", causes.Select(c => $"{c.Key} {c.Value}")));
                if (shapeCounts.Count > 0)
                    @out.WriteLine("            unrecognised-definition shapes: " + string.Join(", ", shapeCounts.Select(c => $"{c.Key} {c.Value}")));
                if (causes.ContainsKey("definedInFileNotBuilt"))
                    @out.WriteLine(traceMissedCompiled < 0
                        ? "            definedInFileNotBuilt: add the build log(s) too, so the trace can be checked for completeness"
                        : "            definedInFileNotBuilt: the build trace is incomplete (see the build: WARNING above)");
            }
            if (notBuiltOnly.Count > 0)
                @out.WriteLine($"  verify  : note — {notBuiltOnly.Count} function(s) or variable(s) kept code uses are defined only in files this build never compiled "
                    + "(another build or a prebuilt library provides them, or an alias/macro the build resolves elsewhere); dropping those files "
                    + "can't break this build (see verify.txt)");
            if (soft.Count > 0)
                @out.WriteLine($"  verify  : note — {soft.Count} function(s) or variable(s) used only on #ifdef-dead lines are defined only in dropped files "
                    + "(correct if the #ifdef world is; see verify.txt)");
            if (r.FilesSkipped > 0)
                @out.WriteLine($"  verify  : note — {r.FilesSkipped} file(s) over {maxParseBytes:N0} B or unreadable were not checked");
            // Every failure, written up with what it takes to debug it: raw (local) and anonymized with a replayable
            // bundle (safe to send). A diagnostic aid: it never fails the carve.
            if (hard.Count > 0 && !FailureCases.Replaying)
            {
                try
                {
                    var fc = FailureCases.Write(CasesContext(p, pruned), hard, why, shapes, ccDir);
                    @out.WriteLine($"  debug   : {fc.Cases} failure case(s) written up, {fc.Reproduced} reproduce in their anonymized bundle");
                    if (fc.AnonZip is { } z) @out.WriteLine($"            send: {z}  (anonymized, safe to share)");
                    @out.WriteLine($"            keep: {Path.Combine(ccDir, "debug", "raw")}  (real names: stays on this machine)");
                    summary[$"{summaryStage}.debug.cases"] = fc.Cases;
                    summary[$"{summaryStage}.debug.reproduced"] = fc.Reproduced;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    err.WriteLine($"  warn    : could not write the failure cases ({ex.GetType().Name})");
                }
            }
            summary[$"{summaryStage}.verify.failed"] = hard.Count;
            foreach (var (cause, n) in causes) summary[$"{summaryStage}.verify.failed.{cause}"] = n;
            foreach (var (shape, n) in shapeCounts) summary[$"{summaryStage}.verify.failed.definitionNotRecognized.{shape}"] = n;
            summary[$"{summaryStage}.verify.deadLineOnly"] = soft.Count;
            summary[$"{summaryStage}.verify.notBuiltDefinitions"] = notBuiltOnly.Count;
            summary[$"{summaryStage}.verify.filesChecked"] = r.FilesChecked;
            summary[$"{summaryStage}.verify.filesNotChecked"] = r.FilesSkipped;
            return hard.Count > 0;
        }
        @out.WriteLine($"  world   : {worldReason}");

        void MemoryKeys(IDictionary<string, object?> into)
        {
            const long MB = 1024 * 1024;
            // The OS keeps the exact peaks; the heartbeat looks only every few seconds and missed short ones (regtree: a link
            // check loop measured 1,546 MB private while the run peak said 1,367).
            long osPeakPrivate = 0, osPeakWorkingSet = 0;
            try { using var p = System.Diagnostics.Process.GetCurrentProcess(); osPeakPrivate = p.PeakPagedMemorySize64; osPeakWorkingSet = p.PeakWorkingSet64; }
            catch (InvalidOperationException) { }
            into["mem.run.peakPrivateMb"] = Math.Max(osPeakPrivate, Math.Max(_runPeakPrivate, Interlocked.Read(ref _peakPrivate))) / MB;
            into["mem.run.peakWorkingSetMb"] = Math.Max(osPeakWorkingSet, _runPeakWorkingSet) / MB;
            if (_minMachineFree != long.MaxValue) into["mem.run.minMachineFreeMb"] = _minMachineFree / MB;
            if (_minCommitFree != long.MaxValue) into["mem.run.minCommitRoomMb"] = _minCommitFree / MB;
            into["mem.stopMb"] = _memoryStop / MB;
            into["mem.stopCollections"] = Interlocked.Read(ref _stopGcs);   // collections past memoryStopMb before the stop
        }
        // memoryStopMb passed: say so, write what the run counted so far where it can be found, and end the process
        // (the run's own threads are mid-step; nothing they hold is worth finishing). Never the source or a name.
        void StopForMemory(long priv, long workingSet, (long Total, long Free, long CommitFree)? machine, TimeSpan runAt)
        {
            const long MB = 1024 * 1024;
            string step; lock (_run) step = _after;
            SortedDictionary<string, object?>? snap = null;
            for (var tries = 0; snap is null && tries < 50; tries++)
                try { snap = new SortedDictionary<string, object?>(summary, StringComparer.Ordinal); }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { Thread.Sleep(20); }
            snap ??= new SortedDictionary<string, object?>(StringComparer.Ordinal) { ["codecarverVersion"] = Version() };
            foreach (var (key, value) in CodeCarver.Core.Util.IoMeter.Totals(CodeCarver.Core.Util.IoMeter.Now(), _runIo)) snap[key] = value;
            snap["watchdog.reports"] = _watchdogReports;
            MemoryKeys(snap);
            snap["stop.reason"] = "memoryStopMb";
            snap["stop.afterStep"] = step;
            snap["stop.minutesInStep"] = (long)_stepClock.Elapsed.TotalMinutes;
            snap["stop.runSeconds"] = (long)runAt.TotalSeconds;
            snap["stop.privateMb"] = priv / MB;
            snap["stop.workingSetMb"] = workingSet / MB;
            snap["stop.managedMb"] = GC.GetTotalMemory(false) / MB;
            var gcInfo = GC.GetGCMemoryInfo();
            snap["stop.heapMb"] = gcInfo.HeapSizeBytes / MB;                 // the heap as the last collection left it
            snap["stop.heapFragmentedMb"] = gcInfo.FragmentedBytes / MB;
            snap["stop.gcCommittedMb"] = gcInfo.TotalCommittedBytes / MB;
            // What each part of the run says it holds (HeldMeter): the check's texts, scans and walks running, its tables.
            foreach (var (k, v) in CodeCarver.Core.Util.HeldMeter.Now()) snap[$"stop.{k}"] = v;
            if (machine is { } m) { snap["stop.machineFreeMb"] = m.Free / MB; if (m.CommitFree >= 0) snap["stop.commitRoomMb"] = m.CommitFree / MB; }
            if (CodeCarver.Core.Util.Activity.Describe() is { } got) snap["stop.count"] = got;
            if (CodeCarver.Core.Util.Activity.DescribeDoing() is { } doing) snap["stop.doing"] = doing;
            var (inFlight, largest) = CodeCarver.Core.Util.Activity.InHand;
            snap["stop.inHandKb"] = inFlight >> 10;          // files being scanned when it stopped
            snap["stop.largestFileInStepKb"] = largest >> 10;
            // What each part of the step's per-file work allocated so far, and how many of each were running.
            foreach (var (k, v) in CodeCarver.Core.Util.Activity.Parts()) snap[$"stop.{k}"] = v;
            // The tree's shape as far as the link check got (numbers only).
            foreach (var (k, v) in CodeCarver.Core.Reachability.EmittedLinkCheck.ShapeSoFar()) snap[$"stop.{k}"] = v;
            snap["exitCode"] = StoppedForMemoryExit;
            err.WriteLine($"memory  : STOPPED - private memory {priv / MB:N0} MB passed memoryStopMb = {_memoryStop / MB:N0} in the step after '{step}' (run {Clock(runAt)})");
            err.WriteLine($"  memory  : {MemoryLine(priv, workingSet, machine)}");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(stoppedSummaryPath)!);
                var marker = Path.Combine(outputFull, StagedOutput.MarkerName);
                if (!File.Exists(marker)) File.WriteAllText(marker, "CodeCarver output area.\n");
                File.WriteAllText(stoppedSummaryPath, "# CodeCarver summary of a run STOPPED for memory - numbers only: no path, file name or symbol. Safe to send back.\n"
                    + string.Concat(snap.Select(kv => $"{kv.Key} = {SummaryValue(kv.Value)}\n")));
                err.WriteLine($"  summary : {stoppedSummaryPath}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { err.WriteLine($"  warn    : could not write the stop summary ({ex.GetType().Name}: {ex.Message})"); }
            diag.Event($"stopped for memory: private {priv / MB} MB after '{step}'");
            err.Flush();
            ExitProcess(StoppedForMemoryExit);
        }
        void WriteSummary(string ccDir)
        {
            foreach (var (cat, n) in diag.WarningCounts) summary[$"warnings.{cat}"] = n;
            foreach (var (cat, n) in warnShown) summary[$"warnings.{cat}"] = n;
            if (warnLog.Count > 0)
                WriteArtifact(Path.Combine(ccDir, "warnings.txt"),
                    "# Every capped warning of this run, in full. Names paths and symbols — keep it local.\n"
                    + string.Concat(warnLog.Select(w => w + "\n")), "warnings");
            foreach (var (key, value) in CodeCarver.Core.Util.IoMeter.Totals(CodeCarver.Core.Util.IoMeter.Now(), _runIo)) summary[key] = value;
            summary["watchdog.reports"] = _watchdogReports;
            MemoryKeys(summary);
            summary["exitCode"] = verifyFailed ? 3 : 0;
            if (coldText is not null) WriteArtifact(Path.Combine(ccDir, "cold-paths.txt"), coldText, "cold");
            WriteArtifact(Path.Combine(ccDir, "summary.txt"),
                "# CodeCarver summary — numbers only: no path, file name or symbol. Safe to send back.\n"
                + string.Concat(summary.Select(kv => $"{kv.Key} = {Fmt(kv.Value)}\n")), "summary");
            WriteArtifact(Path.Combine(ccDir, "summary.json"),
                System.Text.Json.JsonSerializer.Serialize(summary, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), "summary");
            static string Fmt(object? v) => SummaryValue(v);
        }

        void WriteArtifact(string path, string content, string what)
        {
            try { File.WriteAllText(path, content); @out.WriteLine($"  {what,-8}: {path}"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException or System.Security.SecurityException)
            { err.WriteLine($"  warn    : could not write {what} '{path}' ({ex.GetType().Name}: {ex.Message})"); }
        }

        // The anonymized repro graph ships by default alongside report/decisions — it's safe to share (opaque
        // tokens, no names/paths/source), so there's no reason to gate it behind a flag. ReproBundle.Write STREAMS
        // straight to the file (no in-memory graph/string), so it scales to any size — we report the bytes so a
        // large one is visible. Any write failure degrades to a warning (and removes the partial file) — a
        // diagnostic aid must never fail the carve.
        void WriteRepro(string ccDir, CarvePlan plan)
        {
            var path = Path.Combine(ccDir, "repro.graph.json");
            try
            {
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                    ReproBundle.Write(fs, graph, plan);
                @out.WriteLine($"  repro   : {path}  ({new FileInfo(path).Length:N0} B, anonymized — safe to share)");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                err.WriteLine($"  warn    : could not write repro graph ({ex.GetType().Name}: {ex.Message})");
                try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
            }
        }

        // decisions.txt is the per-symbol ledger: one line per symbol. Tiny for a normal tree, but a 13M-symbol
        // graph would be a multi-GB text dump no one reads — and it's written on EVERY run, incl. the oracle's
        // analysis-only passes. Unlike the repro bundle (machine-replayable, so worth streaming at any size), a
        // giant human ledger has no value, so above this cap we write a short note and defer to manifest.json /
        // `--why`. (The cap is only about the ledger now; the repro bundle streams uncapped.) [advanced] decisionsMaxNodes
        // raises it for a check that reads the ledger (the T2 grader's function truth).
        var decisionsNodeCap = cv.DecisionsMaxNodes ?? 500_000;
        void WriteDecisions(string ccDir, string stageName, CarvePlan plan)
        {
            if (graph.NodeCount > decisionsNodeCap)
            {
                WriteArtifact(Path.Combine(ccDir, "decisions.txt"),
                    $"# CodeCarver decisions — per-symbol ledger omitted: graph too large "
                    + $"({graph.NodeCount:N0} nodes > {decisionsNodeCap:N0} cap).\n"
                    + $"# {plan.Stats.ReachedNodes}/{plan.Stats.TotalNodes} nodes kept. See manifest.json for file-level keep/drop, "
                    + "or use `--why <symbol>` for a single symbol.\n", "decisions");
                return;
            }
            WriteArtifact(Path.Combine(ccDir, "decisions.txt"), DecisionsReport.Render(graph, plan, stageName), "decisions");
        }

        // Analysis-only (no carved tree): compute the decision and write report + manifest, skipping the (possibly
        // huge) emit. The WORKREPO "dry run" and the ground-truth oracle use this to inspect kept/dropped fast.
        // Placeholders: a dropped translation unit the build compiled (named by a compile command in a build log, or
        // opened by a build trace). Build files that list sources (a Makefile, a .vcxproj) still name it, so the carved
        // tree gets a stand-in that defines nothing: the unchanged build still finds every file it lists, and the
        // binary loses the code. Off with [advanced] placeholderFiles = false (then edit the build's file list).
        (HashSet<string> Words, List<string> Texts)? buildFileWords = null;   // see BuildFileWords
        var tuExtsP = new[] { ".c", ".cc", ".cpp", ".cxx", ".c++" };
        var compiledTus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (cv.PlaceholderFiles && closureLang)
        {
            foreach (var cc in buildCmds) if (CmdRel(cc) is { } crel) compiledTus.Add(crel);
            compiledTus.UnionWith(buildObservedRel);
            // Without a complete build trace the compiled set is a lower bound (quiet "  CC q2.o" lines, a compile
            // in a lost response file, no build inputs at all). A source the tree's build files name, by file name or
            // by stem ($(addsuffix .o,q1 q2)), is taken as compiled too: a stand-in costs nothing, a missing file
            // breaks the build.
            if (!(cv.EveryBuildTraced && traceMissedCompiled <= 0 && buildObservedRel.Count > 0) && buildScripts.Count > 0)
                compiledTus.UnionWith(NamedByBuildFiles(parseRels.Where(r => !compiledTus.Contains(r)
                    && tuExtsP.Any(e => r.EndsWith(e, StringComparison.OrdinalIgnoreCase)))));
            compiledTus.RemoveWhere(r => !tuExtsP.Any(e => r.EndsWith(e, StringComparison.OrdinalIgnoreCase)));
        }
        // The words the tree's build files spell (file names, stems, directory names) and their texts, read once.
        (HashSet<string> Words, List<string> Texts) BuildFileWords()
        {
            if (buildFileWords is { } done) return done;
            var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var texts = new List<string>();
            foreach (var (_, p) in buildScripts)
            {
                var text = BuildFileText(p);
                texts.Add(text);
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"[\w.+\-]+"))
                {
                    var w = m.Value.Trim('.', '-');
                    words.Add(w);
                    var dot = w.LastIndexOf('.');
                    if (dot > 0) words.Add(w[..dot]);
                }
            }
            buildFileWords = (words, texts);
            return (words, texts);
        }
        // Directories the carve emptied that a build file names (VAR := $(SIDE)/../target/ walks through SIDE): a path
        // through a missing directory doesn't resolve, so make stopped before any compile. Each comes back with a .keep
        // file (so a repo keeps it too).
        List<string> DirsNamedByBuildFiles(CarvePlan p, string stageDir)
        {
            if (buildScripts.Count == 0) return new();
            var dirs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rel in p.DroppedFiles)
                for (var d = Path.GetDirectoryName(rel); !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d))
                    if (!dirs.Add(d)) break;
            var words = BuildFileWords().Words;
            return dirs.Where(d => !Directory.Exists(Path.Combine(stageDir, d)) && words.Contains(Path.GetFileName(d)))
                       .OrderBy(d => d, StringComparer.Ordinal).ToList();
        }
        IEnumerable<string> NamedByBuildFiles(IEnumerable<string> candidates)
        {
            var (words, texts) = BuildFileWords();
            foreach (var rel in candidates)
            {
                var name = Path.GetFileName(rel);
                if (words.Contains(name) || words.Contains(Path.GetFileNameWithoutExtension(name))) yield return rel;
                else if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^[\w.+\-]+$") && texts.Any(t => t.Contains(name, StringComparison.Ordinal)))
                    yield return rel;   // a name with a space or a quote: look for it whole
            }
        }
        List<string> PlaceholderTus(CarvePlan p) => p.DroppedFiles.Where(compiledTus.Contains).OrderBy(r => r, StringComparer.Ordinal).ToList();
        static string PlaceholderText(string rel)
        {
            var id = new string(Path.GetFileNameWithoutExtension(rel).Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());
            return "/* Placeholder written by CodeCarver: nothing the carved program reaches is defined in this file, so its\n"
                 + "   code was removed. It stays so build files that list it still work. (An empty file is not valid ISO C.) */\n"
                 + $"typedef int codecarver_placeholder_{id};\n";
        }

        if (cv.AnalysisOnly)
        {
            var aplan = PlanFor(FileLevel);   // what a file-level emit would write, closed over (D-A)
            var aPlaceholders = PlaceholderTus(aplan);
            if (aPlaceholders.Count > 0)
                @out.WriteLine($"  placeholders: {aPlaceholders.Count:N0} dropped file(s) the build compiled would be written as stand-ins (build files that list them keep working)");
            summary["run.placeholderFiles"] = aPlaceholders.Count;
            if (aplan.KeptFiles.Count > plan.KeptFiles.Count)
                @out.WriteLine($"  closure : +{aplan.KeptFiles.Count - plan.KeptFiles.Count} file(s) kept because kept files' unreached code uses them (file-level output must link)");
            var ccDir = Path.Combine(outputDirectory, "codecarver");
            Directory.CreateDirectory(ccDir);
            try { File.WriteAllText(Path.Combine(outputDirectory, StagedOutput.MarkerName), "CodeCarver output area.\n"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* advisory */ }
            @out.WriteLine("  mode    : analysis only — plan + report + manifest, no carved tree emitted");
            var carvedCode = aplan.KeptFiles.Sum(f => sizeByRel.TryGetValue(f, out var b) ? b : 0);
            @out.WriteLine($"  size    : {originalBytes:N0} B scanned, {carvedCode:N0} B in kept code files");
            @out.WriteLine($"  buckets : {aplan.KeptFiles.Count:N0} reachable-code + {aplan.DroppedFiles.Count:N0} dead-code file(s) "
                + "(infrastructure + include closure are enumerated only when emitting)");
            var report = CarveReport.Render(new CarveReport.Inputs(
                SourceRoot: dir, Roots: roots, BuildRequired: aplan.KeptFiles, KeptCode: aplan.KeptFiles,
                RemovedDeadCode: aplan.DroppedFiles, Infrastructure: Array.Empty<string>(), ExcludedDirs: excludeDirs,
                CodeBytesBefore: originalBytes, CodeBytesAfter: carvedCode, InfraBytes: 0, InfraEnumerated: false,
                RemovedGarbage: Array.Empty<string>(), GarbageBytes: 0, Observed: observedRel.ToList()));
            WriteArtifact(Path.Combine(ccDir, "report.txt"), report, "report");
            var m = new
            {
                codecarverVersion = Version(), root = dir, roots, lang, analysisOnly = true,
                defines = defineSpecs.Distinct().ToArray(), closedWorld,
                stats = new { aplan.Stats.TotalNodes, aplan.Stats.ReachedNodes, aplan.Stats.DroppedNodes, aplan.Stats.TotalFiles, aplan.Stats.KeptFiles, aplan.Stats.DroppedFiles },
                keptFiles = aplan.KeptFiles, droppedFiles = aplan.DroppedFiles, droppedCmm = cmmDropped, placeholderFiles = aPlaceholders,
                observedFiles = observedRel.OrderBy(f => f, StringComparer.Ordinal).ToArray(),
            };
            WriteArtifact(Path.Combine(ccDir, "manifest.json"),
                System.Text.Json.JsonSerializer.Serialize(m, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), "manifest");
            WriteDecisions(ccDir, "", aplan);
            WriteRepro(ccDir, aplan);
            // Verify exactly what a file-level emit would write: the kept files plus the in-tree files they
            // #include that are not graph files (an .inc table) — --emit-from carries this result over.
            var wouldWrite = aplan.KeptFiles.Where(r => File.Exists(Path.Combine(dir, r))).ToList();
            wouldWrite.AddRange(FileTreeEmitter.IncludeClosure(wouldWrite, aplan.KeptFiles, aplan.DroppedFiles, dir, includeScan));
            // ...and the assembly files the infrastructure copy would carry (they define symbols C calls).
            var droppedInfra = new HashSet<string>(InfraDropped(aplan), StringComparer.Ordinal);
            foreach (var f in asmFilesInTree)
            {
                var rel = Path.GetRelativePath(dir, f).Replace('\\', '/');
                if (!droppedInfra.Contains(rel)) wouldWrite.Add(rel);
            }
            if (VerifyEmitted(aplan, wouldWrite.Select(r => (r, Path.Combine(dir, r))).ToList(), ccDir)) verifyFailed = true;
            summary["run.keptFiles"] = aplan.KeptFiles.Count;
            summary["run.droppedFiles"] = aplan.DroppedFiles.Count;
            summary["run.closureAddedFiles"] = aplan.KeptFiles.Count - plan.KeptFiles.Count;
            WriteSummary(ccDir);
            // The plan --emit-from replays: writing the tree later costs a copy, not a second parse.
            try { EmitFrom.WritePlan(ccDir, sourceAtStart, cv, Version(), aplan.KeptFiles, aplan.DroppedFiles, cmmDropped, observedRel, verifyFailed, summary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { err.WriteLine($"  warn    : could not write {EmitFrom.PlanFile} ({ex.Message}); --emit-from will not be available"); }
            Mark("analyze");
            diag.Set("analysisOnly", true);
            diag.Set("totalNodes", aplan.Stats.TotalNodes); diag.Set("keptFiles", aplan.Stats.KeptFiles); diag.Set("droppedFiles", aplan.Stats.DroppedFiles);
            diag.Set("verifyFailed", verifyFailed); diag.Event("run complete");
            return verifyFailed ? 3 : 0;
        }

        // --- Emit each stage. The graph + reachability plan are SHARED across stages; only the emit granularity
        // (carveSourceFileContents / carveHeaderFileContents) and the output subdir differ. Each stage writes a
        // complete buildable project under <outputDirectory>/[<stage>/]carved plus report/manifest/resolved-config
        // under the sibling codecarver/. ---
        var originalCodeBytes = originalBytes;  // code-only base; do NOT mutate across stages
        // The configuration this stage actually ran with, after merging the selected builds/runs and resolving
        // relative paths (review U5) — not the input file with a header on it.
        string ResolvedConfigToml(ResolvedStage st)
        {
            static string Q(string v) => "'" + v.Replace("'", "") + "'";
            static string L(IEnumerable<string> xs) => "[" + string.Join(", ", xs.Select(Q)) + "]";
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"# CodeCarver {Version()} — resolved configuration for stage '{st.Name}'.");
            sb.AppendLine($"# world: {worldReason}");
            sb.AppendLine($"outputDirectory = {Q(Path.GetFullPath(outputDirectory))}");
            sb.AppendLine("[common]");
            sb.AppendLine($"entryPoints = {L(roots)}");
            sb.AppendLine($"languages = {L(cv.Languages)}");
            sb.AppendLine($"excludeDirectories = {L(excludeDirs)}");
            sb.AppendLine($"forceKeepFiles = {L(auxGlobs)}");
            sb.AppendLine($"carveSourceFileContents = {(st.CarveSourceFileContents && lang is "c" or "cpp" ? "true" : "false")}");
            sb.AppendLine($"carveHeaderFileContents = {(st.CarveHeaderFileContents ? "true" : "false")}");
            sb.AppendLine("[builds.resolved]");
            sb.AppendLine($"buildLogs = {L(buildLogs)}");
            sb.AppendLine($"compiler = {Q(probeCompiler ?? "")}");
            sb.AppendLine($"compilerNames = {L(cv.CompilerNames)}");
            sb.AppendLine($"defines = {L(manualDefines)}");
            sb.AppendLine($"buildTraceFiles = {L(buildFileTraces)}");
            sb.AppendLine($"usedMacros = {L(cv.UsedMacros)}");
        sb.AppendLine($"ppTrace = {L(cv.PpTraces)}");
            sb.AppendLine($"ppTraceArgs = {L(cv.PpTraceArgs)}");
            sb.AppendLine($"ppTraceDropOptions = {L(cv.PpTraceDropOptions)}");
            sb.AppendLine("[runs.resolved]");
            sb.AppendLine($"runTraceFiles = {L(runFileTraces)}");
            sb.AppendLine($"runTraceLogs = {L(traceList)}");
            sb.AppendLine($"dropUnobservedCmm = {(cv.DropUnobservedCmm ? "true" : "false")}");
            sb.AppendLine("[advanced]");
            sb.AppendLine($"maxParseBytes = {maxParseBytes}");
            if (cv.ParseTimeout is { } ptv) sb.AppendLine($"parseTimeout = {ptv}");
            if (maxSymbolsPerFile is { } msf) sb.AppendLine($"maxSymbolsPerFile = {msf}");
            if (cv.SplitParseChars is { } spv) sb.AppendLine($"splitParseChars = {spv}");
            sb.AppendLine($"allowUnmatchedTraces = {(cv.AllowUnmatchedTraces ? "true" : "false")}");
            sb.AppendLine($"pruneGarbage = {(pruneGarbage ? "true" : "false")}");
            if (cv.MirrorOf is { } mo) sb.AppendLine($"mirrorOf = {Q(mo)}");
            if (cv.CacheDirectory is { } cdo) { sb.AppendLine("cacheEnabled = true"); sb.AppendLine($"cacheDirectory = {Q(cdo)}"); }
            if (cv.PathMap.Count > 0)
                sb.AppendLine("pathMap = [" + string.Join(", ", cv.PathMap.Select(m => $"{{ from = {Q(m.From)}, to = {Q(m.To)} }}")) + "]");
            return sb.ToString();
        }
        // The first stage's copy of the files no stage changes (none the carve writes: code, placeholders, carved
        // headers): the later stages copy those from it, so a tree on a share is read once, not once per stage.
        (string Dir, IReadOnlySet<string> Files)? infraEarlier = null;
        foreach (var stage in cv.Stages)
        {
            prune = stage.CarveSourceFileContents;
            checkAlsoWanted = !prune && cv.Stages.SkipWhile(s => !ReferenceEquals(s, stage)).Skip(1).Any(s => s.CarveSourceFileContents)
                ? graphNames ??= graph.Nodes.Where(n => n.Kind is NodeKind.Function or NodeKind.Global).Select(n => n.Name).ToHashSet(StringComparer.Ordinal)
                : null;
            pruneHeaders = stage.CarveHeaderFileContents;
            // Intra-file pruning is C/C++ only: C# method pruning is unsound without semantic analysis, and .cmm
            // is not pruned (review CS1). Applied per stage — before, the guard ran before `prune` was ever set.
            if (prune && lang is not ("c" or "cpp"))
            {
                @out.WriteLine($"  note    : carveSourceFileContents applies to C/C++ only; stage '{stage.Name}' carves '{lang}' file-level.");
                prune = false;
            }
            var kind = prune ? KindOf(stage) : FileLevel;
            var splan = PlanFor(kind);
            var stageIndex = cv.Stages.IndexOf(stage);
            summaryStage = $"stage{stageIndex}";
            summary[$"{summaryStage}.carveSourceFileContents"] = prune;
            summary[$"{summaryStage}.carveHeaderFileContents"] = pruneHeaders;
            var baseDir = stage.Name.Length == 0 ? outputDirectory : Path.Combine(outputDirectory, stage.Name);
            var outDir = Path.Combine(baseDir, "carved");
            var ccDir = Path.Combine(baseDir, "codecarver");
            @out.WriteLine($"  stage   : {(stage.Name.Length == 0 ? "(single)" : stage.Name)}  "
                + $"[source-contents={(prune ? "carved" : "whole")}, header-contents={(pruneHeaders ? "carved" : "whole")}]");

            // Crash-safe: stage into a private dir, promote atomically only after every step succeeds.
            using var staged = StagedOutput.Begin(outDir);
            var stageDir = staged.Dir;
            CancelHook.Track(staged);

            // Emit, then close over what the emitted text USES: the link check reads the written code with its own
            // tokenizer, and a definition it finds used but left out (the graph missed that use: an unusual shape, a
            // macro) is rooted and the stage emitted again from the larger plan, until nothing is missing. So a stage
            // never ships a tree that fails to link over a use the check can see; what it had to add is counted by
            // cause (stageN.verify.keptByCheck.*), so the parser gap stays visible.
            EmitResult res;
            List<(string Rel, string Path)> verifyFiles;
            (LinkCheckResult R, List<LinkViolation> Hard, List<LinkViolation> NotBuiltOnly)? checkedAlready = null;
            // Cumulative per kind of stage: a later stage of the same kind starts from these roots, so it reports them too.
            var keptByCheck = checkCauses[kind];
            // Where a stage's time goes: stageN.time.<step>.ms, summed over the check rounds.
            var stageClock = System.Diagnostics.Stopwatch.StartNew();
            var stepIo = CodeCarver.Core.Util.IoMeter.Now();
            var stepCpu = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime;
            void Step(string step)
            {
                CpuAndIo($"{summaryStage}.", step, ref stepIo, ref stepCpu);
                var peak = TakePeakMb();
                var mkey = $"{summaryStage}.mem.{step}.peakMb";
                summary[mkey] = Math.Max(peak, summary.TryGetValue(mkey, out var mw) && mw is long ml ? ml : 0L);
                var akey = $"{summaryStage}.mem.{step}.allocatedMb";
                summary[akey] = TakeAllocatedMb() + (summary.TryGetValue(akey, out var aw) && aw is long al ? al : 0L);
                var lkey = $"{summaryStage}.mem.{step}.liveMb";   // the largest over the check rounds
                summary[lkey] = Math.Max(LiveMb($"{summaryStage}.{step}"), summary.TryGetValue(lkey, out var lw) && lw is long ll ? ll : 0L);
                if (step == "check")
                    foreach (var (k, v) in linkCache.Census())
                        summary[$"{summaryStage}.census.{k}"] = Math.Max(v, summary.TryGetValue($"{summaryStage}.census.{k}", out var cw) && cw is long cl ? cl : 0L);
                Progress($"{(stage.Name.Length == 0 ? "stage" : stage.Name)} {step}");
                var key = $"{summaryStage}.time.{step}.ms";
                summary[key] = (summary.TryGetValue(key, out var was) && was is long w ? w : 0L) + stageClock.ElapsedMilliseconds;
                stageClock.Restart();
            }
            var rounds = 0;
            IReadOnlyDictionary<string, long>? emittedBefore = null;
            for (var round = 0; ; round++)
            {
                rounds = round + 1;
                res = prune ? FileTreeEmitter.EmitPruned(splan, graph, dir, stageDir, kind == Stubbed ? StubOf : null, includeScan)
                            : FileTreeEmitter.Emit(splan.KeptFiles, splan.DroppedFiles, dir, stageDir, emittedBefore, includeScan);
                if (emittedBefore is not null) RemoveStale(stageDir, emittedBefore.Keys, res.Written);
                Step("emit");
                // The code plus the assembly files the infrastructure copy will carry (they define symbols C calls:
                // fast_copy in a .S), read from the tree: the infrastructure is copied once, after the plan settles.
                var droppedInfra = new HashSet<string>(InfraDropped(splan), StringComparer.Ordinal);
                var written = new HashSet<string>(res.Written, StringComparer.Ordinal);
                verifyFiles = res.Written.Select(r => (r, Path.Combine(stageDir, r)))
                    .Concat(asmFilesInTree.Select(f => (Rel: Path.GetRelativePath(dir, f).Replace('\\', '/'), Path: f))
                                          .Where(a => !droppedInfra.Contains(a.Rel) && !written.Contains(a.Rel)))
                    .ToList();
                if (!linkCheck || !closeOverEmit) break;
                checkedAlready = CheckEmitted(splan, verifyFiles, prune, res.Verbatim);
                Step("check");
                if (round >= MaxCheckRounds || checkedAlready.Value.Hard.Count == 0) break;
                var (add, kept) = RootsForMissing(splan, checkedAlready.Value.Hard, keptByCheck, verifyFiles);
                Step("rootsForMissing");
                if (add.Count == 0) break;
                foreach (var v in kept)
                    checkLog[kind].Add($"KEPT {v.Name}\tused {v.ReferencedIn}:{v.Line}\tdefined in {v.DefinedIn}:{v.DefinedLine}");
                checkRoots[kind].AddRange(add);
                stagePlans.Remove(kind);
                splan = PlanFor(kind);
                checkedAlready = null;
                // Whole files: the larger plan writes the same files and more, so the next round copies only the new ones
                // (on a network drive a round re-copied tens of thousands of files to add a few). Carved files are written
                // differently by a larger plan: a fresh tree.
                if (!prune) emittedBefore = res.Sizes;
                else
                {
                    try { Directory.Delete(stageDir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    Directory.CreateDirectory(stageDir);
                }
                Step("replan");
            }
            summary[$"{summaryStage}.checkRounds"] = rounds;
            keptByCheckLog.Clear();
            keptByCheckLog.AddRange(checkLog[kind]);
            // Keep-by-default: copy every non-code file verbatim so the output is a COMPLETE buildable project
            // (the only omissions are emitted code, proven-dead code, and auto-excluded non-inputs).
            var infra = InfrastructureEmitter.Copy(dir, stageDir, res.Written, InfraDropped(splan), excludeDirs, auxGlobs, pruneGarbage, observedRel, infraEarlier, treeFiles);
            Step("copyInfrastructure");
            summary[$"{summaryStage}.keptFiles"] = splan.KeptFiles.Count;
            summary[$"{summaryStage}.keptFilesSha"] = ListSha(splan.KeptFiles);
            summary[$"{summaryStage}.emittedFilesSha"] = ListSha(res.Written);
            summary[$"{summaryStage}.droppedFiles"] = splan.DroppedFiles.Count;
            summary[$"{summaryStage}.closureAddedFiles"] = splan.KeptFiles.Count - plan.KeptFiles.Count;
            var keptTotal = keptByCheck.Where(k => !k.Key.Contains('.')).Sum(k => k.Value);
            summary[$"{summaryStage}.verify.keptByCheck"] = keptTotal;
            foreach (var (cause, n) in keptByCheck) summary[$"{summaryStage}.verify.keptByCheck.{cause}"] = n;
            if (splan.KeptFiles.Count > plan.KeptFiles.Count)
                @out.WriteLine($"  closure : +{splan.KeptFiles.Count - plan.KeptFiles.Count} file(s) kept because code this stage writes uses them (the output must link)");
            if (keptTotal > 0)
                @out.WriteLine($"  closure : {keptTotal} use(s) the graph missed were found in the emitted code and kept ("
                    + string.Join(", ", keptByCheck.Where(k => !k.Key.Contains('.')).OrderBy(k => k.Key, StringComparer.Ordinal)
                                                   .Select(k => $"{k.Key} {k.Value}")) + "; see verify.txt)");
            if (prune)
            {
                // Source carving cuts unreached definitions out of kept .c files only; headers are never pruned.
                summary[$"{summaryStage}.sourceCarve.filesPruned"] = res.PrunedFiles;
                summary[$"{summaryStage}.sourceCarve.bytesRemoved"] = res.PrunedBytes;
                summary[$"{summaryStage}.stubUnexecuted"] = kind == Stubbed;
                if (kind == Stubbed)
                {
                    summary[$"{summaryStage}.stub.functions"] = res.StubbedFunctions;
                    summary[$"{summaryStage}.stub.traceNamesWithoutDefinition"] = traceNamesWithoutDefinition;
                    @out.WriteLine($"  stubs   : {res.StubbedFunctions} function(s) the run trace never executed kept as an endless-loop stub "
                        + $"({observedFunctions.Count} traced name(s)); only as safe as the trace is complete");
                    if (traceNamesWithoutDefinition > 0)
                        @out.WriteLine($"  stubs   : {traceNamesWithoutDefinition} traced name(s) match no definition in the tree (library code, or a "
                            + "rename CodeCarver does not follow: if one is yours, what ran under it may be stubbed)");
                    // What was stubbed and what the trace named but CodeCarver could not find, by name: to review locally.
                    var stubLines = new System.Text.StringBuilder();
                    stubLines.AppendLine("# CodeCarver stubUnexecuted: functions whose body became an endless loop (the run trace never named them),");
                    stubLines.AppendLine("# and traced names that match no definition (library code, a name built by a macro, or a rename not followed).");
                    foreach (var n in graph.Nodes.Where(n => n.Kind == NodeKind.Function && splan.IsKept(n.Id) && StubOf(n.Id) is not null)
                                          .OrderBy(n => n.FilePath, StringComparer.Ordinal).ThenBy(n => n.Span.StartLine))
                        stubLines.AppendLine($"STUB {n.Name}\t{n.FilePath}:{n.Span.StartLine}");
                    foreach (var u in unmappedTraceNames.OrderBy(x => x, StringComparer.Ordinal)) stubLines.AppendLine($"UNMAPPED {u}");
                    Directory.CreateDirectory(ccDir);
                    WriteArtifact(Path.Combine(ccDir, "stubs.txt"), stubLines.ToString(), "stubs");
                }
            }
            var carvedBytes = res.BytesWritten;
            var buildRequiredFiles = res.Written;
            // What this stage wrote: its own plan, after the check closed over it (review B11), not the reachability plan above.
            @out.WriteLine($"  files   : {splan.Stats.KeptFiles}/{splan.Stats.TotalFiles} kept, {splan.Stats.DroppedFiles} dropped");
            if (splan.DroppedFiles.Count > 0) @out.WriteLine("  dropped : " + Summarize(splan.DroppedFiles));
            @out.WriteLine($"  emitted : {res.FilesWritten} files -> {outDir}  [{(prune ? "intra-file (unused functions removed)" : "file-level (whole kept files)")}]");
            if (prune) @out.WriteLine("  note    : carveSourceFileContents is EXPERIMENTAL — always build-verify.");

            Step("stats");
            if (VerifyEmitted(splan, verifyFiles, ccDir, pruned: prune, checkedAlready)) verifyFailed = true;
            Step("verify");
            BuildOutputCases(splan, baseDir, outDir, ccDir, prune);
            Step("buildOutputCases");
            carvedBytes += infra.Bytes;
            var origTotal = originalCodeBytes + infra.Bytes;   // delta-neutral passthrough (both sides)
            if (infra.Count > 0)
                @out.WriteLine($"  passthru: {infra.Count:N0} non-code file(s) copied verbatim ({infra.Bytes:N0} B) — complete buildable project");
            if (infra.Garbage.Count > 0)
                @out.WriteLine($"  excluded: {infra.Garbage.Count:N0} non-input file(s) NOT copied ({infra.GarbageBytes:N0} B) — VCS/scratch/editor (forceKeepFiles to keep)");
            foreach (var w in infra.Warnings) err.WriteLine($"  warn    : {w}");

            // The size of each code file this stage wrote, for the summary's split by extension.
            var codeSizes = new Dictionary<string, long>(res.Sizes ?? new Dictionary<string, long>(), CodeCarver.Core.Util.PathComparer.Default);
            // What the stage rewrote, by path (the final write wins): with the list of what it wrote, the content key below.
            var contentSha = new Dictionary<string, string>(res.ContentSha ?? new Dictionary<string, string>(), CodeCarver.Core.Util.PathComparer.Default);
            var placeholders = PlaceholderTus(splan);
            foreach (var ph in placeholders)
            {
                var target = Path.Combine(stageDir, ph);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var text = PlaceholderText(ph);
                var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                File.WriteAllBytes(target, bytes);
                contentSha[ph] = CodeCarver.Core.Util.HashingStream.Of(bytes);
                carvedBytes += text.Length;
                codeSizes[ph] = text.Length;
            }
            if (placeholders.Count > 0)
                @out.WriteLine($"  placeholders: {placeholders.Count:N0} dropped file(s) the build compiled written as stand-ins (build files that list them keep working)");
            summary[$"{summaryStage}.placeholderFiles"] = placeholders.Count;
            var keptDirs = DirsNamedByBuildFiles(splan, stageDir);
            foreach (var d in keptDirs)
            {
                Directory.CreateDirectory(Path.Combine(stageDir, d));
                File.WriteAllText(Path.Combine(stageDir, d, ".keep"), "");
            }
            if (keptDirs.Count > 0)
                @out.WriteLine($"  dirs    : {keptDirs.Count:N0} emptied director(ies) a build file names kept (with a .keep file), e.g. {string.Join(", ", keptDirs.Take(3))}");
            summary[$"{summaryStage}.dirsKeptForBuildFiles"] = keptDirs.Count;

            Step("placeholders");
            // After the infrastructure copy: assembly, linker scripts and other text files seed what the header
            // carve must keep (review H1).
            if (pruneHeaders && lang is "c" or "cpp")
            {
                var keptBigAll = bigFiles.Select(b => b.Rel).Concat(denseFiles.Select(d => d.Rel)).Where(splan.KeptFiles.Contains).ToList();
                var keptBig = keptBigAll.Where(r => !includedFromOutside.Contains(r)).ToList();   // outside code uses their macros: whole
                // Why header carving moved the size or didn't: how many big headers it could touch, and what it cut.
                summary[$"{summaryStage}.headerCarve.bigHeadersKept"] = keptBigAll.Count;
                summary[$"{summaryStage}.headerCarve.wholeIncludedFromOutside"] = keptBigAll.Count - keptBig.Count;
                if (keptBig.Count > 0)
                {
                    // Names the carved tree can't show: what headers outside it name, and the build's -D values.
                    // Only the static carve reads them: the used-macros carve has what the compiles used.
                    HashSet<string> Elsewhere()
                    {
                        var elsewhere = new HashSet<string>(outsideNames, StringComparer.Ordinal);
                        foreach (var spec in buildCmds.SelectMany(c => c.Defines).Concat(defineSpecs))
                            foreach (var m in Identifier.EnumerateMatches(spec)) elsewhere.Add(spec.Substring(m.Index, m.Length));
                        return elsewhere;
                    }
                    // The -D values as #define lines ("F(a)=body" -> "#define F(a) body", "N" -> "#define N 1").
                    List<string> ElsewhereDefines()
                    {
                        var elsewhereDefines = new List<string>(outsideDefineTexts);
                        foreach (var spec in buildCmds.SelectMany(c => c.Defines).Concat(defineSpecs).Distinct(StringComparer.Ordinal))
                            elsewhereDefines.Add(spec.IndexOf('=') is var eq and > 0 ? $"#define {spec[..eq]} {spec[(eq + 1)..]}" : $"#define {spec} 1");
                        return elsewhereDefines;
                    }
                    void HcKey(string key, long value) => summary[$"{summaryStage}.headerCarve.{key}"] = value;
                    // The compiles said what they used: no model of the paste macros needed (docs/USED-MACROS.md). A kept
                    // source file no command compiles used macros nobody saw: then the stage models them itself.
                    // A kept one the build links (compiled code uses what only it defines) means the logs lack its compile.
                    // One kept only because a compiled file's call matches a name it also defines (another chip's variant)
                    // is never built: its macros don't matter to the build.
                    // The log's links settle it per file: one whose object no link takes (no input the log didn't write is
                    // named after it) is in the image only through an archive the log didn't build, and only if used.
                    bool IsUnit(string r) => usedTuExts.Any(e => r.EndsWith(e, StringComparison.OrdinalIgnoreCase));
                    var split = usedLogged is null ? default
                        : UncompiledUnits.Split(graph, splan, usedLogged.Contains, IsUnit,
                                                links?.UncompiledLinkedWhole(splan.KeptFiles.Where(f => IsUnit(f) && !usedLogged.Contains(f))),
                                                links?.ArchiveMayHoldUncompiled ?? true,
                                                id => rootSourceOf.GetValueOrDefault(id, "stage"));
                    var (keptWithout, keptVariants) = (split.Needed, split.Variants);
                    // Uncompiled files a named root is in, by what named it; and those no link can take, so not needed.
                    if (usedLogged is not null && split.NamedBy is { } namedBy)
                    {
                        foreach (var (src, count) in namedBy) HcKey($"namedRootFiles.{src}", count);
                        HcKey("namedRootFiles.notLinked", split.NamedRootNotLinked);
                    }
                    if (usedLogged is not null && keptWithout > 0)
                    {
                        HcKey("keptUnitsWithoutCommand.byRoot", split.ByRoot);
                        HcKey("keptUnitsWithoutCommand.byNamedRoot", split.ByNamedRoot);
                        HcKey("keptUnitsWithoutCommand.byCall", split.ByCall);
                        HcKey("keptUnitsWithoutCommand.byReference", split.ByReference);
                        HcKey("keptUnitsWithoutCommand.fromHeader", split.FromHeader);
                    }
                    if (usedMacros is not null) { HcKey("keptUnitsWithoutCommand", keptWithout); HcKey("keptUnitsNotBuilt", keptVariants); }
                    if (keptVariants > 0)
                        err.WriteLine($"  headers : {keptVariants:N0} kept source file(s) the build doesn't compile, kept for a name compiled code also defines: not built, so their macros aren't kept for them");
                    if (keptWithout > 0)
                        err.WriteLine($"  headers : {keptWithout:N0} kept source file(s) in no compile command define what compiled code uses: the used macros don't cover them, so the header carve models the paste macros itself");
                    var stageUsed = keptWithout > 0 ? null : usedMacros;
                    var hc = stageUsed is not null
                        ? HeaderCarver.CarveFromUsed(stageDir, keptBig, stageUsed, HcKey, usedFollow)
                        : HeaderCarver.Carve(stageDir, keptBig, Elsewhere(), HcKey, ElsewhereDefines(),
                                             TimeSpan.FromMinutes(cv.HeaderCarveMinutes ?? DefaultHeaderCarveMinutes));
                    summary[$"{summaryStage}.headerCarve.fromUsedMacros"] = stageUsed is not null ? 1 : 0;
                    summary[$"{summaryStage}.headerCarve.bytesBefore"] = hc.BytesBefore;
                    summary[$"{summaryStage}.headerCarve.bytesAfter"] = hc.BytesAfter;
                    summary[$"{summaryStage}.headerCarve.definesKept"] = hc.DefinesKept;
                    summary[$"{summaryStage}.headerCarve.definesDropped"] = hc.DefinesDropped;
                    summary[$"{summaryStage}.headerCarve.passes"] = hc.Passes;
                    summary[$"{summaryStage}.headerCarve.pasteMacros"] = hc.PasteMacros;
                    summary[$"{summaryStage}.headerCarve.forwardingMacros"] = hc.ForwardingMacros;
                    carvedBytes -= hc.BytesBefore - hc.BytesAfter;
                    foreach (var (rel, sha) in hc.ContentSha) contentSha[rel] = sha;
                    if (hc.BytesAfter != hc.BytesBefore)
                        foreach (var rel in keptBig) codeSizes[rel] = new FileInfo(Path.Combine(stageDir, rel)).Length;
                    if (hc.AbandonedIn is { } abandonedIn)
                    {
                        summary[$"{summaryStage}.headerCarve.abandonedIn"] = abandonedIn;
                        err.WriteLine((hc.AbandonedOverTime
                                ? $"  warn    : the header carve passed its time limit (headerCarveMinutes {cv.HeaderCarveMinutes ?? DefaultHeaderCarveMinutes}) in its {abandonedIn} "
                                : $"  warn    : the header carve passed its memory limit in its {abandonedIn} ({hc.AbandonedPrivateMb:N0} MB private) ")
                            + $"and left the {keptBig.Count} big header(s) whole; the rest of the stage goes on");
                    }
                    var hpct = hc.BytesBefore > 0 ? (double)(hc.BytesBefore - hc.BytesAfter) / hc.BytesBefore : 0;
                    @out.WriteLine($"  headers : {keptBig.Count} big header(s) carved — {hc.DefinesKept:N0} kept, {hc.DefinesDropped:N0} dropped; "
                        + $"{hc.BytesBefore:N0} B -> {hc.BytesAfter:N0} B ({hpct:0%} smaller)");
                }
            }

            summary[$"{summaryStage}.emittedContentSha"] = ContentSha(codeSizes.Keys, contentSha);
            Step("headerCarve");
            try { CancelHook.Promote(staged); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var torn = ex is PromoteFailedException { Torn: true };
                err.WriteLine($"  error   : carve succeeded ({res.FilesWritten} files staged) but writing {outDir} failed "
                    + $"({ex.GetType().Name}: {ex.Message}). " + (torn ? $"{outDir} is PARTIALLY updated — re-run." : $"{outDir} is unchanged.")
                    + " Usual cause: a process holding a file open inside it, or a transient AV/indexer lock.");
                diag.SetFailure(ex);
                return 1;
            }
            foreach (var (part, ms) in staged.PromoteMs) summary[$"{summaryStage}.promote.{part}.ms"] = ms;
            Step("promote");

            infraEarlier ??= (outDir, infra.Files.Where(r => !exts.Any(e => r.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
                                                  .ToHashSet(StringComparer.Ordinal));
            var saved = origTotal - carvedBytes;
            var pct = origTotal > 0 ? (double)saved / origTotal : 0;
            @out.WriteLine($"  size    : {origTotal:N0} B -> {carvedBytes:N0} B  ({pct:0%} smaller, saved {saved:N0} B)");
            summary[$"{summaryStage}.bytesBefore"] = origTotal;
            summary[$"{summaryStage}.bytesAfter"] = carvedBytes;
            summary[$"{summaryStage}.emittedCodeFiles"] = res.FilesWritten;
            summary[$"{summaryStage}.unchangedFiles"] = staged.UnchangedFiles;
            summary[$"{summaryStage}.infrastructureFiles"] = infra.Count;
            summary[$"{summaryStage}.infrastructureBytes"] = infra.Bytes;
            summary[$"{summaryStage}.infrastructureSlowestMs"] = infra.SlowestMs;
            summary[$"{summaryStage}.infrastructureSlowestBytes"] = infra.SlowestBytes;
            summary[$"{summaryStage}.emittedCodeBytes"] = res.BytesWritten;
            summary[$"{summaryStage}.garbageFilesExcluded"] = infra.Garbage.Count;
            // What the output's bytes are: code the build needs and infrastructure kept whole, each by extension.
            WriteByExtension(summary, $"{summaryStage}.bytesAfter.code",
                codeSizes.GroupBy(kv => Path.GetExtension(kv.Key).ToLowerInvariant(), StringComparer.Ordinal)
                         .Select(g => (g.Key, g.Count(), g.Sum(kv => kv.Value))));
            WriteByExtension(summary, $"{summaryStage}.bytesAfter.infrastructure",
                (infra.ByExtension ?? new Dictionary<string, (int, long)>()).Select(kv => (kv.Key, kv.Value.Files, kv.Value.Bytes)));
            @out.WriteLine($"  buckets : {buildRequiredFiles.Count:N0} required-to-build + {infra.Count:N0} infrastructure kept, "
                + $"{splan.DroppedFiles.Count:N0} dead-code" + (infra.Garbage.Count > 0 ? $" + {infra.Garbage.Count:N0} auto-excluded" : "") + " file(s) removed");

            // Always write report + manifest + resolved-config into codecarver/.
            Directory.CreateDirectory(ccDir);
            var report = CarveReport.Render(new CarveReport.Inputs(
                SourceRoot: dir, Roots: roots, BuildRequired: buildRequiredFiles, KeptCode: splan.KeptFiles,
                RemovedDeadCode: splan.DroppedFiles, Infrastructure: infra.Files, ExcludedDirs: excludeDirs,
                CodeBytesBefore: origTotal - infra.Bytes, CodeBytesAfter: carvedBytes - infra.Bytes,
                InfraBytes: infra.Bytes, InfraEnumerated: true, RemovedGarbage: infra.Garbage, GarbageBytes: infra.GarbageBytes,
                Observed: observedRel.ToList()));
            WriteArtifact(Path.Combine(ccDir, "report.txt"), report, "report");

            var manifest = new
            {
                codecarverVersion = Version(), root = dir, roots, lang,
                defines = defineSpecs.Distinct().ToArray(), closedWorld,
                stage = stage.Name, carveSourceFileContents = prune, carveHeaderFileContents = pruneHeaders,
                stats = new { splan.Stats.TotalNodes, splan.Stats.ReachedNodes, splan.Stats.DroppedNodes, splan.Stats.TotalFiles,
                    splan.Stats.KeptFiles, splan.Stats.DroppedFiles, originalBytes = origTotal, carvedBytes, savedBytes = saved },
                keptFiles = splan.KeptFiles, droppedFiles = splan.DroppedFiles, droppedCmm = cmmDropped, placeholderFiles = placeholders,
                // Written because kept code #includes them, though they hold no reached node (an .inc table, a
                // header in an excluded directory) — so every emitted file is in exactly one list.
                includeClosureFiles = buildRequiredFiles.Except(splan.KeptFiles, CodeCarver.Core.Util.PathComparer.Default)
                                                        .OrderBy(f => f, StringComparer.Ordinal).ToArray(),
                infrastructureFiles = infra.Files, removedGarbageFiles = infra.Garbage,
                observedFiles = observedRel.OrderBy(f => f, StringComparer.Ordinal).ToArray(),
            };
            WriteArtifact(Path.Combine(ccDir, "manifest.json"),
                System.Text.Json.JsonSerializer.Serialize(manifest, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), "manifest");
            WriteArtifact(Path.Combine(ccDir, "resolved-config.toml"), ResolvedConfigToml(stage), "config");
            WriteDecisions(ccDir, stage.Name, splan);
            WriteRepro(ccDir, splan);
            Step("artifacts");
            WriteSummary(ccDir);
        }
        Mark("emit");

        // --- Diagnostic stats (once; numbers only — feeds an auto-written crash package). ---
        diag.Set("totalNodes", s.TotalNodes);
        diag.Set("keptNodes", s.ReachedNodes);
        diag.Set("totalFiles", s.TotalFiles);
        diag.Set("keptFiles", s.KeptFiles);
        diag.Set("droppedFiles", s.DroppedFiles);
        diag.Set("observedFiles", observedRel.Count);
        diag.Set("rootsUnresolved", unresolvedRoots.Count);
        diag.Set("bigFilesKeptWhole", bigFiles.Count);
        diag.Set("denseHeadersKeptWhole", denseFiles.Count);
        diag.Set("symbolBudgetKeptWhole", budgetKept.Count);
        diag.Set("stages", cv.Stages.Count);
        diag.Set("verifyFailed", verifyFailed);
        diag.Set("exitCode", verifyFailed ? 3 : 0);
        diag.Event("run complete");

        return verifyFailed ? 3 : 0; // non-zero so the soundness check is usable as a CI gate
    }

    /// <summary>Up to three defined names close to each unresolved entry point: same name ignoring case, or edit
    /// distance ≤ 2 among names of similar length.</summary>
    /// <summary>Deletes what an earlier check round wrote that this round did not, so the stage tree is the one a fresh
    /// emit writes. A larger plan writes the same files and more, so this is rarely anything.</summary>
    /// <summary>The first 16 hex digits of the SHA-256 of a file list, sorted: two runs with the same value kept or wrote
    /// the same files, which equal counts alone don't show (a faster version must not change what it keeps).</summary>
    internal static string ListSha(IEnumerable<string> rels)
    {
        var sorted = rels.Select(r => r.Replace('\\', '/')).ToList();
        sorted.Sort(StringComparer.Ordinal);
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', sorted)));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>A hash of what a stage wrote, path and content: per sorted relative path, the SHA-256 of the bytes the carve
    /// wrote, or "=" for a file copied byte for byte from the source (the same bytes by construction, so nothing is read
    /// back). Two runs over the same tree with the same key wrote the same files with the same contents.</summary>
    internal static string ContentSha(IEnumerable<string> rels, IReadOnlyDictionary<string, string> rewritten)
    {
        var lines = rels.Select(r => (Rel: r.Replace('\\', '/'), Sha: rewritten.TryGetValue(r, out var s) ? s : "=")).ToList();
        lines.Sort((a, b) => StringComparer.Ordinal.Compare(a.Rel, b.Rel));
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', lines.Select(l => l.Rel + " " + l.Sha))));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>The commands to run the compiler on: each one once. Builds that compile a file with the same driver, directory
    /// and arguments (a library several targets link) would run the same command and get the same answer again.</summary>
    internal static List<CompileCommand> RunOnce(IEnumerable<CompileCommand> cmds)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return cmds.Where(c => seen.Add(string.Join('\0', new[] { c.Driver ?? "", c.Directory, c.File, c.Incomplete ? "1" : "0",
                                                                  string.Join('\0', c.AlternativeDirectories) }.Concat(c.Arguments)))).ToList();
    }

    /// <summary>Where a run stopped by memoryStopMb leaves its numbers: under outputDirectory/codecarver/.</summary>
    public const string StoppedSummaryFile = "stopped-summary.txt";

    /// <summary>The exit code of a run stopped by memoryStopMb.</summary>
    public const int StoppedForMemoryExit = 4;

    /// <summary>Ends the process; a test swaps it so the stop can be seen without ending the test host.</summary>
    public static Action<int> ExitProcess = Environment.Exit;

    static string Gb(long bytes) => $"{bytes / 1e9:N1} GB";

    static string MemoryLine(long priv, long workingSet, (long Total, long Free, long CommitFree)? machine)
        => $"private {Gb(priv)}, working set {Gb(workingSet)}"
           + (machine is { } m ? $", machine free {Gb(m.Free)} of {Gb(m.Total)}" + (m.CommitFree >= 0 ? $", commit room {Gb(m.CommitFree)}" : "") : "");

    static string SummaryValue(object? v) => v switch { bool b => b ? "true" : "false", null => "", _ => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "" };

    static long MachineMemoryMb()
    {
        try { return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024); }
        catch (InvalidOperationException) { return 0; }
    }

    static void RemoveStale(string outDir, IEnumerable<string> before, IReadOnlyList<string> now)
    {
        var keep = new HashSet<string>(now, CodeCarver.Core.Util.PathComparer.Default);
        foreach (var rel in before)
        {
            if (keep.Contains(rel)) continue;
            try
            {
                File.Delete(Path.Combine(outDir, rel));
                for (var d = Path.GetDirectoryName(Path.Combine(outDir, rel));
                     d is not null && d.Length > outDir.Length && !Directory.EnumerateFileSystemEntries(d).Any();
                     d = Path.GetDirectoryName(d))
                    Directory.Delete(d);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    static Dictionary<string, List<string>> NearMisses(CodeGraph graph, IReadOnlyList<string> wanted)
    {
        var r = wanted.ToDictionary(w => w, _ => new List<string>(), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in graph.Nodes)
        {
            if (n.Kind is not (NodeKind.Function or NodeKind.Global) || !seen.Add(n.Name)) continue;
            foreach (var w in wanted)
            {
                var list = r[w];
                if (list.Count >= 3 || Math.Abs(n.Name.Length - w.Length) > 2) continue;
                if (string.Equals(n.Name, w, StringComparison.OrdinalIgnoreCase) || Distance(n.Name, w) <= 2) list.Add(n.Name);
            }
        }
        return r;
    }

    static int Distance(string a, string b)
    {
        var d = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) d[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            var prev = d[0]; d[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cur = d[j];
                d[j] = Math.Min(Math.Min(d[j] + 1, d[j - 1] + 1), prev + (char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1));
                prev = cur;
            }
        }
        return d[b.Length];
    }

    /// <summary>Whether a full path is in a compiler/system include tree (never a missing dependency, nor code that
    /// uses the module). A workspace can live under one of those (a CI agent's work dir under ProgramData or /opt):
    /// the root is the product, not the system. Only paths under the root are exempt from a system dir holding it —
    /// the rest of /usr stays the system when the root is /usr/src/app, and a toolchain inside the root stays one.</summary>
    public static Func<string, bool> SystemPathTest(IEnumerable<string> systemDirs, string rootFull)
    {
        var rootFwd = CodeCarver.Core.Util.PathComparer.DirectoryPrefix(rootFull.Replace('\\', '/'), '/');
        var dirs = systemDirs.Select(sd => sd.Replace('\\', '/'))
                             .Select(sd => (Dir: sd, HoldsRoot: rootFwd.StartsWith(sd, StringComparison.OrdinalIgnoreCase))).ToList();
        return full =>
        {
            var fwd = full.Replace('\\', '/');
            var underRoot = fwd.StartsWith(rootFwd, StringComparison.OrdinalIgnoreCase);
            return dirs.Any(sd => fwd.StartsWith(sd.Dir, StringComparison.OrdinalIgnoreCase) && !(sd.HoldsRoot && underRoot));
        };
    }

    /// <summary>For absolute trace paths that miss the carve root, find the prefix most of them share once their
    /// tail is found under the root: "/build/agent/repo/src/a.c" with root/src/a.c present -> "/build/agent/repo".</summary>
    static string? SuggestPathMap(IReadOnlyList<string> misses, string rootFull)
    {
        var votes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in misses.Take(200))
        {
            var segs = m.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 1; i < segs.Length; i++)
            {
                string cand;
                try { cand = Path.Combine(rootFull, string.Join(Path.DirectorySeparatorChar, segs[i..])); } catch { continue; }
                if (!File.Exists(cand)) continue;
                var norm = m.Replace('\\', '/');
                var tail = "/" + string.Join('/', segs[i..]);
                var prefix = norm.EndsWith(tail, StringComparison.OrdinalIgnoreCase) ? norm[..^tail.Length] : null;
                if (!string.IsNullOrEmpty(prefix)) votes[prefix] = votes.GetValueOrDefault(prefix) + 1;
                break;
            }
        }
        return votes.Count == 0 ? null : votes.OrderByDescending(v => v.Value).First().Key;
    }

    /// <summary>
    /// Why the graph let each verify failure through — the part of the tool that missed it:
    /// <list type="bullet">
    /// <item><c>definitionNotRecognized</c>: the dropped file's definition never became a graph node (a parser
    ///   gap: an unusual definition shape, a macro-made definition, an inactive-looking #if region).</item>
    /// <item><c>definitionFileLocal</c>: it did, but only as a file-scope <c>static</c>, which a use from another
    ///   translation unit does not resolve to.</item>
    /// <item><c>useNotModelled</c> / <c>useInHeaderNotModelled</c>: the definition is in the graph, but nothing in
    ///   the referencing file has an edge to it (the use was not captured).</item>
    /// <item><c>useInUnparsedFile</c>: the use is in a file kept whole without parsing (over maxParseBytes, a
    ///   macro-dense header, a fragment, a parse timeout), whose uses are not extracted.</item>
    /// <item><c>useInUnreachedCode</c>: there is an edge, but only from code the carve did not reach.</item>
    /// <item><c>other</c>: none of these.</item>
    /// </list>
    /// </summary>
    public static Dictionary<LinkViolation, string> ClassifyViolations(CodeGraph graph, CarvePlan plan, IReadOnlyList<LinkViolation> hard,
                                                           IReadOnlySet<string> unparsed)
    {
        var cmp = CodeCarver.Core.Util.PathComparer.Default;
        // Keys normalised once to the platform path comparison, so every lookup below is a hash probe (review: a
        // scan per violation was O(violations x edges) on a large carve).
        var foldCase = cmp.Equals("A", "a");
        string P(string path) => foldCase ? path.ToUpperInvariant() : path;
        var names = hard.Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
        var refFiles = hard.Select(v => v.ReferencedIn).ToHashSet(cmp);
        var defs = new Dictionary<(string, string), bool>();   // (name, file) -> every definition is file-local
        var edgeFrom = new HashSet<(string, string)>();        // (referencing file, name): some node there has an edge to it
        var edgeFromReached = new HashSet<(string, string)>();
        foreach (var n in graph.Nodes)
        {
            if (n.Kind is NodeKind.Function or NodeKind.Global && names.Contains(n.Name) && n.FilePath is { } df)
            {
                var key = (n.Name, P(df));
                var local = (n.Flags & NodeFlags.FileLocal) != 0;
                defs[key] = defs.TryGetValue(key, out var was) ? was && local : local;
            }
            if (n.FilePath is not { } f || !refFiles.Contains(f)) continue;
            foreach (var e in graph.OutEdges(n.Id))
            {
                var t = graph.GetNode(e.To);
                if (t.Kind is not (NodeKind.Function or NodeKind.Global) || !names.Contains(t.Name)) continue;
                edgeFrom.Add((P(f), t.Name));
                if (plan.IsKept(n.Id)) edgeFromReached.Add((P(f), t.Name));
            }
        }

        bool Has(HashSet<(string, string)> set, string file, string name) => set.Contains((P(file), name));
        var result = new Dictionary<LinkViolation, string>();
        foreach (var v in hard)
        {
            var known = defs.TryGetValue((v.Name, P(v.DefinedIn)), out var allLocal);
            result[v] = !known ? "definitionNotRecognized"
                : allLocal ? "definitionFileLocal"
                : unparsed.Contains(v.ReferencedIn) ? "useInUnparsedFile"
                : !Has(edgeFrom, v.ReferencedIn, v.Name) ? (EmittedLinkCheck.IsHeader(v.ReferencedIn) ? "useInHeaderNotModelled" : "useNotModelled")
                : !Has(edgeFromReached, v.ReferencedIn, v.Name) ? "useInUnreachedCode"
                : "other";
        }
        return result;
    }

    // Human ETA from a seconds estimate. "?" when not yet computable (no throughput sample yet).
    static string FormatEta(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds)) return "?";
        var s = (long)Math.Round(seconds);
        if (s < 60) return $"~{s}s";
        if (s < 3600) return $"~{s / 60}m {s % 60:00}s";
        return $"~{s / 3600}h {(s % 3600) / 60:00}m";
    }

    /// <summary>
    /// Files and bytes by extension under <paramref name="prefix"/> (<c>.h.bytes</c>, <c>.h.files</c>): the twelve largest
    /// by bytes, the rest as <c>other</c>. An extension that is not short letters and digits counts as <c>other</c>, and no
    /// extension as <c>none</c>, so a key never carries a name from the tree.
    /// </summary>
    static void WriteByExtension(IDictionary<string, object?> summary, string prefix, IEnumerable<(string Ext, int Files, long Bytes)> rows)
    {
        var byName = new Dictionary<string, (int Files, long Bytes)>(StringComparer.Ordinal);
        foreach (var (ext, files, bytes) in rows)
        {
            var name = ext.Length == 0 ? "none" : SafeExtension.IsMatch(ext) ? ext[1..] : "other";
            byName[name] = byName.TryGetValue(name, out var had) ? (had.Files + files, had.Bytes + bytes) : (files, bytes);
        }
        var ordered = byName.OrderByDescending(kv => kv.Value.Bytes).ThenBy(kv => kv.Key, StringComparer.Ordinal).ToList();
        var shown = ordered.Where(kv => kv.Key != "other").Take(12).ToList();
        var rest = ordered.Except(shown).ToList();
        foreach (var (name, (files, bytes)) in shown)
        {
            summary[$"{prefix}.{name}.bytes"] = bytes;
            summary[$"{prefix}.{name}.files"] = files;
        }
        if (rest.Count > 0)
        {
            summary[$"{prefix}.other.bytes"] = rest.Sum(kv => kv.Value.Bytes);
            summary[$"{prefix}.other.files"] = rest.Sum(kv => kv.Value.Files);
        }
    }

    static readonly System.Text.RegularExpressions.Regex SafeExtension = new(@"^\.[a-z0-9]{1,8}$");

    static string Summarize(IReadOnlyList<string> files, int max = 12)
        => files.Count <= max
            ? string.Join(", ", files)
            : string.Join(", ", files.Take(max)) + $", … (+{files.Count - max} more)";

    // Reconstruct the command line for the diagnostic package with all VALUES elided — the source path
    // (positional), --out/--build-log/etc. paths, and the --roots symbol names must not ship. Keeps the flag
    // names and structure so a developer can see exactly what was run without any proprietary identifiers.
    // Value-carrying flags: the argument is elided (a path or a symbol list); the flag NAME is kept (which
    // options were used is the useful, non-sensitive signal).
    static string SanitizeCommandLine(string[] a)
    {
        var valueFlags = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)
        {
            // Only the value-carrying flags the CLI still accepts (inputs/tuning moved to --config, whose path is
            // elided too). The config FILE's contents are never read into the diagnostic .zip, so no values leak.
            "--config", "--stage", "--why",
        };
        var sb = new System.Text.StringBuilder("carve <source>");
        for (var i = 2; i < a.Length; i++)   // a[0]="carve", a[1]=source dir (already shown as <source>)
        {
            var t = a[i];
            if (t.StartsWith("--", StringComparison.Ordinal))
            {
                sb.Append(' ').Append(t);
                if (valueFlags.Contains(t) && i + 1 < a.Length) { sb.Append(" <elided>"); i++; }
            }
            else sb.Append(" <arg>");
        }
        return sb.ToString();
    }

    // Classify the source root for diagnostics WITHOUT leaking the path: local drive (a bare drive letter isn't
    // sensitive), a UNC network share, or a WSL mount. Enough to reason about I/O behavior; nothing identifying.
    static string ClassifyRoot(string d)
    {
        try
        {
            if (d.StartsWith(@"\\", StringComparison.Ordinal) || d.StartsWith("//", StringComparison.Ordinal))
                return "UNC network share";
            var full = System.IO.Path.GetFullPath(d);
            if (full.StartsWith("/mnt/", StringComparison.OrdinalIgnoreCase)) return "WSL-mounted drive";
            var root = System.IO.Path.GetPathRoot(full);
            return string.IsNullOrEmpty(root) ? "relative path" : $"local drive {root}";
        }
        catch { return "unclassified"; }
    }

    // The compiler's own --version banner (first non-empty line) — a source-free way to tie a build/config
    // issue to a specific toolchain. Best-effort and BOUNDED: a missing binary or a hang yields null, never a
    // crash or a stuck process (5 s cap, then killed). Only ever run on a compiler the user explicitly named.
    static string? ToolchainVersion(string compiler)
    {
        try
        {
            var exe = File.Exists(compiler) ? Path.GetFullPath(compiler) : compiler; // resolve relative; bare name hits PATH
            var psi = new System.Diagnostics.ProcessStartInfo(exe)
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add("--version");
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return null;
            // Both pipes read concurrently, so the timeout applies and a full stderr can't deadlock (review RB3).
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(5000)) { try { p.Kill(entireProcessTree: true); } catch { /* ignore */ } return null; }
            p.WaitForExit();
            var outp = outTask.Result;
            var errp = errTask.Result;
            var text = string.IsNullOrWhiteSpace(outp) ? errp : outp; // some toolchains print --version to stderr
            return text.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();
        }
        catch { return null; }
    }

}

// Ambient handle to the active run's diagnostic collector so the top-level exception handler can write a
// failure package without threading the report object out of the carve. Single-threaded CLI: one run, one
// report; set at the start of the carve.
static class DiagState
{
    // Per thread: a carve runs start-to-finish on one thread, and in-process callers (the test suite) run
    // carves in parallel — a shared static let one run's crash package carry another run's report (review TS8).
    [ThreadStatic] public static DiagnosticReport? Report;
    [ThreadStatic] public static string? Path;
    /// <summary>Where an auto-written package lands when the user gave no --diag path (unhandled crash, or
    /// --diag-repro/--diag-verbose used alone). Session-stamped; set at the start of the carve.</summary>
    [ThreadStatic] public static string? DefaultPath;
}
