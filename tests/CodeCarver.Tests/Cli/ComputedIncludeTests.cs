using CodeCarver.Core.Preprocess;
using Xunit;

namespace CodeCarver.Tests.Cli;

public class ComputedIncludeTests
{
    const string Main = "#include <stdio.h>\n#define STR(x) #x\n#define XSTR(x) STR(x)\n#define IMPL_FILE impl/IMPL_NAME.c\n"
                      + "#include XSTR(IMPL_FILE)\nint main(void){ printf(\"%d\n\", impl_helper()); return 0; }\n";

    // Review E3: the .c a computed #include names was dropped.
    [Fact]
    public void ComputedIncludeOfAC_File_NamedByADashD_IsKept()
    {
        using var t = new TreeCarve()
            .W("main.c", Main)
            .W("impl/engine.c", "int impl_helper(void){ return 3; }\n")
            .W("impl/other.c", "int other_helper(void){ return 4; }\n");
        t.Compile("main.c", "-DIMPL_NAME=engine");
        var r = t.Carve();
        Assert.True(r.Code == 0, r.Out + r.Err);
        Assert.True(t.Kept("impl/engine.c"), r.Out + r.Err);
        Assert.False(t.Kept("impl/other.c"), r.Out + r.Err);
    }

    // A tree macro whose value isn't followed stands for any name: every file it could be stays.
    [Fact]
    public void ComputedInclude_ThroughAMacroDefinedElsewhere_KeepsEveryMatch()
    {
        using var t = new TreeCarve()
            .W("config.h", "#define IMPL_NAME engine\n")
            .W("main.c", "#include \"config.h\"\n" + Main)
            .W("impl/engine.c", "int impl_helper(void){ return 3; }\n")
            .W("lib/unrelated.c", "int unrelated(void){ return 4; }\n");
        t.Compile("main.c");
        var r = t.Carve();
        Assert.True(r.Code == 0, r.Out + r.Err);
        Assert.True(t.Kept("impl/engine.c"), r.Out + r.Err);
        Assert.False(t.Kept("lib/unrelated.c"), r.Out + r.Err);
    }

    // The same at graph level, where the verify's fallback (which finds impl_helper's file by name) can't hide it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ComputedInclude_IsAnIncludeEdge(bool dashD)
    {
        var files = new List<(string, string)>
        {
            ("main.c", (dashD ? "" : "#include \"config.h\"\n") + Main),
            ("impl/engine.c", "int impl_helper(void){ return 3; }\n"),
            ("lib/unrelated.c", "int unrelated(void){ return 4; }\n"),
        };
        if (!dashD) files.Add(("config.h", "#define IMPL_NAME engine\n"));
        using var fe = new CodeCarver.Frontend.CFrontEnd();
        if (dashD) fe.CommandLineMacros = CommandLineMacros.FromSpecs(new[] { "IMPL_NAME=engine" });
        var graph = fe.BuildGraph(files);
        var main = graph.Nodes.Single(n => n.Kind == CodeCarver.Core.Graph.NodeKind.File && n.Name == "main.c").Id;
        var included = graph.OutEdges(main).Where(e => e.Kind == CodeCarver.Core.Graph.EdgeKind.Includes)
                            .Select(e => graph.GetNode(e.To).Name).ToList();
        Assert.Contains("impl/engine.c", included);
        Assert.DoesNotContain("lib/unrelated.c", included);
    }

    // A header named only by a -D string value (escaped in one command, bare in another): it was cut, and the build failed.
    [Fact]
    public void ComputedInclude_OfAHeaderNamedByADashDString_IsKept()
    {
        using var t = new TreeCarve()
            .W("main.c", "#include KQ_BOARD_HDR\nint main(void){ return KQ_BOARD_ID; }\n")
            .W("other.c", "int kq_other(void){ return 1; }\n")
            .W("inc/kq_board_a.h", "#define KQ_BOARD_ID 7\n")
            .W("inc/kq_board_b.h", "#define KQ_BOARD_OTHER 9\n");
        t.Compile("main.c", $"-I{t.S("inc")} -DKQ_BOARD_HDR=\\\"kq_board_a.h\\\"");
        t.Compile("other.c", $"-I{t.S("inc")} -DKQ_BOARD_HDR=\"kq_board_a.h\"");
        var r = t.Carve();
        Assert.True(r.Code == 0, r.Out + r.Err);
        Assert.True(t.Kept("inc/kq_board_a.h"), r.Out + r.Err);
        Assert.False(t.Kept("inc/kq_board_b.h"), r.Out + r.Err);
        Assert.Contains("includes.computedUnresolved = 0", t.Summary);
    }

    // From a kept header, with the value bare after the shell took the quotes: the header and what only it includes stay.
    [Fact]
    public void ComputedInclude_FromAHeader_OfABareDashDValue_KeepsTheHeadersChain()
    {
        using var t = new TreeCarve()
            .W("main.c", "#include \"kq_glue.h\"\nint main(void){ return KQ_INNER_ID; }\n")
            .W("inc/kq_glue.h", "#include KQ_BOARD_HDR2\n")
            .W("inc/kq_board_c.h", "#include \"kq_inner.h\"\n")
            .W("inc/kq_inner.h", "#define KQ_INNER_ID 5\n")
            .W("inc/kq_spare.h", "#define KQ_SPARE 1\n");
        t.Compile("main.c", $"-I{t.S("inc")} -DKQ_BOARD_HDR2=\"kq_board_c.h\"");
        var r = t.Carve();
        Assert.True(r.Code == 0, r.Out + r.Err);
        Assert.True(t.Kept("inc/kq_board_c.h"), r.Out + r.Err);
        Assert.True(t.Kept("inc/kq_inner.h"), r.Out + r.Err);
        Assert.False(t.Kept("inc/kq_spare.h"), r.Out + r.Err);
        Assert.Contains("includes.computedUnresolved = 0", t.Summary);
    }

    // A macro the carve sees no value for: the include may be any file, so it no longer drops the one the build opened.
    [Fact]
    public void ComputedInclude_ThatNamesNoHeader_KeepsWhatItMayBe_AndSaysSo()
    {
        using var t = new TreeCarve()
            .W("main.c", "#include KQ_UNSEEN_HDR\nint main(void){ return 0; }\n")
            .W("inc/needed.h", "#define KQ_NEEDED 1\n");
        t.Compile("main.c");
        var r = t.Carve();
        Assert.True(r.Code == 0, r.Out + r.Err);
        Assert.True(t.Kept("inc/needed.h"), r.Out + r.Err);
        Assert.Contains("includes.computedUnresolved = 1", t.Summary);
        Assert.Contains("includes.computedUnresolved.definedNowhere = 1", t.Summary);
        Assert.Contains("computed #include that names no header", r.Err);
    }


    // A config header picks the register header per build in #if/#elif: each branch's header may be what a compile used,
    // so all stay and the include is resolved; one no branch names goes. The headers define nothing main uses, so only
    // the include can keep them, and every value is a quoted name (one with a comment after it), from the config header
    // itself and from a file that includes it.
    const string RegsCfg = "#if defined KQ_FOR_A\n#define KQ_REGS_HDR \"kq_regs_a.h\" /* board A */\n#elif defined KQ_FOR_B\n"
                         + "#  define KQ_REGS_HDR \"kq_regs_b.h\"\n#else\n#define KQ_REGS_HDR \"kq_regs_c.h\" // the rest\n#endif\n";

    [Fact]
    public void ComputedInclude_OfAHeaderMacroTheTreeDefinesPerBranch_KeepsEachBranchsHeader()
    {
        using var t = new TreeCarve()
            .W("inc/kq_cfg.h", RegsCfg + "#include KQ_REGS_HDR\n")
            .W("main.c", "#include \"kq_cfg.h\"\n#include KQ_REGS_HDR\nint main(void){ return 0; }\n")
            .W("inc/kq_regs_a.h", "#define KQ_REGS_A_ONLY 1\n")
            .W("inc/kq_regs_b.h", "#define KQ_REGS_B_ONLY 2\n")
            .W("inc/kq_regs_c.h", "#define KQ_REGS_C_ONLY 3\n")
            .W("inc/kq_spare.h", "#define KQ_SPARE 1\n");
        t.Compile("main.c", $"-I{t.S("inc")} -DKQ_FOR_A");
        var r = t.Carve();
        Assert.True(r.Code == 0, r.Out + r.Err);
        Assert.True(t.Kept("inc/kq_regs_a.h"), r.Out + r.Err);
        Assert.True(t.Kept("inc/kq_regs_b.h"), r.Out + r.Err);
        Assert.True(t.Kept("inc/kq_regs_c.h"), r.Out + r.Err);
        Assert.False(t.Kept("inc/kq_spare.h"), r.Out + r.Err);
        Assert.Contains("includes.computedUnresolved = 0", t.Summary);
    }

    // The same at graph level: each includer's include edges are the three branch headers, not every file.
    [Fact]
    public void ComputedInclude_OfAHeaderMacroTheTreeDefinesPerBranch_IsAnEdgeToEachBranchsHeader()
    {
        var files = new List<(string, string)>
        {
            ("inc/kq_cfg.h", RegsCfg + "#include KQ_REGS_HDR\n"),
            ("main.c", "#include \"inc/kq_cfg.h\"\n#include KQ_REGS_HDR\nint main(void){ return 0; }\n"),
            ("inc/kq_regs_a.h", "#define KQ_REGS_A_ONLY 1\n"),
            ("inc/kq_regs_b.h", "#define KQ_REGS_B_ONLY 2\n"),
            ("inc/kq_regs_c.h", "#define KQ_REGS_C_ONLY 3\n"),
            ("inc/kq_spare.h", "#define KQ_SPARE 1\n"),
        };
        using var fe = new CodeCarver.Frontend.CFrontEnd();
        var graph = fe.BuildGraph(files);
        foreach (var includer in new[] { "main.c", "inc/kq_cfg.h" })
        {
            var id = graph.Nodes.Single(n => n.Kind == CodeCarver.Core.Graph.NodeKind.File && n.Name == includer).Id;
            var included = graph.OutEdges(id).Where(e => e.Kind == CodeCarver.Core.Graph.EdgeKind.Includes)
                                .Select(e => graph.GetNode(e.To).Name).ToList();
            Assert.Contains("inc/kq_regs_a.h", included);
            Assert.Contains("inc/kq_regs_b.h", included);
            Assert.Contains("inc/kq_regs_c.h", included);
            Assert.DoesNotContain("inc/kq_spare.h", included);
        }
    }

    // languages = ["c"] and the log compiles a .cpp: it is code, so the header only it includes stays.
    [Fact]
    public void ACompiledCpp_UnderLanguagesC_IsCarvedAsCode()
    {
        using var t = new TreeCarve()
            .W("main.c", "int kq_util(void);\nint main(void){ return kq_util(); }\n")
            .W("util.cpp", "#include \"only_cpp.h\"\nextern \"C\" int kq_util(void){ return KQ_ONLY; }\n")
            .W("only_cpp.h", "#define KQ_ONLY 3\n");
        t.Compile("main.c");
        t.Compile("util.cpp");
        var r = t.Carve();
        Assert.True(r.Code == 0, r.Out + r.Err);
        Assert.True(t.Kept("util.cpp"), r.Out + r.Err);
        Assert.True(t.Kept("only_cpp.h"), r.Out + r.Err);
        Assert.Contains("languages.addedFromBuildLog = 1", t.Summary);
        Assert.Contains("lang = cpp", t.Summary);
    }

    [Theory]
    [InlineData("XSTR(IMPL_FILE)", "impl/engine.c")]
    [InlineData("HDR", "cfg/board.h")]
    [InlineData("<plat/CAT(name_, X).h>", "plat/name_X.h")]   // an argument of ## is not expanded first
    [InlineData("XSTR(UNKNOWN_ONE.c)", "\u0001.c")]
    [InlineData("STR(UNKNOWN_ONE.c)", "UNKNOWN_ONE.c")]
    public void Expand_FollowsObjectAndFunctionLikeMacros(string operand, string expected)
    {
        var macros = new Dictionary<string, (IReadOnlyList<string>? Params, string Body)>
        {
            ["STR"] = (new[] { "x" }, "#x"),
            ["XSTR"] = (new[] { "x" }, "STR(x)"),
            ["IMPL_FILE"] = (null, "impl/IMPL_NAME.c"),
            ["IMPL_NAME"] = (null, "engine"),
            ["HDR"] = (null, "\"cfg/board.h\""),
            ["CAT"] = (new[] { "a", "b" }, "a##b"),
            ["X"] = (null, "x"),
        };
        var got = ComputedInclude.Expand(operand, n => macros.TryGetValue(n, out var m) ? new[] { m } : null, n => n == "UNKNOWN_ONE");
        Assert.Equal(expected, got);
    }
}
