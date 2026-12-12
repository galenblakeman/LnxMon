internal interface IWatchTerminal
{
    int Width { get; }
    int Height { get; }
    bool KeyAvailable { get; }
    ConsoleKeyInfo ReadKey();
    void Write(string text);
}

internal sealed class ConsoleWatchTerminal : IWatchTerminal
{
    public int Width => Console.WindowWidth;
    public int Height => Console.WindowHeight;
    public bool KeyAvailable => Console.KeyAvailable;
    public ConsoleKeyInfo ReadKey() => Console.ReadKey(intercept: true);
    public void Write(string text) => Console.Write(text);
}
