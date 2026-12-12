using MonCore.Linux;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[Platform(Include = "Linux")]
public sealed class CliDashboardTests
{
    [Test]
    public async Task WatchRendersViewsAndAppliesKeyboardCommands()
    {
        var options = WatchOptions.Parse(["watch", "--no-settings", "--traffic"], color: false, ascii: true);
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
        terminal.Add(ConsoleKey.F6);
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
        Assert.That(terminal.Frames, Has.Some.Contains("Filter: x"));
        Assert.That(terminal.Frames, Has.Some.Contains("Workers on"));
        Assert.That(terminal.Frames, Has.Some.Contains("fixture.service"));
        Assert.That(terminal.Frames, Has.Some.Contains("[R] 1 min"));
        Assert.That(terminal.Frames, Has.Some.Contains("History ·"));
        Assert.That(terminal.Frames, Has.Some.Contains("[F5 Hardware]"));
        Assert.That(terminal.Frames, Has.Some.Contains("Esc close"));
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
