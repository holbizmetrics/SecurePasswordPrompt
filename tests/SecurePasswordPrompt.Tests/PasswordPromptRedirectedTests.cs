using System.IO;
using NUnit.Framework;
using SecurePasswordPrompt;

namespace SecurePasswordPrompt.Tests;

// Covers the redirected/piped read path, which is the portion of
// PasswordPrompt that is testable without a real console (TTY). The
// interactive Console.ReadKey path and the Ctrl+C handler are not covered here:
// ReadKey requires a console, so exercising them would need an input-source
// seam or a pseudo-terminal. These tests drive the same logic the redirected
// path uses, via the internal ReadLineFromReader.
//
// Relies on InternalsVisibleTo("SecurePasswordPrompt.Tests") declared in
// PasswordPrompt.cs to reach the internal ReadLineFromReader seam.
[TestFixture]
public class PasswordPromptRedirectedTests
{
    private static string Read(string input, int maxLength = 1024)
        => new string(PasswordPrompt.ReadLineFromReader(new StringReader(input), maxLength));

    [Test]
    public void ReadsSimpleLine()
        => Assert.That(Read("hunter2\n"), Is.EqualTo("hunter2"));

    [Test]
    public void StopsAtLineFeed()
        => Assert.That(Read("first\nsecond\n"), Is.EqualTo("first"));

    [Test]
    public void ToleratesCrLf()
        => Assert.That(Read("secret\r\n"), Is.EqualTo("secret"));

    [Test]
    public void ReadsToEofWithoutTrailingNewline()
        => Assert.That(Read("noeol"), Is.EqualTo("noeol"));

    [Test]
    public void EmptyLineReturnsEmpty()
        => Assert.That(Read("\n"), Is.EqualTo(string.Empty));

    [Test]
    public void EofImmediatelyReturnsEmpty()
        => Assert.That(Read(string.Empty), Is.EqualTo(string.Empty));

    [Test]
    public void PreservesEmbeddedTabVerbatim()
        => Assert.That(Read("pa\tss\n"), Is.EqualTo("pa\tss"));

    [Test]
    public void ResultIsExactlySized()
    {
        char[] result = PasswordPrompt.ReadLineFromReader(new StringReader("abc\n"), 1024);
        Assert.That(result.Length, Is.EqualTo(3));
    }

    [Test]
    public void EnforcesLengthCap()
        => Assert.That(Read("0123456789\n", maxLength: 4), Is.EqualTo("0123"));

    [TestCase(0)]
    [TestCase(-1)]
    public void NonPositiveMaxLengthMeansUnlimited(int cap)
        => Assert.That(Read("0123456789abcdef\n", cap), Is.EqualTo("0123456789abcdef"));

    [Test]
    public void GrowsBeyondInitialBufferOfSixteen()
    {
        string longInput = new string('x', 100);
        Assert.That(Read(longInput + "\n"), Is.EqualTo(longInput));
    }

    [Test]
    public void CapConsumesRestOfLineSoNextReadIsClean()
    {
        var reader = new StringReader("0123456789\nNEXT\n");
        string first = new string(PasswordPrompt.ReadLineFromReader(reader, 4));
        string second = new string(PasswordPrompt.ReadLineFromReader(reader, 1024));
        Assert.That(first, Is.EqualTo("0123"));
        Assert.That(second, Is.EqualTo("NEXT"));
    }

    [Test]
    public void SequentialReadsConsumeConsecutiveLines()
    {
        var reader = new StringReader("alpha\nbeta\n");
        string a = new string(PasswordPrompt.ReadLineFromReader(reader, 1024));
        string b = new string(PasswordPrompt.ReadLineFromReader(reader, 1024));
        Assert.That(a, Is.EqualTo("alpha"));
        Assert.That(b, Is.EqualTo("beta"));
    }
}
