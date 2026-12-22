using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GuardCenter
{
    internal sealed class PowerModeIpcMessage
    {
        public string Action { get; set; }
        public string Mode { get; set; }
    }

    internal sealed class PowerModeIpcReply
    {
        public bool Success { get; set; }
        public string Message { get; set; }
        public string Mode { get; set; }
        public string DefaultMode { get; set; }
    }

    // Local machine mode control. Decisions about tasks belong to the calling agent.
    internal sealed class PowerModeIpcServer : IDisposable
    {
        private const string PipeName = "GuardCenter.PowerModes";
        private readonly Func<PowerModeIpcMessage, PowerModeIpcReply> handler;
        internal const int RetryDelayMilliseconds = 500;
        private readonly string pipeName;
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private Task worker;

        public PowerModeIpcServer(Func<PowerModeIpcMessage, PowerModeIpcReply> handler)
            : this(handler, PipeName) { }

        internal PowerModeIpcServer(Func<PowerModeIpcMessage, PowerModeIpcReply> handler, string pipeName)
        {
            this.handler = handler;
            this.pipeName = pipeName;
        }

        public void Start()
        {
            worker = Task.Run(async delegate
            {
                while (!stop.IsCancellationRequested)
                {
                    bool failed = false;
                    try
                    {
                        using (var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                            PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
                        {
                            await pipe.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                            using (var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, true))
                            using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true))
                            {
                                writer.AutoFlush = true;
                                PowerModeIpcReply reply;
                                try
                                {
                                    string line = await reader.ReadLineAsync()
                                        .WaitAsync(TimeSpan.FromSeconds(12)).ConfigureAwait(false);
                                    if (line == null || line.Length > 2048)
                                        throw new InvalidDataException("無效的 IPC 要求。");
                                    var request = JsonSerializer.Deserialize<PowerModeIpcMessage>(line);
                                    if (request == null || (request.Action != "status"
                                        && request.Action != "set"
                                        && request.Action != "default"
                                        && request.Action != "restore"))
                                        throw new InvalidDataException("不支援的電源操作。");
                                    reply = handler(request);
                                }
                                catch (Exception ex)
                                {
                                    reply = new PowerModeIpcReply { Success = false, Message = ex.Message };
                                }
                                await writer.WriteLineAsync(JsonSerializer.Serialize(reply))
                                    .ConfigureAwait(false);
                            }
                        }
                    }
                    catch (OperationCanceledException) { return; }
                    catch (ObjectDisposedException) { return; }
                    catch (Exception ex)
                    {
                        AppLog.WriteRepeating("Power Guard", "mode-ipc", "Mode IPC: " + ex.Message);
                        failed = true;
                    }

                    // Without a pause, a pipe that cannot be created would keep one core busy.
                    if (failed)
                    {
                        stop.Token.WaitHandle.WaitOne(RetryDelayMilliseconds);
                    }
                }
            });
        }

        public void Dispose()
        {
            stop.Cancel();
            try { if (worker != null) worker.Wait(700); } catch { }
            stop.Dispose();
        }

        public static bool TrySend(PowerModeIpcMessage request, out PowerModeIpcReply reply, out string error)
        {
            return TrySend(request, PipeName, out reply, out error);
        }

        internal static bool TrySend(PowerModeIpcMessage request, string pipeName,
            out PowerModeIpcReply reply, out string error)
        {
            reply = null;
            try
            {
                using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
                {
                    pipe.Connect(2500);
                    using (var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, true))
                    using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true))
                    {
                        writer.AutoFlush = true;
                        writer.WriteLine(JsonSerializer.Serialize(request));
                        var responseTask = reader.ReadLineAsync();
                        if (!responseTask.Wait(12000))
                            throw new TimeoutException("Guard Center IPC 沒有及時回覆。");
                        reply = JsonSerializer.Deserialize<PowerModeIpcReply>(responseTask.Result ?? "");
                        if (reply == null) throw new IOException("Guard Center 沒有回覆。");
                        error = reply.Success ? string.Empty : reply.Message ?? "操作失敗";
                        return reply.Success;
                    }
                }
            }
            catch (Exception ex)
            {
                error = "無法連線到 Guard Center：" + ex.Message;
                return false;
            }
        }
    }

    internal static class PowerModeCommandLine
    {
        public static bool TryHandle(string[] args)
        {
            if (args == null || args.Length < 2 ||
                !string.Equals(args[0], "--power-mode", StringComparison.OrdinalIgnoreCase))
                return false;

            string action = args[1].ToLowerInvariant();
            if (action != "status" && action != "set" &&
                action != "default" && action != "restore")
            {
                Console.Error.WriteLine("用法：--power-mode status|set <mode>|default <mode>|restore");
                Environment.ExitCode = 2;
                return true;
            }

            string mode = action == "set" || action == "default"
                ? PowerModeNames.Normalize(args.Length > 2 ? args[2] : null) : null;
            if ((action == "set" || action == "default") && mode == null)
            {
                Console.Error.WriteLine("模式必須是 server、balanced 或 performance。");
                Environment.ExitCode = 2;
                return true;
            }

            PowerModeIpcReply reply;
            string error;
            bool success = PowerModeIpcServer.TrySend(
                new PowerModeIpcMessage { Action = action, Mode = mode }, out reply, out error);
            Console.WriteLine(success ? JsonSerializer.Serialize(reply) : error);
            Environment.ExitCode = success ? 0 : 2;
            return true;
        }
    }
}
