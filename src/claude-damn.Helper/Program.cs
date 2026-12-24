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
        var dispatcher = new HelperCommandDispatcher(new WindowsHelperSystemExecutor(), gateway);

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
            // Without the gateway this script would keep browsers from opening Claude.
            try { new BrowserRoute(new WindowsSystemProxy()).Remove(); }
            catch (Win32Exception) { result = 1; }
            DnsWatcher.RemoveSession();
            return result;
        }

        using var instance = HelperInstance.TryRegister();
        if (instance is null) return 0;
        ProcessPriority.UseNormal();

        // Accept multiple concurrent pipe connections so read-only status polls never stall behind slow mutations
        while (true)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe();
                await pipe.WaitForConnectionAsync();
                var acceptedPipe = pipe;
                pipe = null;
                _ = Task.Run(() => HandleClientAsync(acceptedPipe, dispatcher));
            }
            catch (IOException)
            {
                pipe?.Dispose();
            }
            catch (ObjectDisposedException)
            {
                pipe?.Dispose();
            }
            catch
            {
                pipe?.Dispose();
                await Task.Delay(100);
            }
        }
    }

    private static async Task HandleClientAsync(
        NamedPipeServerStream pipe,
        HelperCommandDispatcher dispatcher)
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

                var response = await dispatcher.HandleLineAsync(line);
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

    private static NamedPipeServerStream CreatePipe()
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

        return NamedPipeServerStreamAcl.Create(
            PipeName,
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
