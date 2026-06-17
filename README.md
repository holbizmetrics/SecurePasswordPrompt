# SecurePasswordPrompt

A hardened console password reader for .NET — the thing the BCL still doesn't ship.

`System.Console` has no masked password reader (no `Console.ReadPassword()`, no
masking `ReadLine` overload), because masked input means different things across
the Win32 console API and POSIX `termios`, and Microsoft never standardized it.
Every project ends up writing the same `Console.ReadKey(intercept: true)` loop.
The commodity versions of that loop (and the popular NuGet packages) return a
`string`, throw on piped stdin, and never scrub the buffer. This one doesn't.

## What it does that the one-liner doesn't

| Concern | This library |
|---|---|
| Redirected / piped stdin (`echo pw \| app`) | Reads it verbatim into a `char[]` instead of throwing |
| Secret hygiene | Returns `char[]` and scrubs the working buffer on **every** exit — normal return, exception (`try/finally`), and **Ctrl+C** (`CancelKeyPress` handler) |
| Paste safety | Length cap (default 1024) + post-read input drain so a multi-line paste can't bleed into the next prompt |
| Cross-platform | `ReadHidden` / `ReadMasked` are pure managed `ReadKey`; the Windows OS-editing path is guarded and degrades honestly off-Windows |
| Honesty | The masked-vs-OS-editing tradeoff and the irreducible residues are documented, not hidden |

## Install

```bash
dotnet add package SecurePasswordPrompt
```

Or **vendor it**: it's a single file (`PasswordPrompt.cs`) with zero
dependencies — copy it in if you'd rather not take a package reference (e.g. in
a security-critical or compliance-scoped app where you want to own and audit
the code in-tree). The package exists for the convenient case; the single-file
copy exists for the zero-dependency case.

## Usage

```csharp
using SecurePasswordPrompt;

// Recommended default: hidden (no length leak), char[] you can clear.
char[] pw = PasswordPrompt.ReadHidden("Password: ");
try
{
    Authenticate(pw); // consume immediately; pass char[] all the way down if you can
}
finally
{
    Array.Clear(pw, 0, pw.Length);
}
```

Three methods, three points in the tradeoff space:

- **`ReadHidden`** → `char[]`, shows nothing (sudo style), cross-platform. The default.
- **`ReadMasked`** → `char[]`, echoes `*` per char (leaks length to onlookers), cross-platform.
- **`ReadHiddenWithOsEditing`** → `string`, full OS line editing (arrows/paste/Home/End) on Windows; degrades to `ReadHidden` elsewhere. Use only when editing comfort beats secret hygiene — the returned `string` cannot be zeroed.

## Honest limits

Perfect secret scrubbing in managed memory is **not** achievable — GC compaction
may copy the `char[]` before you clear it. These methods *minimise lifetime*;
they don't guarantee zero residue. Specifically:

- The `char[]` lifetime guarantee ends at the **consumer**. If the API you pass
  the secret to takes a `System.String` (many SDKs and SOAP clients do), the
  secret becomes an un-zeroable string there regardless. Prefer `char[]`-taking
  APIs, or an OS-backed secret store (Windows Credential Manager / DPAPI,
  libsecret, Keychain) where available.
- `ReadHiddenWithOsEditing` returns a `string` by design — un-zeroable.
- A hard kill (SIGKILL, power loss) can't run any cleanup.
- Interactive paste of text containing a newline truncates at the first newline
  (the terminal delivers a pasted `\n` as Enter). Pipe the secret instead if it
  may contain newlines — the redirected path reads it verbatim.

## Verified

The redirected/piped path and the length-cap behaviour are covered by the NUnit
suite (`tests/`), runnable without a TTY. The interactive `ReadKey` path,
masking output, drain, and the Ctrl+C handler require a real console and are
verified by manual smoke test, not unit tests.

## License

MIT — see [LICENSE](LICENSE).
