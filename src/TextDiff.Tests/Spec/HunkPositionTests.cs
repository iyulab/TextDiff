using System.Text;
using TextDiff.Core;

namespace TextDiff.Tests.Spec;

/// <summary>
/// Hunk header line numbers decide where a hunk goes, and header counts decide
/// whether a "--- " / "+++ " line is content or a file header.
/// Every case runs through all processing entry points.
/// </summary>
public class HunkPositionTests
{
    public enum Entry { Process, InMemoryStreaming, Streams }

    public static TheoryData<Entry> Entries => new() { Entry.Process, Entry.InMemoryStreaming, Entry.Streams };

    private static async Task<string> Apply(Entry entry, string document, string diff)
    {
        switch (entry)
        {
            case Entry.Process:
                return new TextDiffer().Process(document, diff).Text;
            case Entry.InMemoryStreaming:
                return new StreamingDiffProcessor(new ContextMatcher(), new ChangeTracker()).ProcessWithStreaming(document, diff).Text;
            default:
                using (var doc = new MemoryStream(Encoding.UTF8.GetBytes(document)))
                using (var patch = new MemoryStream(Encoding.UTF8.GetBytes(diff)))
                using (var output = new MemoryStream())
                {
                    await new TextDiffer().ProcessStreamsAsync(doc, patch, output);
                    // The stream writer always terminates the last line
                    return Encoding.UTF8.GetString(output.ToArray()).TrimStart('\uFEFF').TrimEnd('\n');
                }
        }
    }

    private static string Join(params string[] lines) => string.Join("\n", lines);

    private static string[] Functions(int count) => Enumerable.Range(1, count)
        .SelectMany(i => new[] { $"def f{i}():", "    x = 1", "    y = 2", "    log(x)", "    return 0", "" })
        .ToArray();

    private static string Numbered(int count) =>
        string.Join("\n", Enumerable.Range(1, count).Select(i => $"line{i}"));

    [Theory, MemberData(nameof(Entries))]
    public async Task RepeatedCode_AppliesAtHeaderLine(Entry entry)
    {
        var lines = Functions(3)[..^1];
        string diff = Join("@@ -14,4 +14,4 @@", "     x = 1", "     y = 2", "     log(x)", "-    return 0", "+    return 9");
        var expected = lines.ToArray();
        expected[16] = "    return 9";

        Assert.Equal(Join(expected), await Apply(entry, Join(lines), diff));
    }

    [Theory, MemberData(nameof(Entries))]
    public async Task RepeatedCode_CarriesDriftFromEarlierHunk(Entry entry)
    {
        // The document gained 6 lines at the top since the diff was made
        var lines = Enumerable.Range(1, 6).Select(i => $"# added {i}").Concat(Functions(4)[..^1]).ToArray();
        string diff = Join(
            "@@ -1,2 +1,2 @@", " def f1():", "-    x = 1", "+    x = 5",
            "@@ -16,2 +16,2 @@", "     log(x)", "-    return 0", "+    return 9");
        var expected = lines.ToArray();
        expected[7] = "    x = 5";
        expected[22] = "    return 9";

        Assert.Equal(Join(expected), await Apply(entry, Join(lines), diff));
    }

    [Theory, MemberData(nameof(Entries))]
    public async Task RepeatedCode_SecondChangeInsideHunk_StaysInHunk(Entry entry)
    {
        var lines = Functions(3)[..^1];
        string diff = Join("@@ -14,4 +14,4 @@", "-    x = 1", "+    x = 5", "     y = 2", "     log(x)", "-    return 0", "+    return 9");
        var expected = lines.ToArray();
        expected[13] = "    x = 5";
        expected[16] = "    return 9";

        Assert.Equal(Join(expected), await Apply(entry, Join(lines), diff));
    }

    [Theory, MemberData(nameof(Entries))]
    public async Task WrongHeaderLine_ContextStillWins(Entry entry)
    {
        // LLM-style header: the number is wrong, the context is unique
        string diff = Join("@@ -2,3 +2,3 @@", " line40", "-line41", "+changed", " line42");

        Assert.Equal(Numbered(60).Replace("line41", "changed"), await Apply(entry, Numbered(60), diff));
    }

    [Theory, MemberData(nameof(Entries))]
    public async Task WrongHeaderLine_FullMatchBeatsNearerMatchWithWrongTrailingContext(Entry entry)
    {
        string document = Join("a", "x", "b", "1", "2", "3", "a", "x", "c");
        string diff = Join("@@ -1,3 +1,3 @@", " a", "-x", "+y", " c");

        Assert.Equal(Join("a", "x", "b", "1", "2", "3", "a", "y", "c"), await Apply(entry, document, diff));
    }

    [Theory, MemberData(nameof(Entries))]
    public async Task ZeroContextInsertion_GoesAfterHeaderLine(Entry entry)
    {
        string diff = Join("@@ -10,0 +11,2 @@", "+new1", "+new2");

        Assert.Equal(Numbered(12).Replace("line10", "line10\nnew1\nnew2"), await Apply(entry, Numbered(12), diff));
    }

    [Theory, MemberData(nameof(Entries))]
    public async Task ZeroContextInsertions_TopMiddleAndEnd(Entry entry)
    {
        string diff = Join("@@ -0,0 +1 @@", "+top", "@@ -2,0 +4 @@", "+middle", "@@ -3,0 +6 @@", "+end");

        Assert.Equal(Join("top", "line1", "line2", "middle", "line3", "end"), await Apply(entry, Numbered(3), diff));
    }

    [Theory, MemberData(nameof(Entries))]
    public async Task ChangedLinesStartingWithDashesAndPluses_AreContent(Entry entry)
    {
        string document = Join("SELECT 1;", "-- old note", "SELECT 2;");
        string diff = Join(
            "--- a/q.sql", "+++ b/q.sql", "@@ -1,3 +1,4 @@",
            " SELECT 1;", "--- old note", "+-- new note", "+++ counter", " SELECT 2;");

        Assert.Equal(Join("SELECT 1;", "-- new note", "++ counter", "SELECT 2;"), await Apply(entry, document, diff));
    }

    [Theory, MemberData(nameof(Entries))]
    public async Task DashDashRemovalAfterAnotherChange_KeepsOrder(Entry entry)
    {
        string document = Join("a", "b", "-- note", "c");
        string diff = Join("@@ -1,4 +1,3 @@", "-a", "+A", " b", "--- note", " c");

        Assert.Equal(Join("A", "b", "c"), await Apply(entry, document, diff));
    }

    [Theory, MemberData(nameof(Entries))]
    public async Task ZeroContextReplacement_LooksLikeHeaderPair_IsContent(Entry entry)
    {
        string document = Join("-- x", "b", "c");
        string diff = Join("@@ -1 +1 @@", "--- x", "+++ y", "@@ -3 +3 @@", "-c", "+C");

        Assert.Equal(Join("++ y", "b", "C"), await Apply(entry, document, diff));
    }

    [Theory, MemberData(nameof(Entries))]
    public async Task OverstatedCounts_DoNotSwallowNextFileHeader(Entry entry)
    {
        string document = Join("a", "b", "c", "d");
        string diff = Join(
            "@@ -1,9 +1,9 @@", " a", "-b", "+B",
            "--- a/f", "+++ b/f", "@@ -4 +4 @@", "-d", "+D");

        Assert.Equal(Join("a", "B", "c", "D"), await Apply(entry, document, diff));
    }
}
