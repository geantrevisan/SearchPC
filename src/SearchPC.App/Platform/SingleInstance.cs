using System.IO.Pipes;
using System.Text;

namespace SearchPC.App.Platform;

/// <summary>
/// Uma única cópia do SearchPC por usuário. A segunda cópia entrega os argumentos à primeira
/// por um pipe local (no Linux/macOS o .NET usa um socket Unix) e encerra.
/// Também é assim que "searchpc --spotlight" abre a pesquisa rápida a partir de um atalho do sistema.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private static readonly string PipeName = Core.AppSettings.InstanceId + "-" + Environment.UserName;
    private readonly CancellationTokenSource _cts = new();
    private Mutex? _mutex;

    public event Action<string[]>? ArgumentsReceived;

    /// <summary>Tenta ser a cópia principal. <paramref name="waitForPrevious"/>: espera a anterior fechar (atualização/reinício).</summary>
    public bool TryAcquire(bool waitForPrevious)
    {
        string id = Core.AppSettings.InstanceId + ".SingleInstance";
        _mutex = new Mutex(false, OperatingSystem.IsWindows() ? @"Local\" + id : id + "." + Environment.UserName);
        try { return _mutex.WaitOne(waitForPrevious ? TimeSpan.FromSeconds(15) : TimeSpan.Zero); }
        catch (AbandonedMutexException) { return true; }
    }

    /// <summary>Entrega os argumentos para a cópia que já está aberta.</summary>
    public static bool SendToRunning(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(2000);
            var bytes = Encoding.UTF8.GetBytes(string.Join('\n', args.Length == 0 ? new[] { "--show" } : args));
            client.Write(bytes);
            return true;
        }
        catch { return false; }
    }

    public void Listen()
    {
        var t = new Thread(() =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    server.WaitForConnectionAsync(_cts.Token).GetAwaiter().GetResult();
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var text = reader.ReadToEnd();
                    ArgumentsReceived?.Invoke(text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Services.Log.Error("Instância única", ex);
                    Thread.Sleep(1000);
                }
            }
        }) { IsBackground = true, Name = "SingleInstance" };
        t.Start();
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
    }
}
