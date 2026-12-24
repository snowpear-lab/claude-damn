using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace ClaudeDamn.Core;

/// <summary>An enabled Claude provider of T3 Code that uses the dedicated program and a profile of its own.</summary>
public sealed record T3Account(string Id, string Name)
{
    internal string Profile => Path.Combine(T3CodeLauncher.ProfileRoot, Id);
}

/// <summary>
/// Official Claude sign-in for those providers. T3 Code has one too, but it hides the error for an incomplete code
/// and then waits five minutes. The code and the credentials stay between the CLI and the browser.
/// </summary>
public static class T3CodeSignIn
{
    /// <summary>Accounts the CLI reports as signed out. One that cannot be read is left out: this never blocks a launch.</summary>
    public static Task<IReadOnlyList<T3Account>> SignedOutAsync(bool disableTelemetry, CancellationToken token) =>
        Task.Run(async () =>
        {
            var signedOut = new List<T3Account>();
            foreach (var account in T3CodeLauncher.DedicatedAccounts())
                if (await IsSignedInAsync(account, disableTelemetry, token) == false) signedOut.Add(account);
            return (IReadOnlyList<T3Account>)signedOut;
        });

    /// <summary>Null when the CLI gave no clear answer.</summary>
    internal static async Task<bool?> IsSignedInAsync(T3Account account, bool disableTelemetry, CancellationToken token)
    {
        // The credentials may be in a file or in the Windows Credential Manager, so only the CLI can tell.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var start = CreateStartInfo(account, ["auth", "status", "--json"], disableTelemetry);
            start.CreateNoWindow = true;
            start.RedirectStandardOutput = true;
            using var process = Process.Start(start)!;
            try
            {
                var status = await process.StandardOutput.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                return ReportsSignedIn(status);
            }
            catch (OperationCanceledException) { process.Kill(); return null; }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException
            or InvalidOperationException or JsonException)
        { return null; }
    }

    internal static bool? ReportsSignedIn(string status)
    {
        using var doc = JsonDocument.Parse(status);
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("loggedIn", out var value)
            ? value.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;
    }

    /// <summary>
    /// Opens the sign-in in a console and the browser, and returns when it ends, whatever the result.
    /// <paramref name="inWindow"/> asks the CLI to open the page in Claude's own window. One that ignores this uses the default browser.
    /// </summary>
    public static async Task RunAsync(T3Account account, bool disableTelemetry, bool inWindow, CancellationToken token)
    {
        // The browser normally hands the result back by itself. Otherwise the code is pasted into this
        // console, which also shows what was wrong with it.
        var start = CreateStartInfo(account, ["auth", "login", "--claudeai"], disableTelemetry);
        if (inWindow) start.Environment["BROWSER"] = ClaudeWindow.Opener;
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("未能打开 Claude 登录窗口。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(); } // Not the whole tree: the browser may be in it.
    }

    internal static ProcessStartInfo CreateStartInfo(T3Account account, IEnumerable<string> arguments, bool disableTelemetry)
    {
        var start = ClaudeCliLauncher.CreateStartInfo(T3CodeLauncher.DedicatedExecutable, arguments, disableTelemetry);
        // Another account or relay must not reach this profile through the inherited environment.
        foreach (var name in start.Environment.Keys.Where(T3CodeLauncher.OverridesAccount).ToArray())
            start.Environment.Remove(name);
        start.Environment["CLAUDE_CONFIG_DIR"] = account.Profile;
        start.WorkingDirectory = Directory.CreateDirectory(account.Profile).FullName;
        return start;
    }
}
