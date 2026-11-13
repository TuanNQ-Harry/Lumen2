using System.IO;
using System.IO.Pipes;
using System.Text;

namespace Lumen2.App;

/// <summary>Coordinates single-instance startup and forwards CLI arguments via named pipe.</summary>
public sealed class SingleInstanceCoordinator : IDisposable
{
    private const string DefaultMutexName = @"Local\Lumen2.App.SingleInstance";
    private const string DefaultPipeName = "Lumen2.App.SingleInstance.Open";

    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();
    private Task? _serverTask;
    private bool _disposed;

    /// <summary>Gets whether this process holds primary single-instance ownership.</summary>
    public bool IsPrimaryInstance { get; }

    /// <summary>Raised when a secondary instance forwards CLI arguments.</summary>
    public event Action<string[]>? ArgumentsReceived;

    /// <summary>Creates a coordinator and acquires primary instance ownership if available.</summary>
    public SingleInstanceCoordinator(
        string mutexName = DefaultMutexName,
        string pipeName = DefaultPipeName)
    {
        _pipeName = pipeName;
        _mutex = new Mutex(initiallyOwned: true, mutexName, out var createdNew);
        IsPrimaryInstance = createdNew;
    }

    /// <summary>Starts listening on the named pipe when running as the primary instance.</summary>
    public void StartListening()
    {
        if (!IsPrimaryInstance || _disposed || _serverTask is not null)
        {
            return;
        }

        _serverTask = Task.Run(() => ListenLoopAsync(_cts.Token));
    }

    /// <summary>Forwards arguments from a secondary instance to the primary instance.</summary>
    public static bool TrySendArgumentsToPrimary(
        string[] args,
        string pipeName = DefaultPipeName,
        int timeoutMs = 1500)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
            client.Connect(timeoutMs);

            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true);
            foreach (var arg in args)
            {
                if (!string.IsNullOrWhiteSpace(arg))
                {
                    writer.WriteLine(arg);
                }
            }

            writer.Flush();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                using var reader = new StreamReader(server, Encoding.UTF8);
                var received = new List<string>();
                while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        received.Add(line);
                    }
                }

                if (received.Count > 0)
                {
                    ArgumentsReceived?.Invoke([.. received]);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                if (!ct.IsCancellationRequested)
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();

        if (IsPrimaryInstance)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
            }
        }

        _mutex.Dispose();
    }
}
