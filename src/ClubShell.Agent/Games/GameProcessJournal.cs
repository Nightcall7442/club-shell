using System.Globalization;
using System.Text;

namespace ClubShell.Agent.Games;

/// <summary>
/// What a game's process tree did right after its start (D-117): which processes its launcher started (in the game's
/// job or handed over to), from which parent, and how each ended. A game that "starts, then shows an error and quits"
/// (GTA V's <c>PlayGTAV.exe</c> → <c>GTAVLauncher.exe</c> → <c>GTA5.exe</c>, a Ubisoft/EA/Battle.net bootstrapper) left
/// nothing in the log but the first process's exit; this is the rest of the story, logged as one line when the game
/// ends early (<see cref="IsEarlyExit"/>). Pure: fed by the tracker, testable on any host.
/// </summary>
public sealed class GameProcessJournal
{
    /// <summary>A game that ends within this of its start most likely failed to start (or its hand-off was lost).</summary>
    public static readonly TimeSpan EarlyExit = TimeSpan.FromMinutes(2);

    /// <summary>At most this many processes are kept (a launcher that loops must not grow the journal for ever).</summary>
    public const int MaxEntries = 64;

    private readonly object _gate = new();
    private readonly List<Entry> _entries = [];

    /// <summary>Whether a game that ran <paramref name="played"/> ended early (see <see cref="EarlyExit"/>).</summary>
    public static bool IsEarlyExit(TimeSpan played) => played < EarlyExit;

    /// <summary>Processes recorded so far.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>Whether <paramref name="pid"/> is recorded already.</summary>
    public bool Contains(int pid)
    {
        lock (_gate)
        {
            return _entries.Exists(e => e.Pid == pid);
        }
    }

    /// <summary>
    /// Records a process of the game (the first one, one seen in its job, a successor); <see langword="false"/> when it
    /// is recorded already or the journal is full.
    /// </summary>
    public bool Started(int pid, int? parentPid, string? name, DateTimeOffset at)
    {
        lock (_gate)
        {
            if (_entries.Count >= MaxEntries || _entries.Exists(e => e.Pid == pid))
            {
                return false;
            }

            _entries.Add(new Entry(pid, parentPid, string.IsNullOrWhiteSpace(name) ? null : GameImages.Bare(name), at));
            return true;
        }
    }

    /// <summary>Records the exit of <paramref name="pid"/> (<c>-1</c>: code unknown).</summary>
    public void Exited(int pid, int exitCode, DateTimeOffset at)
    {
        lock (_gate)
        {
            if (_entries.Find(e => e.Pid == pid) is { } entry && entry.ExitCode is null)
            {
                entry.ExitCode = exitCode;
                entry.EndedAt = at;
            }
        }
    }

    /// <summary>
    /// One line, in start order: <c>PlayGTAV#1200 exit 0 after 2s; GTAVLauncher#1300 (parent 1200) exit 0xC0000135
    /// (a DLL it needs is missing…) after 4s; GTA5#1400 (parent 1300) still running</c>.
    /// </summary>
    public string Summary()
    {
        lock (_gate)
        {
            if (_entries.Count == 0)
            {
                return "no process recorded";
            }

            var text = new StringBuilder();
            foreach (Entry e in _entries)
            {
                if (text.Length > 0)
                {
                    text.Append("; ");
                }

                text.Append(e.Name ?? "?").Append('#').Append(e.Pid.ToString(CultureInfo.InvariantCulture));
                if (e.ParentPid is { } parent and > 0)
                {
                    text.Append(" (parent ").Append(parent.ToString(CultureInfo.InvariantCulture)).Append(')');
                }

                if (e.ExitCode is { } code)
                {
                    text.Append(" exit ").Append(ExitCodes.Format(code));
                    if (ExitCodes.Describe(code) is { } meaning)
                    {
                        text.Append(" (").Append(meaning).Append(')');
                    }

                    int ran = (int)Math.Max(0, ((e.EndedAt ?? e.StartedAt) - e.StartedAt).TotalSeconds);
                    text.Append(" after ").Append(ran.ToString(CultureInfo.InvariantCulture)).Append('s');
                }
                else
                {
                    text.Append(" still running");
                }
            }

            return text.ToString();
        }
    }

    private sealed class Entry(int pid, int? parentPid, string? name, DateTimeOffset startedAt)
    {
        public int Pid { get; } = pid;

        public int? ParentPid { get; } = parentPid;

        public string? Name { get; } = name;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public int? ExitCode { get; set; }

        public DateTimeOffset? EndedAt { get; set; }
    }
}

/// <summary>Process exit codes as a person reading the log needs them (D-117).</summary>
public static class ExitCodes
{
    /// <summary><c>0</c>, <c>1</c>, <c>-1 (unknown)</c>, or the NTSTATUS / HRESULT in hex (<c>0xC0000005</c>).</summary>
    public static string Format(int code) => code switch
    {
        -1 => "-1 (unknown)",
        >= 0 and < 0x10000 => code.ToString(CultureInfo.InvariantCulture),
        _ => "0x" + unchecked((uint)code).ToString("X8", CultureInfo.InvariantCulture),
    };

    /// <summary>What a well-known exit code means, or <see langword="null"/> for an ordinary one.</summary>
    public static string? Describe(int code) => unchecked((uint)code) switch
    {
        0xC0000005 => "access violation: the program crashed",
        0xC0000135 => "a DLL it needs is missing (Visual C++ / DirectX runtime, or a file of the game)",
        0xC0000142 => "a DLL failed to initialize (often a desktop/session or runtime problem)",
        0xC000007B => "bad image format: a 32/64-bit DLL mix-up or a damaged file",
        0xC06D007E => "a delay-loaded DLL is missing",
        0xC06D007F => "a function of a delay-loaded DLL is missing",
        0xC0000409 => "fail-fast / stack buffer overrun: the program aborted itself",
        0xC0000374 => "heap corruption",
        0xC00000FD => "stack overflow",
        0xC0000022 => "access denied",
        0xC000013A => "terminated by Ctrl+C / console close",
        0xC0000417 => "invalid parameter passed to the C runtime",
        0xC0000096 => "privileged instruction",
        0xC000001D => "illegal instruction (CPU feature missing?)",
        0xE0434352 => "unhandled .NET exception",
        0xE06D7363 => "unhandled C++ exception",
        0x80000003 => "breakpoint (a debug check or an anti-tamper stop)",
        0x40010004 => "terminated by a debugger or another process",
        0xCFFFFFFF => "application hang, ended by Windows",
        0x00000001 => "generic failure (the program reported an error itself)",
        _ => null,
    };
}
