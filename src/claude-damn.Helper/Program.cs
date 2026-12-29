using System.ComponentModel;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using ClaudeDamn.Core;

namespace ClaudeDamn.Helper;

internal static class Program
{
    private const string PipeName = "claude-damn";
    private const int MaxPipeInstances = 16;

    public static async Task<int> Main(string[] args)
    {
        using var gateway = new ManagedGateway();
        var dispatcher = new HelperCommandDispatcher(new WindowsHelperSystemExecutor(), gateway,
            new AppExitWatch(InstallationIdentity.Id + ".App", WindowsProcessInspector.StopAllClaudeAsync).Follow);

        if (args.Any(a => string.Equals(a, "--cleanup-all", StringComparison.OrdinalIgnoreCase)))
        {
            string? statePath = null;
            for (var i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], "--state-path", StringComparison.OrdinalIgnoreCase))
                {
                    statePath = args[i + 1];
                    break;
                }
            }

            var result = await dispatcher.RunCleanupAllAsync(statePath);
            if (!PrivacyGuard.Configure("off").Ok) result = 1;
            // Without the gateway this script would keep browsers from opening Claude.
            try { new BrowserRoute(new WindowsSystemProxy()).Remove(); }
            catch (Win32Exception) { result = 1; }
            // These lines call a program that is about to be deleted.
            try { ClaudeSshConfig.ForUser().Sync(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { result = 1; }
            if (Path.GetDirectoryName(statePath) is { Length: > 0 } data)
            {
                try { ClaudeCodeTelemetry.Withdraw(Path.Combine(data, ClaudeCodeTelemetry.RecordName)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { result = 1; }
                try { CodePrivacy.Withdraw(data); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { result = 1; }
            }
            DnsWatcher.RemoveSession();
            return result;
        }

        using var instance = HelperInstance.TryRegister();
        if (instance is null) return 0;
        ProcessPriority.UseNormal();

        await ListenAsync(PipeName, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            dispatcher.HandleLineAsync, CancellationToken.None);
        return 0;
    }

    /// <summary>Answers several connections at once, so a slow command never makes the helper look offline.</summary>
    internal static async Task ListenAsync(string name, SecurityIdentifier server, Func<string?, Task<object>> handle,
        CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe(name, server);
                await pipe.WaitForConnectionAsync(token);
                var acceptedPipe = pipe;
                _ = Task.Run(() => HandleClientAsync(acceptedPipe, handle));
            }
            catch (Exception)
            {
                pipe?.Dispose();
                // No pipe, for example because every instance is busy. Do not spin until one is free.
                if (pipe is null) await Task.Delay(100);
            }
        }
    }

    private static async Task HandleClientAsync(
        NamedPipeServerStream pipe,
        Func<string?, Task<object>> handle)
    {
        using (pipe)
        {
            try
            {
                using var ioTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                using var reader = new StreamReader(
                    pipe,
                    Encoding.UTF8,
                    detectEncodingFromByteOrderMarks: true,
                    bufferSize: 4096,
                    leaveOpen: true);
                await using var writer = new StreamWriter(
                    pipe,
                    new UTF8Encoding(false),
                    4096,
                    leaveOpen: true)
                {
                    AutoFlush = true
                };

                var line = await reader.ReadLineAsync(ioTimeout.Token);
                if (line is null)
                {
                    return;
                }

                var response = await handle(line);
                await writer.WriteLineAsync(JsonSerializer.Serialize(response).AsMemory(), ioTimeout.Token);
            }
            catch (IOException)
            {
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <param name="server">
    /// Who may add instances after the first one. In use this is the administrators group, which only the elevated helper
    /// acts as. Granting it to the user would let any of their programs pose as the helper.
    /// </param>
    internal static NamedPipeServerStream CreatePipe(string name, SecurityIdentifier server)
    {
        var security = new PipeSecurity();
        var currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser is not null)
        {
            security.AddAccessRule(new PipeAccessRule(
                currentUser,
                PipeAccessRights.ReadWrite,
                AccessControlType.Allow));
        }
        security.AddAccessRule(new PipeAccessRule(
            server, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            name,
            PipeDirection.InOut,
            MaxPipeInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0,
            0,
            security,
            HandleInheritability.None,
            0);
    }
}
