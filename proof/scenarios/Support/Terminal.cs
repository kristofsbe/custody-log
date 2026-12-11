using System.Text.RegularExpressions;

namespace CustodyLog.Proof.Scenarios.Support;

/// <summary>
/// What the recording shows: numbered steps, the commands and requests a person would type, and their output
/// (ANSI colors; asciinema records them). Never prints connection strings, passwords or keys.
/// </summary>
internal static partial class Terminal
{
    private const string Reset = "\u001b[0m";
    private const string Bold = "\u001b[1m";
    private const string Dim = "\u001b[2m";
    private const string Red = "\u001b[31m";
    private const string Green = "\u001b[32m";
    private const string Yellow = "\u001b[33m";
    private const string Cyan = "\u001b[36m";

    private static int _step;

    /// <summary>A scenario title.</summary>
    public static void Title(string text) =>
        Console.WriteLine($"{Bold}{Cyan}== {text} =={Reset}{Environment.NewLine}");

    /// <summary>A numbered step of the story.</summary>
    public static void Step(string text) =>
        Console.WriteLine($"{Environment.NewLine}{Bold}{++_step}. {text}{Reset}");

    /// <summary>A command as typed at the prompt.</summary>
    public static void Command(string text) => Console.WriteLine($"{Bold}$ {text}{Reset}");

    /// <summary>Plain output.</summary>
    public static void Line(string text) => Console.WriteLine($"  {text}");

    /// <summary>A note that explains what happens (dim).</summary>
    public static void Note(string text) => Console.WriteLine($"{Dim}  # {text}{Reset}");

    public static void Good(string text) => Console.WriteLine($"  {Green}{text}{Reset}");

    public static void Bad(string text) => Console.WriteLine($"  {Red}{text}{Reset}");

    public static void Warn(string text) => Console.WriteLine($"  {Yellow}{text}{Reset}");

    /// <summary>The line without ANSI escape sequences.</summary>
    public static string Plain(string text) => AnsiEscape().Replace(text, "");

    [GeneratedRegex("\u001b\\[[0-9;]*m")]
    private static partial Regex AnsiEscape();
}
