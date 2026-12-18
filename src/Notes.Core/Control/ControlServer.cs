using System;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Notes.Core.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Notes.Core.Control;

/// <summary>Команда не выполнена по понятной причине (нет такой вкладки, бот не подключён): текст уйдёт в ответ как есть.</summary>
public sealed class ControlException(string message) : Exception(message);

/// <summary>
/// Канал управления в окне бота (<see cref="ControlPipe"/>): принимает запросы по одному и отвечает. Что делать с запросом —
/// решает окно (<paramref name="handle"/>: вернуть результат или бросить <see cref="ControlException"/>). Подключиться может
/// только тот же пользователь Windows.
/// </summary>
public sealed class ControlServer : IDisposable
{
    // Подключились и молчат — не держать канал: следующий запрос ждёт
    private static readonly TimeSpan RequestWait = TimeSpan.FromSeconds(5);

    private readonly string _name;
    private readonly Func<JObject, JToken?> _handle;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serving;

    /// <param name="pid">PID окна (имя канала — от него).</param>
    /// <param name="handle">Выполнить запрос (в потоке канала); результат — в <c>"result"</c> ответа.</param>
    public ControlServer(int pid, Func<JObject, JToken?> handle, ILogger log)
    {
        _name = ControlPipe.NameFor(pid);
        _handle = handle;
        _log = log;
        _serving = Task.Run(Serve);
    }

    private async Task Serve()
    {
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = Open();
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                // Запрос — в своей задаче, канал сразу ждёт следующего: пока агент идёт (минуту), статус отвечает
                var taken = pipe;
                pipe = null;
                _ = Task.Run(() => AnswerAndClose(taken));
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                pipe?.Dispose();
                // Клиент оборвал связь — ждём следующего; канал занят чужим процессом — пробовать дальше незачем
                if (e is UnauthorizedAccessException)
                {
                    _log.Warning($"Управление извне не включилось: {e.Message}");
                    return;
                }
            }
        }
    }

    private NamedPipeServerStream Open()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
        return new NamedPipeServerStream(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 4096, 4096, security);
    }

    private async Task AnswerAndClose(NamedPipeServerStream pipe)
    {
        using (pipe)
        {
            try
            {
                await Answer(pipe).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // Клиент не дождался ответа и закрыл канал
            }
        }
    }

    private async Task Answer(NamedPipeServerStream pipe)
    {
        using var reader = new StreamReader(pipe, ControlPipe.Utf8, false, 4096, leaveOpen: true);
        var reading = reader.ReadLineAsync();
        if (await Task.WhenAny(reading, Task.Delay(RequestWait, _stop.Token)).ConfigureAwait(false) != reading)
            return;
        var line = await reading.ConfigureAwait(false);
        if (line is null)
            return;

        // Клиент закрыл канал, не дождавшись ответа (агента прервали) — долгая команда («идти») должна остановиться: ждём конца
        // канала чтением, пока команда выполняется
        using var aborted = new CancellationTokenSource();
        var buffer = new byte[1];
        _ = pipe.ReadAsync(buffer, 0, 1).ContinueWith(read =>
        {
            if (read.IsFaulted || read.IsCanceled || read.Result == 0)
                try
                {
                    aborted.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
        }, TaskScheduler.Default);

        JObject reply;
        ControlRequest.Aborted.Value = aborted.Token;
        try
        {
            reply = Reply(line);
        }
        finally
        {
            ControlRequest.Aborted.Value = CancellationToken.None;
        }
        using var writer = new StreamWriter(pipe, ControlPipe.Utf8, 4096, leaveOpen: true) { NewLine = "\n" };
        await writer.WriteLineAsync(reply.ToString(Formatting.None)).ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
        pipe.WaitForPipeDrain();
    }

    private JObject Reply(string line) => Reply(line, _handle, _log);

    /// <summary>
    /// Обёртка ответа: разобрать строку запроса, выполнить <paramref name="handle"/>, ответить <c>{"ok":true,"result":…}</c>;
    /// <see cref="ControlException"/> — <c>{"ok":false,"error":"…"}</c> с её текстом, не JSON и сбой — тоже ошибкой (сбой — ещё и в лог).
    /// Одна на канал и на страницу заданий.
    /// </summary>
    public static JObject Reply(string line, Func<JObject, JToken?> handle, ILogger log)
    {
        try
        {
            var request = JObject.Parse(line);
            return new JObject { ["ok"] = true, ["result"] = handle(request) ?? JValue.CreateNull() };
        }
        catch (ControlException e)
        {
            return Failed(e.Message);
        }
        catch (JsonException e)
        {
            return Failed($"Запрос не JSON: {e.Message}");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            log.Error($"Команда извне не выполнена: {e.Message}");
            return Failed($"Сбой в окне бота: {e.Message}");
        }
    }

    private static JObject Failed(string error) => new() { ["ok"] = false, ["error"] = error };

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _serving.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }
        _stop.Dispose();
    }
}

/// <summary>Команда извне, которая сейчас выполняется: её отмена — клиент закрыл канал, не дождавшись ответа.</summary>
public static class ControlRequest
{
    public static readonly AsyncLocal<CancellationToken> Aborted = new();
}
