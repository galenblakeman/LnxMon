using System.Text.RegularExpressions;
using MonCore.Linux;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[Platform(Include = "Linux")]
public sealed class CliDashboardTests
{
    [Test]
    public void PanelTextStripsTerminalAndBidiControlsBeforeClippingToCells()
    {
        var panels = new ResourcePanels(color: false, ascii: false);
        Assert.That(panels.Style("\u001bA\u202e界BC", ResourcePanels.Default, 4), Is.EqualTo("A界…"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task WatchRendersViewsAndAppliesKeyboardCommands(bool color)
    {
        var options = WatchOptions.Parse(["watch", "--no-settings", "--traffic"], color: color, ascii: true);
        var terminal = new ScriptedTerminal();
        terminal.Add(ConsoleKey.Oem2, '/');
        terminal.Add(ConsoleKey.Z, 'z');
        terminal.Add(ConsoleKey.Backspace, '\b');
        terminal.Add(ConsoleKey.X, 'x');
        terminal.Add(ConsoleKey.Enter, '\r');
        terminal.Add(ConsoleKey.Escape);
        terminal.Add(ConsoleKey.G);
        terminal.Add(ConsoleKey.P);
        terminal.Add(ConsoleKey.N);
        terminal.Add(ConsoleKey.N);
        terminal.Add(ConsoleKey.A);
        terminal.Add(ConsoleKey.A);
        terminal.Add(ConsoleKey.S);
        terminal.Add(ConsoleKey.T);
        terminal.Add(ConsoleKey.D2, '2');
        terminal.Add(ConsoleKey.DownArrow);
        terminal.Add(ConsoleKey.UpArrow);
        terminal.Add(ConsoleKey.PageDown);
        terminal.Add(ConsoleKey.PageUp);
        terminal.Add(ConsoleKey.End);
        terminal.Add(ConsoleKey.Home);
        terminal.Add(ConsoleKey.RightArrow);
        terminal.Add(ConsoleKey.LeftArrow);
        terminal.Add(ConsoleKey.Oem2, '?');
        terminal.Add(ConsoleKey.DownArrow);
        terminal.Add(ConsoleKey.UpArrow);
        terminal.Add(ConsoleKey.Escape);
        terminal.Add(ConsoleKey.F2);
        terminal.Add(ConsoleKey.W);
        terminal.Add(ConsoleKey.S);
        terminal.Add(ConsoleKey.R);
        terminal.Add(ConsoleKey.U);
        terminal.Add(ConsoleKey.F3);
        terminal.Add(ConsoleKey.D1, '1');
        terminal.Add(ConsoleKey.R);
        terminal.Add(ConsoleKey.B);
        terminal.Add(ConsoleKey.F4);
        terminal.Add(ConsoleKey.Spacebar);
        terminal.Add(ConsoleKey.U);
        terminal.Add(ConsoleKey.Oem4, '[');
        terminal.Add(ConsoleKey.Oem6, ']');
        terminal.Add(ConsoleKey.Spacebar);
        terminal.Add(ConsoleKey.Tab);
        terminal.Add(ConsoleKey.Enter);
        terminal.Add(ConsoleKey.Escape);
        terminal.Add(ConsoleKey.Q);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var inventory = new LinuxServiceInventoryResult(
            [new("fixture.service", "loaded", "active", "running", "Fixture service")], null);
        await new TerminalDashboard(options, terminal, (_, _) => Task.FromResult(inventory)).RunAsync(deadline.Token);
        var plainFrames = terminal.Frames.Select(frame => Regex.Replace(frame, @"\x1b\[[0-9;]*m", "")).ToArray();
        if (color)
        {
            Assert.That(terminal.Frames, Has.Some.Matches<string>(frame =>
                Regex.IsMatch(frame, @"\x1b\[(?:1;44|1;38;2;230;237;243;48;2;38;79;120)m Hardware")));
            Assert.That(terminal.Frames, Has.Some.Matches<string>(frame =>
                Regex.IsMatch(frame, @"\x1b\[(?:36|38;2;0;216;219)mShift\+Tab\x1b\[0m")));
            Assert.That(terminal.Frames, Has.Some.Matches<string>(frame =>
                Regex.IsMatch(frame, @"\x1b\[(?:36|38;2;0;216;219)m\[R\]\x1b\[0m")));
        }
        else Assert.That(terminal.Frames, Is.EqualTo(plainFrames));

        Assert.That(plainFrames, Has.Some.Matches<string>(frame =>
            Regex.IsMatch(frame, $@"^\x1b\[HLnxMon \d[^\n]* · {Regex.Escape(Environment.MachineName)} · LIVE\x1b\[K\n> \[F1\] Processes")));
        Assert.That(plainFrames, Has.Some.Contains("[1-6] sort  [/] filter  [Enter] details  [Space] pause  [?] help  [Q] quit"));
        foreach (var columnOrder in new[]
        {
            @"Pin +Name +PID +\*?1 CPU +2 Resident +3 GPU +4 I/O +5 Threads +6 FDs",
            @"Unit +\*?5 State +1 CPU +2 Resident +3 I/O",
            @"App +5 TCP +6 UDP +\*1 RX/s +2 TX/s +3 Received +4 Sent +Endpoints",
            @"4 Name +\*?1 CPU time +CPU share +2 Disk I/O +3 GPU time +5 Lifetimes +6 Last active +GPU share"
        })
            Assert.That(plainFrames, Has.Some.Matches<string>(frame => Regex.IsMatch(frame, columnOrder)));
        Assert.That(plainFrames, Has.None.Contains("F6 RX/s"));
        Assert.That(plainFrames, Has.Some.Contains("Filter: x"));
        Assert.That(plainFrames, Has.Some.Contains("Workers on"));
        Assert.That(plainFrames, Has.Some.Contains("fixture.service"));
        Assert.That(plainFrames, Has.Some.Contains("[R] 1 min"));
        Assert.That(plainFrames, Has.Some.Contains("History ·"));
        Assert.That(plainFrames, Has.Some.Contains("> [F5] Hardware"));
        Assert.That(plainFrames, Has.Some.Contains("[Esc] close"));
        Assert.That(terminal.Frames.Last(), Is.EqualTo("\u001b[?25h\u001b[?1049l"));
    }

    private sealed class ScriptedTerminal : IWatchTerminal
    {
        private readonly Queue<ConsoleKeyInfo> _keys = new();
        private bool _ready;
        public int Width => 120;
        public int Height => 35;
        public bool KeyAvailable => _ready && _keys.Count > 0;
        public List<string> Frames { get; } = [];

        public void Add(ConsoleKey key, char character = '\0') =>
            _keys.Enqueue(new ConsoleKeyInfo(character, key, shift: false, alt: false, control: false));

        public ConsoleKeyInfo ReadKey()
        {
            _ready = false;
            return _keys.Dequeue();
        }

        public void Write(string text)
        {
            Frames.Add(text);
            // Let each key see the previous render, and wait for the first sample before typing.
            if (text.StartsWith("\u001b[H", StringComparison.Ordinal) &&
                !text.Contains("Waiting for samples", StringComparison.Ordinal))
                _ready = true;
        }
    }
}
