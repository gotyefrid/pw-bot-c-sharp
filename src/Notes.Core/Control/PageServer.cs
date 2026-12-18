using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Notes.Core.Logging;

namespace Notes.Core.Control;

/// <summary>Ответ на команду страницы: код (200 — сделано) и текст — что сделано или что не так.</summary>
public sealed record QuestPageReply(int Status, string Text);

/// <summary>
/// Страница в браузере: маленький сервер только на этом компьютере (localhost), как 3D-картинка
/// (<see cref="Notes.Core.Travel.LiveNav"/>). Отдаёт страницу, <c>/state</c> — снимок того, что бот знает сейчас, и принимает
/// <c>POST /command</c> — кнопки. О заданиях не знает: что делать с командой, решает переданная функция. Команда идёт только с ключом,
/// вписанным в страницу при выдаче: чужой сайт в браузере ключа не видит, а свой заголовок заставляет браузер сперва спросить сервер,
/// и сервер не разрешает. Все маршруты — только запросам с этого компьютера.
/// </summary>
public sealed class PageServer : IDisposable
{
    // Как часто пересобирать состояние: страница спрашивает раз в секунду, чаще незачем (чтение карточек — память игры)
    private static readonly TimeSpan StateAge = TimeSpan.FromMilliseconds(700);

    /// <summary>Что в тексте страницы заменяется ключом.</summary>
    public const string TokenPlaceholder = "__NOTES_TOKEN__";

    // Тело команды больше этого, байт, не разбираем
    private const int MaxBody = 4096;
    private const string TokenHeader = "X-Notes-Token";

    private readonly HttpListener _listener = new();
    private readonly Func<JObject> _state;
    private readonly Func<JObject, QuestPageReply> _command;
    private readonly ILogger _log;
    private readonly string _token = NewToken();
    private readonly string _page;
    private readonly object _stateLock = new();
    private string? _lastState;
    private DateTime _lastStateAt;
    private volatile bool _disposed;

    /// <param name="page">Текст страницы; <see cref="TokenPlaceholder"/> в нём заменяется ключом.</param>
    /// <param name="command">Выполнить команду страницы (в потоке окна): ответ или <see cref="ControlException"/> — окно не ответило.</param>
    public PageServer(string page, Func<JObject> state, Func<JObject, QuestPageReply> command, ILogger log)
    {
        _state = state;
        _command = command;
        _log = log;
        _page = page.Replace(TokenPlaceholder, _token);
        Url = $"http://localhost:{FreePort()}/";
        _listener.Prefixes.Add(Url);
        _listener.Start();
        new Thread(Serve) { IsBackground = true, Name = "Страница: сервер" }.Start();
    }

    /// <summary>Адрес страницы; порт — свободный, при каждом запуске свой.</summary>
    public string Url { get; }

    private static string NewToken()
    {
        var bytes = new byte[16];
        using var random = RandomNumberGenerator.Create();
        random.GetBytes(bytes);
        return BitConverter.ToString(bytes).Replace("-", "");
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private void Serve()
    {
        while (!_disposed)
        {
            HttpListenerContext context;
            try
            {
                context = _listener.GetContext();
            }
            catch (Exception) when (_disposed)
            {
                return;
            }
            catch (HttpListenerException)
            {
                return;
            }

            ThreadPool.QueueUserWorkItem(_ => Answer(context));
        }
    }

    private void Answer(HttpListenerContext context)
    {
        try
        {
            // http.sys слушает порт на всех адресах: страница (с ключом) и состояние — только запросам с этого компьютера
            if (!context.Request.IsLocal)
            {
                context.Response.StatusCode = 403;
                context.Response.Close();
                return;
            }
            var path = context.Request.Url?.AbsolutePath.Trim('/') ?? "";
            if (path == "command")
            {
                Command(context);
                return;
            }
            var (body, type) = path switch
            {
                "" => (_page, "text/html"),
                "state" => (State(), "application/json"),
                _ => ((string?)null, ""),
            };
            if (body is null)
            {
                context.Response.StatusCode = 404;
                context.Response.Close();
                return;
            }

            var bytes = Encoding.UTF8.GetBytes(body);
            context.Response.ContentType = type + "; charset=utf-8";
            context.Response.Headers["Cache-Control"] = "no-store";
            // Чужой сайт не может вставить страницу во фрейм и подсунуть нажатие на кнопку
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'";
            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes, 0, bytes.Length);
            context.Response.Close();
        }
        catch (Exception e)
        {
            _log.Debug($"Страница: {e.Message}");
            try
            {
                context.Response.StatusCode = 500;
                context.Response.Close();
            }
            catch (Exception)
            {
                // Страницу закрыли посреди ответа — не беда
            }
        }
    }

    // POST /command: проверки входа (Refusal) до разбора тела; ошибка — {"ok":false,"problem":"…"} с кодом
    private void Command(HttpListenerContext context)
    {
        var request = context.Request;
        QuestPageReply reply;
        if (Refusal(request.HttpMethod, request.IsLocal, request.Headers[TokenHeader], _token, Math.Max(0, request.ContentLength64)) is { } refusal)
            reply = new QuestPageReply(refusal, refusal switch { 405 => "Команды принимаются только методом POST", 413 => "Команда слишком большая", _ => "Нет доступа" });
        else
            reply = Run(request);

        var json = new JObject { ["ok"] = reply.Status == 200 };
        json[reply.Status == 200 ? "done" : "problem"] = reply.Text;
        Send(context, reply.Status, JsonConvert.SerializeObject(json));
    }

    // Проверки входа до разбора тела: код отказа или null — можно. Не POST — 405; нет ключа или не тот — 403; тело больше MaxBody — 413
    // (запрос не с этого компьютера отклоняется раньше, на всех маршрутах)
    private static int? Refusal(string method, bool isLocal, string? token, string expected, long bodyLength)
        => !isLocal ? 403
            : !string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) ? 405
            : token is null || expected.Length == 0 || token != expected ? 403
            : bodyLength > MaxBody ? 413
            : null;

    private QuestPageReply Run(HttpListenerRequest request)
    {
        try
        {
            // Тело читаем не больше предела: длину сказали (или нет, если «кусками») — верить нельзя
            var buffer = new byte[MaxBody + 1];
            var length = 0;
            int read;
            while (length < buffer.Length && (read = request.InputStream.Read(buffer, length, buffer.Length - length)) > 0)
                length += read;
            if (length > MaxBody)
                return new QuestPageReply(413, "Команда слишком большая");

            JObject command;
            try
            {
                command = JObject.Parse(Encoding.UTF8.GetString(buffer, 0, length));
            }
            catch (JsonException)
            {
                return new QuestPageReply(400, "Не понял команду");
            }

            var reply = _command(command);
            if (reply.Status == 200)
                lock (_stateLock)
                    _lastState = null;
            return reply;
        }
        catch (ControlException e)
        {
            return new QuestPageReply(503, e.Message);
        }
        catch (Exception e)
        {
            _log.Debug($"Страница: команда — {e}");
            return new QuestPageReply(500, "Не получилось выполнить команду");
        }
    }

    private static void Send(HttpListenerContext context, int status, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.ContentLength64 = bytes.Length;
        context.Response.OutputStream.Write(bytes, 0, bytes.Length);
        context.Response.Close();
    }

    // Одно состояние на всех: сеть и страница не должны собирать его наперегонки
    private string State()
    {
        lock (_stateLock)
        {
            if (_lastState is null || DateTime.UtcNow - _lastStateAt > StateAge)
            {
                _lastState = JsonConvert.SerializeObject(_state());
                _lastStateAt = DateTime.UtcNow;
            }
            return _lastState;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch (ObjectDisposedException)
        {
            // Уже закрыт
        }
    }
}
