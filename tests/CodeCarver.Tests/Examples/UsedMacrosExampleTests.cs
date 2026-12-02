using Xunit;

namespace CodeCarver.Tests.Examples;

/// <summary>
/// examples/used-macros: a build captured with the -dU collector (collect/du-wrap.sh) on a Linux build machine.
/// run.sh builds it with real gcc, carves it and builds and runs every carved stage (CI's horror job); this carves from
/// the checked-in capture anywhere and pins what the max stage's register header keeps.
/// </summary>
public sealed class UsedMacrosExampleTests
{
    sealed class Run : ExampleRun { public Run(string? buildSection = null, Action<string>? before = null) : base("used-macros", buildSection, before) { } }

    // What the build's compiles used: the paste macros, the UART fields uart.c pastes, and the two block bases the
    // preprocessed memmap.txt.in names.
    static readonly string[] Used =
    {
        "KQ_CAT", "KQ_REG", "KQ_SHIFT", "KQ_MASK", "KQ_FIELD", "KQ_BLK_UART", "KQ_BLK_SPI", "KQ_UART_CTRL_OFF",
        "KQ_UART_CTRL_EN_SHFT", "KQ_UART_CTRL_EN_BMSK", "KQ_UART_CTRL_MODE_SHFT", "KQ_UART_CTRL_MODE_BMSK",
    };

    static string[] Defines(string header) =>
        File.ReadAllLines(header).Where(l => l.StartsWith("#define ", StringComparison.Ordinal))
            .Select(l => l[8..].Split(' ', '(')[0]).ToArray();

    [Fact]
    public void TheCapturedBuild_KeepsExactlyWhatItsCompilesUsed()
    {
        using var r = new Run();
        Assert.True(r.Code == 0, r.Output);
        Assert.Contains("3 of 3 compile command(s) covered", r.Output);
        Assert.Contains("world.usedMacros.trusted = 1", r.Summary("max"));
        Assert.Equal(Used.Append("KQ_REGS_H").Order(StringComparer.Ordinal),
                     Defines(r.Carved("max", "inc/kq_regs.h")).Order(StringComparer.Ordinal));
        Assert.Equal(File.ReadAllText(Path.Combine(r.Dir, "src", "inc", "kq_regs.h")), File.ReadAllText(r.Carved("safe", "inc/kq_regs.h")));
    }

    /// <summary>A Clang build's route: pp-trace, run here on the log's commands, says the same names as -dU said.</summary>
    [SkippableFact]
    public void PpTraceOnTheLog_KeepsWhatTheCompilesUsed()
    {
        var exe = CodeCarver.Tests.Preprocess.PpTraceTests.Find();
        Skip.If(exe is null, "pp-trace (LLVM) not installed");
        using var r = new Run($"[builds.main]\nbuildLogs = [\"inputs/build.log\"]\nppTrace = \"{exe!.Replace('\\', '/')}\"\n"
                              + "ppTraceArgs = [\"-w\"]\nppTraceDropOptions = [\"-fkq-never-*\"]\n");
        Assert.True(r.Code == 0, r.Output);
        Assert.Contains("3 of 3 compile command(s) ran clean", r.Output);
        Assert.Contains("world.ppTrace.trusted = 1", r.Summary("max"));
        Assert.Contains("world.ppTrace.args = 1", r.Summary("max"));
        Assert.Contains("world.ppTrace.dropped.patternsUnused = 1", r.Summary("max"));
        Assert.Equal(Used.Append("KQ_REGS_H").Order(StringComparer.Ordinal),
                     Defines(r.Carved("max", "inc/kq_regs.h")).Order(StringComparer.Ordinal));
    }

    /// <summary>The names cover what the carve keeps: a source file no command compiles doesn't stop them while the carve
    /// drops it (a tree holds many a build never compiles), nor while a root names it but the link can't take it (another
    /// target's entry point), and makes the header carve model the macros once the link takes its object.</summary>
    [Fact]
    public void ASourceFileInNoCommand_MattersOnlyWhenKept()
    {
        const string Spare = "#include \"kq_regs.h\"\nunsigned kq_spare(void) { return KQ_SPI_CTRL_OFF; }\n";
        using (var dropped = new Run(before: d => File.WriteAllText(Path.Combine(d, "src", "spare.c"), Spare)))
        {
            Assert.True(dropped.Code == 0, dropped.Output);
            Assert.Contains("world.usedMacros.unitsWithoutCommand = 1", dropped.Summary("max"));
            Assert.Contains("headerCarve.keptUnitsWithoutCommand = 0", dropped.Summary("max"));
            Assert.Contains("headerCarve.fromUsedMacros = 1", dropped.Summary("max"));
            Assert.DoesNotContain("KQ_SPI_CTRL_OFF", Defines(dropped.Carved("max", "inc/kq_regs.h")));
        }
        void Named(string d)
        {
            File.WriteAllText(Path.Combine(d, "src", "spare.c"), Spare);
            var cfg = Path.Combine(d, "carve.toml");
            File.WriteAllText(cfg, File.ReadAllText(cfg).Replace("entryPoints = [\"main\"]", "entryPoints = [\"main\", \"kq_spare\"]"));
        }
        using (var notLinked = new Run(before: Named))
        {
            Assert.True(notLinked.Code == 0, notLinked.Output);
            Assert.Contains("headerCarve.keptUnitsWithoutCommand = 0", notLinked.Summary("max"));
            Assert.Contains("headerCarve.namedRootFiles.config = 1", notLinked.Summary("max"));
            Assert.Contains("headerCarve.namedRootFiles.notLinked = 1", notLinked.Summary("max"));
            Assert.Contains("headerCarve.fromUsedMacros = 1", notLinked.Summary("max"));
        }
        // The link takes a spare.o the log didn't write (an incremental build skipped its compile): it's in the image.
        using var kept = new Run(before: d =>
        {
            Named(d);
            var log = Path.Combine(d, "inputs", "build.log");
            File.WriteAllText(log, File.ReadAllText(log).Replace("/obj/dma.o\ngcc -E", "/obj/dma.o /build/used-macros/obj/spare.o\ngcc -E"));
        });
        Assert.True(kept.Code == 0, kept.Output);
        Assert.Contains("link.inputsNotFromLog = 1", kept.Summary("max"));
        Assert.Contains("headerCarve.keptUnitsWithoutCommand = 1", kept.Summary("max"));
        Assert.Contains("headerCarve.fromUsedMacros = 0", kept.Summary("max"));
        Assert.Contains("KQ_SPI_CTRL_OFF", Defines(kept.Carved("max", "inc/kq_regs.h")));
    }

    /// <summary>Several logs: each is checked on its own, so the keys say which one links an object it never compiled
    /// (a partial log), which the combined count can't.</summary>
    [Fact]
    public void SeveralLogs_EachSaysWhetherItIsWhole()
    {
        using var r = new Run("[builds.main]\nbuildLogs = [\"inputs/build.log\", \"inputs/partial.log\"]\nusedMacros = [\"inputs/du\"]\n", d =>
        {
            File.WriteAllText(Path.Combine(d, "src", "spare.c"), "unsigned kq_spare(void) { return 0; }\n");
            var log = File.ReadAllText(Path.Combine(d, "inputs", "build.log"));
            File.WriteAllText(Path.Combine(d, "inputs", "partial.log"),
                log.Replace("/obj/dma.o\ngcc -E", "/obj/dma.o /build/used-macros/obj/spare.o\ngcc -E"));
        });
        Assert.True(r.Code == 0, r.Output);
        var s = r.Summary("max");
        Assert.Contains("buildLog.1.inputsNotFromLog = 0", s);
        Assert.Contains("buildLog.2.inputsNotFromLog = 1", s);
        Assert.Contains("buildLog.2.links = 1", s);
        Assert.Contains("link.logsNotWhole = 1", s);
        Assert.Contains("build log 2 ('", r.Output);
    }

    /// <summary>A log whose links take an object no source in the tree is named for (shipped built, a vendor blob): not a
    /// partial log, so it isn't counted as one or warned about.</summary>
    [Fact]
    public void ALogLinkingAPrebuiltObject_ReadsAsWhole()
    {
        using var r = new Run("[builds.main]\nbuildLogs = [\"inputs/build.log\", \"inputs/blob.log\"]\nusedMacros = [\"inputs/du\"]\n", d =>
        {
            var log = File.ReadAllText(Path.Combine(d, "inputs", "build.log"));
            File.WriteAllText(Path.Combine(d, "inputs", "blob.log"),
                log.Replace("/obj/dma.o\ngcc -E", "/obj/dma.o /build/used-macros/obj/kq_vendor_blob.o\ngcc -E"));
        });
        Assert.True(r.Code == 0, r.Output);
        var s = r.Summary("max");
        Assert.Contains("buildLog.2.inputsNotFromLog = 1", s);
        Assert.Contains("buildLog.2.inputsWithSourceInTree = 0", s);
        Assert.Contains("link.logsNotWhole = 0", s);
        Assert.Contains("link.logsLinkingOnlyPrebuilt = 1", s);
        Assert.DoesNotContain("WARNING - build log 2", r.Output);
    }

    /// <summary>A link run by a toolchain installed in the tree takes its crt start object, and a tree source has the
    /// same name: the toolchain's own file, not a compile the log skipped, so the log reads as whole.</summary>
    [Fact]
    public void ALogLinkingTheToolchainsOwnObject_ReadsAsWhole()
    {
        using var r = new Run("[builds.main]\nbuildLogs = [\"inputs/build.log\", \"inputs/crt.log\"]\nusedMacros = [\"inputs/du\"]\n", d =>
        {
            var log = File.ReadAllText(Path.Combine(d, "inputs", "build.log"));
            File.WriteAllText(Path.Combine(d, "inputs", "crt.log"), log
                .Replace("gcc -o /build/used-macros/obj/app", "/build/used-macros/src/tools/kq-gcc/bin/gcc -o /build/used-macros/obj/app "
                                                             + "/build/used-macros/src/tools/kq-gcc/lib/kq_crt0.o"));
            File.WriteAllText(Path.Combine(d, "src", "kq_crt0.S"), "  .text\n");
        });
        Assert.True(r.Code == 0, r.Output);
        var s = r.Summary("max");
        Assert.True(s.Contains("buildLog.2.inputsFromToolchain = 1"), s + r.Output);
        Assert.True(s.Contains("buildLog.2.inputsNotFromLog = 0"), s + r.Output);
        Assert.Contains("link.logsNotWhole = 0", s);
        Assert.DoesNotContain("WARNING - build log 2", r.Output);
    }

    /// <summary>An assembler source built in two steps, preprocessed to a .i by a redirect and that .i assembled: the
    /// object is the log's own, so the log reads as whole.</summary>
    [Fact]
    public void ATwoStepAssemble_WritesItsObject()
    {
        using var r = new Run("[builds.main]\nbuildLogs = [\"inputs/build.log\", \"inputs/asm.log\"]\nusedMacros = [\"inputs/du\"]\n", d =>
        {
            var log = File.ReadAllText(Path.Combine(d, "inputs", "build.log"));
            File.WriteAllText(Path.Combine(d, "inputs", "asm.log"), log.Replace("gcc -o /build/used-macros/obj/app",
                "gcc -E -x assembler-with-cpp -Iinc kq_start.s > /build/used-macros/obj/kq_start.i\n"
                + "gcc -x assembler -c /build/used-macros/obj/kq_start.i -o /build/used-macros/obj/kq_start.o\n"
                + "gcc -o /build/used-macros/obj/app /build/used-macros/obj/kq_start.o"));
            File.WriteAllText(Path.Combine(d, "src", "kq_start.s"), "  .globl kq_start\nkq_start:\n");
        });
        Assert.True(r.Code == 0, r.Output);
        var s = r.Summary("max");
        Assert.True(s.Contains("buildLog.2.inputsNotFromLog = 0"), s + r.Output);
        Assert.Contains("link.logsNotWhole = 0", s);
        Assert.DoesNotContain("WARNING - build log 2", r.Output);
    }

    /// <summary>A <c>-l</c> library the link's <c>--sysroot</c> holds is the toolchain's, though the build's own -L
    /// directories don't have it; one found nowhere is named as a library, not as a file with a source in the tree.</summary>
    [Fact]
    public void ALibraryInTheSysroot_IsTheToolchains()
    {
        const string Cfg = "[builds.main]\nbuildLogs = [\"inputs/build.log\", \"inputs/rt.log\"]\nusedMacros = [\"inputs/du\"]\n";
        void Log(string d)
        {
            var log = File.ReadAllText(Path.Combine(d, "inputs", "build.log"));
            File.WriteAllText(Path.Combine(d, "inputs", "rt.log"), log.Replace("/obj/dma.o\ngcc -E",
                "/obj/dma.o --sysroot=/build/used-macros/src/tools/kq-sys -L/build/used-macros/obj -lkq_rt\ngcc -E"));
        }
        using (var r = new Run(Cfg, d =>
               {
                   Log(d);
                   Directory.CreateDirectory(Path.Combine(d, "src", "tools", "kq-sys", "lib", "kq-v7"));
                   File.WriteAllText(Path.Combine(d, "src", "tools", "kq-sys", "lib", "kq-v7", "libkq_rt.a"), "!<arch>\n");
               }))
        {
            Assert.True(r.Code == 0, r.Output);
            var s = r.Summary("max");
            Assert.True(s.Contains("buildLog.2.inputsFromToolchain = 1"), s + r.Output);
            Assert.Contains("buildLog.2.inputsNotFromLog = 0", s);
            Assert.Contains("link.logsNotWhole = 0", s);
        }
        using var missing = new Run(Cfg, Log);
        Assert.True(missing.Code == 0, missing.Output);
        Assert.Contains("link.logsNotWhole = 1", missing.Summary("max"));
        Assert.Matches(@"its links take 1 -l librar\(ies\) found nowhere[^\r\n]*They are: -lkq_rt \(found nowhere\)\.", missing.Output);
    }

    /// <summary>A tool kept beside the build's output (its directory holds what the build writes) isn't a toolchain
    /// install, so an object the log didn't compile there still counts: the log is partial.</summary>
    [Fact]
    public void AToolBesideTheOutput_DoesNotHideAPartialLog()
    {
        using var r = new Run("[builds.main]\nbuildLogs = [\"inputs/build.log\", \"inputs/part.log\"]\nusedMacros = [\"inputs/du\"]\n", d =>
        {
            var log = File.ReadAllText(Path.Combine(d, "inputs", "build.log"));
            File.WriteAllText(Path.Combine(d, "inputs", "part.log"), log
                .Replace("gcc -O0 -Wall -Iinc -MMD -c dma.c -o /build/used-macros/obj/dma.o\n", "")
                .Replace("gcc -o /build/used-macros/obj/app", "/build/used-macros/obj/kq-ld -o /build/used-macros/obj/app"));
        });
        Assert.True(r.Code == 0, r.Output);
        Assert.Contains("buildLog.2.inputsFromToolchain = 0", r.Summary("max"));
        Assert.Contains("link.logsNotWhole = 1", r.Summary("max"));
    }

    /// <summary>A partial log's warning names the inputs it counted (local output only).</summary>
    [Fact]
    public void APartialLogsWarning_NamesItsInputs()
    {
        using var r = new Run("[builds.main]\nbuildLogs = [\"inputs/build.log\", \"inputs/part.log\"]\nusedMacros = [\"inputs/du\"]\n", d =>
        {
            var log = File.ReadAllText(Path.Combine(d, "inputs", "build.log"));
            File.WriteAllText(Path.Combine(d, "inputs", "part.log"), log.Replace("gcc -O0 -Wall -Iinc -MMD -c dma.c -o /build/used-macros/obj/dma.o\n", ""));
        });
        Assert.True(r.Code == 0, r.Output);
        Assert.Contains("buildLog.2.inputsWithSourceInTree = 1", r.Summary("max"));
        Assert.Contains("WARNING - build log 2", r.Output);
        Assert.Matches(@"They are: [^\r\n]*dma\.o\.", r.Output);
    }

    /// <summary>Another chip's variant of a compiled function: kept, since the carve resolves the call by name, but the
    /// build compiles the other one, so the stage still carves from the names and drops what only the variant uses.</summary>
    [Fact]
    public void AVariantNoCommandCompiles_DoesNotStopTheNames()
    {
        using var r = new Run(before: d => File.WriteAllText(Path.Combine(d, "src", "uart_b.c"),
            "#include \"kq_regs.h\"\nunsigned kq_uart_setup(void) { return KQ_SPI_CTRL_OFF; }\n"));
        Assert.True(r.Code == 0, r.Output);
        Assert.Contains("headerCarve.keptUnitsNotBuilt = 1", r.Summary("max"));
        Assert.Contains("headerCarve.keptUnitsWithoutCommand = 0", r.Summary("max"));
        Assert.Contains("headerCarve.fromUsedMacros = 1", r.Summary("max"));
        Assert.True(File.Exists(r.Carved("max", "uart_b.c")));
        Assert.DoesNotContain("KQ_SPI_CTRL_OFF", Defines(r.Carved("max", "inc/kq_regs.h")));
    }

    /// <summary>A source file no command compiles but one that does #includes: pp-trace read it in that compile, so its
    /// macros are among the names and the stage still carves from them.</summary>
    [SkippableFact]
    public void PpTrace_ASourceFileACompileIncludes_IsCovered()
    {
        var exe = CodeCarver.Tests.Preprocess.PpTraceTests.Find();
        Skip.If(exe is null, "pp-trace (LLVM) not installed");
        using var r = new Run($"[builds.main]\nbuildLogs = [\"inputs/build.log\"]\nppTrace = \"{exe!.Replace('\\', '/')}\"\n"
                              + "ppTraceArgs = [\"-w\"]\nppTraceDropOptions = [\"-fkq-never-*\"]\n", d =>
        {
            File.WriteAllText(Path.Combine(d, "src", "part.c"), "unsigned kq_part(void) { return KQ_SPI_CTRL_OFF; }\n");
            File.AppendAllText(Path.Combine(d, "src", "uart.c"), "\n#include \"part.c\"\n");
        });
        Assert.True(r.Code == 0, r.Output);
        Assert.Contains("world.ppTrace.unitsWithoutCommand = 1", r.Summary("max"));
        Assert.Contains("world.ppTrace.unitsWithoutCommandRead = 1", r.Summary("max"));
        Assert.Contains("headerCarve.keptUnitsWithoutCommand = 0", r.Summary("max"));
        Assert.Contains("headerCarve.fromUsedMacros = 1", r.Summary("max"));
        Assert.Contains("KQ_SPI_CTRL_OFF", Defines(r.Carved("max", "inc/kq_regs.h")));
    }

    /// <summary>Without the files the static carve models the paste macros itself: sound, and on this sample it also
    /// keeps the DMA fields behind dma.c's #if KQ_HAS_DMA, which this configuration turns off.</summary>
    [Fact]
    public void WithoutTheFiles_TheStaticCarveKeepsMore()
    {
        using var r = new Run("[builds.main]\nbuildLogs = [\"inputs/build.log\"]\n");
        Assert.True(r.Code == 0, r.Output);
        var kept = Defines(r.Carved("max", "inc/kq_regs.h"));
        Assert.Superset(Used.ToHashSet(), kept.ToHashSet());
        Assert.Contains("KQ_DMA_CFG_BURST_SHFT", kept);
    }
}
