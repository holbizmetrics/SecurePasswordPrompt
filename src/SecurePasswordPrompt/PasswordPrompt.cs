using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

// Grants the test assembly access to the internal ReadLineFromReader seam.
// The name must match the test project's assembly name.
[assembly: InternalsVisibleTo("SecurePasswordPrompt.Tests")]

namespace SecurePasswordPrompt;

/// <summary>
/// Console password entry.
///
/// Design note (the load-bearing tradeoff):
///   Masking with '*' and the OS terminal line editor are mutually exclusive.
///   Echo is all-or-nothing at the driver level, so:
///     - To show '*' you must read key-by-key and lose OS editing (arrows,
///       paste, Home/End). You reimplement Backspace yourself.
///     - To keep OS editing you must read a whole line with echo off, which
///       shows nothing at all (sudo style) and yields a System.String you
///       cannot reliably zero.
///   Pick the lane that fits. The char[] methods favour secret hygiene and
///   portability; the string method favours editing comfort on Windows.
///
///   Honesty note: perfect secret scrubbing in managed memory is not
///   achievable (GC compaction may copy). These methods minimise lifetime,
///   they do not guarantee zero residue. Hand the char[] to the consuming
///   API immediately and Array.Clear it in a finally.
///
///   Consumer caveat: the char[] lifetime guarantee only holds as far as the
///   code that consumes it. If the consuming API takes a System.String (many
///   SDKs and SOAP clients do), the secret becomes an un-zeroable string at
///   that boundary regardless of what this class does. Prefer char[]-consuming
///   APIs, or an OS-backed secret store (Windows Credential Manager / DPAPI,
///   libsecret, Keychain) where one is available.
///
///   The char[] paths scrub the working buffer on every exit: normal return,
///   the exception path (try/finally), and Ctrl+C (a CancelKeyPress handler
///   wipes the in-flight buffer before the process terminates). Residues that
///   remain by construction: the OS-editing ReadLine variant returns a
///   System.String that cannot be cleared, GC compaction may copy the char[],
///   and a hard kill (SIGKILL, power loss) cannot run any cleanup.
///
///   Input source: interactive consoles use the key-by-key path; redirected
///   or piped stdin is read verbatim into a char[] (ReadKey would otherwise
///   throw).
///
///   Paste hardening on the interactive path:
///     - maxLength caps accumulation (default 1024, &lt;= 0 means unlimited),
///       bounding a pathological single-line paste.
///     - After Enter, any input still buffered (the tail of a multi-line
///       paste) is drained so it cannot bleed into the next prompt.
///   Residual limit: an interactive paste containing a newline still ends
///   input early, because the terminal delivers a pasted newline as Enter and
///   a key-by-key reader cannot tell it from a typed one. The tail no longer
///   bleeds, but the password is still truncated at the first newline. Pipe
///   the secret instead if it may contain newlines.
///
///   Recommended default: ReadHidden. It is hidden (no length leak),
///   returns char[] (zeroable), and is cross-platform.
/// </summary>
public static class PasswordPrompt
{
    private const int DefaultMaxLength = 1024;

    /// <summary>
    /// Sudo style. No visible feedback. Cross-platform. Returns char[] so the
    /// caller can clear it. Minimal editing: Backspace only.
    /// </summary>
    public static char[] ReadHidden(string prompt = "Password: ", int maxLength = DefaultMaxLength)
        => ReadKeyLoop(prompt, mask: null, maxLength);

    /// <summary>
    /// Masked. Echoes one '*' per character. Cross-platform. Returns char[].
    /// Leaks password length to onlookers. Minimal editing: Backspace only.
    /// </summary>
    public static char[] ReadMasked(string prompt = "Password: ", char mask = '*', int maxLength = DefaultMaxLength)
        => ReadKeyLoop(prompt, mask, maxLength);

    private static char[] ReadKeyLoop(string prompt, char? mask, int maxLength)
    {
        if (prompt.Length > 0)
            Console.Write(prompt);

        // Redirected/piped stdin: Console.ReadKey throws. Read the stream
        // directly instead, verbatim, into a clearable char[]. This path also
        // sidesteps the interactive control-char filtering, so a piped secret
        // (including embedded tabs) is taken exactly as sent.
        if (Console.IsInputRedirected)
            return ReadRedirectedLine(maxLength);

        char[] buffer = new char[16];
        int length = 0;

        // Ctrl+C raises a signal, not an exception, so it bypasses the
        // try/finally below. This handler wipes the in-flight secret before the
        // process terminates. The closure reads the current buffer, so Grow's
        // reassignment is honoured. Per-call local handler: no shared static
        // state. Best-effort: it cannot cover a hard kill, and there is a
        // microscopic race during Grow.
        ConsoleCancelEventHandler onCancel = (_, _) =>
        {
            char[] live = buffer;
            if (live is not null)
                Array.Clear(live, 0, live.Length);
        };
        Console.CancelKeyPress += onCancel;

        try
        {
            while (true)
            {
                ConsoleKeyInfo k = Console.ReadKey(intercept: true);

                if (k.Key == ConsoleKey.Enter)
                    break;

                if (k.Key == ConsoleKey.Backspace)
                {
                    if (length > 0)
                    {
                        length--;
                        buffer[length] = '\0';
                        if (mask is not null)
                            Console.Write("\b \b"); // erase the visible mask char
                    }
                    continue;
                }

                // Ignore control / non-character keys (arrows, F-keys, Tab, Esc).
                // Their KeyChar is '\0' or another control char.
                if (char.IsControl(k.KeyChar))
                    continue;

                // Length cap: ignore further input once reached. Backspace above
                // still works, so the user can correct. In masked mode the visible
                // asterisks simply stop growing, which is the feedback.
                if (maxLength > 0 && length >= maxLength)
                    continue;

                if (length == buffer.Length)
                    Grow(ref buffer);

                buffer[length++] = k.KeyChar;
                if (mask is not null)
                    Console.Write(mask.Value);
            }

            // Drain any input still buffered (e.g. the tail of a multi-line paste)
            // so it cannot bleed into the next prompt as unintended input.
            // Best-effort: drains what is buffered at this instant.
            while (Console.KeyAvailable)
                Console.ReadKey(intercept: true);

            Console.WriteLine(); // Enter is not echoed, move off the prompt line
            return CopyExact(buffer, length);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            Array.Clear(buffer, 0, buffer.Length); // scrub on every exit, incl. exception
        }
    }

    // Reads a single line from redirected/piped stdin. Delegates to the
    // reader-based core so the behaviour is unit-testable without a console.
    private static char[] ReadRedirectedLine(int maxLength)
        => ReadLineFromReader(Console.In, maxLength);

    // Reads one line verbatim from any TextReader into a clearable char[],
    // without building a System.String. Stops at LF, tolerates CRLF, honours
    // the length cap (excess consumed but not stored, so the next read is not
    // polluted). Internal so tests can drive the redirected path deterministically.
    internal static char[] ReadLineFromReader(TextReader reader, int maxLength)
    {
        char[] buffer = new char[16];
        int length = 0;
        try
        {
            int read;
            while ((read = reader.Read()) != -1)
            {
                char c = (char)read;
                if (c == '\n') break;
                if (c == '\r') continue; // tolerate CRLF line endings
                if (maxLength > 0 && length >= maxLength)
                    continue; // cap reached: keep consuming the line, stop storing
                if (length == buffer.Length)
                    Grow(ref buffer);
                buffer[length++] = c;
            }

            return CopyExact(buffer, length);
        }
        finally
        {
            Array.Clear(buffer, 0, buffer.Length); // scrub on every exit, incl. exception
        }
    }

    // Copy the live prefix into an exact-sized result. The working buffer is
    // scrubbed by the caller's finally; the result is the caller's to clear.
    private static char[] CopyExact(char[] buffer, int length)
    {
        char[] result = new char[length];
        Array.Copy(buffer, result, length);
        return result;
    }

    private static void Grow(ref char[] buffer)
    {
        char[] newBuffer = new char[buffer.Length * 2];
        Array.Copy(buffer, newBuffer, buffer.Length);
        Array.Clear(buffer, 0, buffer.Length); // scrub the orphaned copy
        buffer = newBuffer;
    }

    /// <summary>
    /// Windows: reads a full line with echo disabled, so the OS provides real
    /// line editing (arrows, paste, Delete, Home/End). Shows nothing while
    /// typing. Returns a System.String, which cannot be reliably zeroed: use
    /// only when editing comfort matters more than secret hygiene.
    /// Non-Windows: degrades to ReadHidden (no feedback, no OS editing), since
    /// there is no portable way to disable echo for ReadLine off Windows.
    /// Note: the length cap and paste drain apply only to the key-by-key path,
    /// not to the Windows OS-editing ReadLine, which reads the whole line at
    /// once. The OS line editor bounds practical input there.
    /// </summary>
    public static string ReadHiddenWithOsEditing(string prompt = "Password: ")
    {
        if (!OperatingSystem.IsWindows())
        {
            // Honest degradation: never silently echo the password.
            char[] chars = ReadHidden(prompt);
            string s = new string(chars);
            Array.Clear(chars, 0, chars.Length);
            return s;
        }

        Console.Write(prompt);
        return ReadHiddenWindows();
    }

    [SupportedOSPlatform("windows")]
    private static string ReadHiddenWindows()
    {
        IntPtr stdin = GetStdHandle(STD_INPUT_HANDLE);

        // Not an interactive console (redirected/piped): read plainly.
        // Mode was never changed, so no restore and no manual newline needed.
        if (!GetConsoleMode(stdin, out uint original))
            return Console.ReadLine() ?? string.Empty;

        try
        {
            SetConsoleMode(stdin, original & ~ENABLE_ECHO_INPUT);
            return Console.ReadLine() ?? string.Empty;
        }
        finally
        {
            SetConsoleMode(stdin, original); // restore, or the shell stays
                                             // echo-off after the app exits
            Console.WriteLine();             // Enter was not echoed
        }
    }

    private const int STD_INPUT_HANDLE = -10;
    private const uint ENABLE_ECHO_INPUT = 0x0004;

    [DllImport("kernel32.dll", SetLastError = true)]
    [SupportedOSPlatform("windows")]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [SupportedOSPlatform("windows")]
    private static extern bool GetConsoleMode(IntPtr handle, out uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [SupportedOSPlatform("windows")]
    private static extern bool SetConsoleMode(IntPtr handle, uint mode);
}
