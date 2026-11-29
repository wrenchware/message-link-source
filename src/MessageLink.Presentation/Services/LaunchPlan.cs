namespace MessageLink.Presentation.Services;

/// <summary>
/// What a start of MessageLink.exe asks for, the one list of cases for a first launch (Program.Main, App.OnLaunched) and a
/// launch redirected to the copy already running (App.Redirected). Each says what it asks; whether a window already exists is
/// the caller's to act on. A tool's word (quit, background, restored, manage server) counts only as the whole command line,
/// as every program that starts this one passes it, so a shared file named "a --quit b.txt" or an extra argument beside it is
/// never taken for it.
/// </summary>
public abstract record LaunchPlan
{
    private LaunchPlan() { }

    /// <summary>A tool asking the running copy to quit (tools\Stop-MessageLink.ps1); nothing is shown.</summary>
    public sealed record Quit : LaunchPlan;
    /// <summary>The jump list's Quit: the tray's own, which may ask about unsaved messages.</summary>
    public sealed record QuitFromMenu : LaunchPlan;
    /// <summary>Manage server in this PC's server's icon: the server's page window, the inbox staying in the tray.</summary>
    public sealed record ManageServer : LaunchPlan;
    /// <summary>Started at sign-in (--background, or the Store package's startup task), or again after an update: connect
    /// and notify in the tray. Restored, the window is then shown as it was, without activating it (so nothing is read);
    /// RestoredFront, brought forward as the tray brings it.</summary>
    public sealed record Background(BackgroundReveal Reveal) : LaunchPlan;
    /// <summary>A notification clicked, its payload in Windows' activation.</summary>
    public sealed record Notification : LaunchPlan;
    /// <summary>Windows starting this program as the notifications' COM server; the payload follows through the
    /// notification manager once it is registered. No window.</summary>
    public sealed record NotificationServer : LaunchPlan;
    /// <summary>Files from Send to, or dropped on the program: no first conversation opens, as one is picked for them.</summary>
    public sealed record Share(ShareRequest Request) : LaunchPlan;
    /// <summary>The window, running the jump list's command if there is one; with none, the last conversation opens.</summary>
    public sealed record Open(LaunchCommand? Command) : LaunchPlan;

    /// <param name="arguments">The arguments as Windows split them: without the program's own path
    /// (Environment.GetCommandLineArgs().Skip(1)), or, as a redirected or relaunched start carries them, with it at their head.</param>
    /// <param name="programFileName">This program's file name, never a shared file.</param>
    /// <param name="startupTask">Windows says the package's startup task started it (with no arguments at all).</param>
    /// <param name="notification">Windows says a notification activated it and carries its payload.</param>
    public static LaunchPlan For(IReadOnlyList<string> arguments, string programFileName, bool startupTask = false, bool notification = false)
    {
        if (notification) return new Notification();
        if (arguments.Any(argument => argument.StartsWith("----AppNotificationActivated:", StringComparison.Ordinal) ||
                argument.Equals("-Embedding", StringComparison.OrdinalIgnoreCase)))
            return new NotificationServer();
        if (startupTask) return new Background(BackgroundReveal.None);
        switch (Only(arguments, programFileName))
        {
            case LaunchCommand.QuitArgument: return new Quit();
            case LaunchCommand.QuitFromMenuArgument: return new QuitFromMenu();
            case LaunchCommand.ManageServerArgument: return new ManageServer();
            case LaunchCommand.BackgroundArgument: return new Background(BackgroundReveal.None);
            case LaunchCommand.RestoredArgument: return new Background(BackgroundReveal.Restored);
            case LaunchCommand.RestoredFrontArgument: return new Background(BackgroundReveal.RestoredFront);
        }
        return ShareRequest.Parse(arguments, programFileName) is { } share ? new Share(share) : new Open(LaunchCommand.Parse(arguments));
    }

    /// <summary>A redirected start's whole command line, with or without the program's path at its head.</summary>
    public static LaunchPlan ForCommandLine(string? commandLine, string programFileName, bool startupTask = false, bool notification = false) =>
        For(commandLine is null ? [] : ShareRequest.Split(commandLine), programFileName, startupTask, notification);

    // The one argument after the program's own path, or null. The path heads the line, split in pieces when it has a space
    // and no quotes: only its first piece is rooted, and none is a flag. A file of the same name later on (shared, beside
    // --share or other files) is not it.
    private static string? Only(IReadOnlyList<string> arguments, string programFileName)
    {
        var parts = arguments.Select(argument => argument.Trim('"')).ToList();
        var program = parts.FindIndex(part => IsProgram(part, programFileName));
        if (program >= 0 && program < parts.Count - 1 &&
            !parts.Take(program + 1).Where((part, index) => part.StartsWith('-') || index > 0 && IsRooted(part)).Any())
            parts.RemoveRange(0, program + 1);
        return parts is [var only] ? only : null;
    }

    private static bool IsRooted(string part)
    {
        try { return Path.IsPathRooted(part); }
        catch (ArgumentException) { return false; }
    }

    private static bool IsProgram(string argument, string programFileName)
    {
        try { return programFileName.Length > 0 && string.Equals(Path.GetFileName(argument), programFileName, StringComparison.OrdinalIgnoreCase); }
        catch (ArgumentException) { return false; }
    }
}

public enum BackgroundReveal { None, Restored, RestoredFront }
