using Tensei.Gates;
using Xunit;

namespace Tensei.Gates.Tests;

/// <summary>REQ-0029: a student's library tests must not time themselves (BuildGate.ClockReads).</summary>
public class TimingScanTests
{
    [Fact]
    public void ClockReadsAreFoundOutsideStringsAndCommentsUnlessMarked()
    {
        var src = string.Join("\n",
            "var sw = Stopwatch.StartNew();",                                   // 1: flagged
            "Assert.True(sw.ElapsedMilliseconds < 50);",                        // 2: flagged
            "var t = DateTime.UtcNow;",                                         // 3: flagged
            "var n = Environment.TickCount;",                                   // 4: flagged
            "// Stopwatch in a comment",                                        // 5: comment only
            "Assert.Equal(\"DateTime.Now\", name);",                            // 6: inside a string
            "// timing-ok: liveness deadline, 100x the normal time",            // 7: marker
            "var deadline = DateTime.UtcNow.AddSeconds(60);");                  // 8: covered by the marker
        Assert.Equal(new[] { 1, 2, 3, 4 }, BuildGate.ClockReads(src));
    }

    [Fact]
    public void AShortMarkerReasonDoesNotCount()
        => Assert.Equal(new[] { 1 }, BuildGate.ClockReads("var sw = Stopwatch.StartNew(); // timing-ok: x"));
}
