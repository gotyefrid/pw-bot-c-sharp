using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Notes.Core.Logging;

namespace Notes.Core.Control;

/// <summary>
/// Страница в браузере: маленький сервер только на этом компьютере (localhost), как 3D-картинка
/// (<see cref="Notes.Core.Travel.LiveNav"/>). Отдаёт страницу, <c>/state</c> — снимок того, что бот знает сейчас, и принимает
/// <c>POST /command</c> — кнопки. Параметры адреса <c>/state?…</c> (кого показать: <c>for</c>, <c>who</c>) получает функция состояния,
/// что с ними делать, решает она. О заданиях не знает: что делать с командой, решает переданная функция. Команда идёт только с ключом,
/// вписанным в страницу при выдаче: чужой сайт в браузере ключа не видит, а свой заголовок заставляет браузер сперва спросить сервер,
/// и сервер не разрешает. Все маршруты — только запросам с этого компьютера.
/// </summary>
public sealed class PageServer : IDisposable
{
    /// <summary>
    /// Как часто пересобирать состояние: страница спрашивает раз в секунду, чаще незачем (чтение карточек — память игры). Тесты
    /// ставят больше: под нагрузкой между двумя их запросами проходит больше 700 мс, и копия устаревает раньше проверки.
    /// </summary>
    internal TimeSpan StateAge { get; set; } = TimeSpan.FromMilliseconds(700);

    /// <summary>Что в тексте страницы заменяется ключом.</summary>
    public const string TokenPlaceholder = "__NOTES_TOKEN__";

    // Тело команды больше этого, байт, не разбираем
    private const int MaxBody = 4096;
    private const string TokenHeader = "X-Notes-Token";

    private readonly HttpListener _listener;
    private readonly Func<IReadOnlyDictionary<string, string>, JObject> _state;
    private readonly Func<JObject, JToken?> _command;
    private readonly HashSet<string> _allowed;
    private readonly ILogger _log;
    private readonly string _token = NewToken();
    private readonly string _page;
    private readonly object _stateLock = new();
    // Последнее состояние для каждого набора параметров адреса: две вкладки страницы с разным выбором не пересобирают его друг за другом
    private readonly Dictionary<string, (string Json, DateTime At)> _states = [];
    private volatile bool _disposed;

    /// <param name="page">Текст страницы; <see cref="TokenPlaceholder"/> в нём заменяется ключом.</param>
    /// <param name="command">Выполнить команду страницы — обработчик того же вида, что у <see cref="ControlServer"/>: результат или
    /// <see cref="ControlException"/> с текстом для страницы.</param>
    /// <param name="allowed">Какие команды (поле <c>command</c>) страница может слать; остальные — отказ, обработчик не зовётся (даже с ключом:
    /// «старт», «стоп» и игровые команды агента через страницу не пройдут).</param>
    public PageServer(string page, Func<JObject> state, Func<JObject, JToken?> command, IEnumerable<string> allowed, ILogger log)
        : this(page, _ => state(), command, allowed, log)
    {
    }

    /// <param name="state">Состояние для параметров из адреса <c>/state?…</c> (непустые, в UTF-8).</param>
    /// <param name="port">Порт прошлого запуска — пробуется первым, чтобы открытая вкладка браузера нашла окно снова; занят или 0 — свободный.</param>
    public PageServer(string page, Func<IReadOnlyDictionary<string, string>, JObject> state, Func<JObject, JToken?> command, IEnumerable<string> allowed, ILogger log,
        int port = 0)
    {
        _allowed = new HashSet<string>(allowed);
        _state = state;
        _command = command;
        _log = log;
        _page = page.Replace(TokenPlaceholder, _token);
        (_listener, Url) = Open(port);
        new Thread(Serve) { IsBackground = true, Name = "Страница: сервер" }.Start();
    }

    /// <summary>Адрес страницы: порт прошлого запуска, если свободен, иначе любой свободный.</summary>
    public string Url { get; }

    /// <summary>Порт адреса — запомнить до следующего запуска.</summary>
    public int Port => new Uri(Url).Port;

    private static (HttpListener, string) Open(int port)
    {
        if (port is > 0 and <= IPEndPoint.MaxPort)
        {
            try
            {
                return Listen(port);
            }
            catch (Exception e) when (e is HttpListenerException or SocketException)
            {
                // Занят (другое окно бота или чужая программа) — берём свободный
            }
        }
        return Listen(FreePort());
    }

    private static (HttpListener, string) Listen(int port)
    {
        // Порт держит не http.sys, а обычная программа — HttpListener может и запуститься, а ответов не получит: проверяем сами
        var probe = new TcpListener(IPAddress.Loopback, port);
        probe.Start();
        probe.Stop();
        var url = $"http://localhost:{port}/";
        var listener = new HttpListener();
        listener.Prefixes.Add(url);
        try
        {
            listener.Start();
        }
        catch
        {
            listener.Close();
            throw;
        }
        return (listener, url);
    }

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
                "state" => (State(Query(context.Request.RawUrl)), "application/json"),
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

    // POST /command: проверки входа (Refusal) до разбора тела; дальше — запрос канала: обёртка ответа та же, что у канала управления
    // ({"ok":true,"result":…} или {"ok":false,"error":"…"}); выполнена — 200, не выполнена по любой причине — 400
    private void Command(HttpListenerContext context)
    {
        var request = context.Request;
        if (Refusal(request.HttpMethod, request.IsLocal, request.Headers[TokenHeader], _token, Math.Max(0, request.ContentLength64)) is { } refusal)
        {
            Send(context, refusal, Failed(refusal switch { 405 => "Команды принимаются только методом POST", 413 => "Команда слишком большая", _ => "Нет доступа" }));
            return;
        }

        // Тело читаем не больше предела: длину сказали (или нет, если «кусками») — верить нельзя
        var buffer = new byte[MaxBody + 1];
        var length = 0;
        int read;
        while (length < buffer.Length && (read = request.InputStream.Read(buffer, length, buffer.Length - length)) > 0)
            length += read;
        if (length > MaxBody)
        {
            Send(context, 413, Failed("Команда слишком большая"));
            return;
        }

        var reply = ControlServer.Reply(Encoding.UTF8.GetString(buffer, 0, length), Allowed, _log);
        var done = reply.Value<bool>("ok");
        if (done)
            lock (_stateLock)
                _states.Clear();
        Send(context, done ? 200 : 400, reply);
    }

    private JToken? Allowed(JObject request)
        => request["command"]?.Type == JTokenType.String && _allowed.Contains((string)request["command"]!)
            ? _command(request)
            : throw new ControlException("Страница может слать только команды заданий");

    private static JObject Failed(string error) => new() { ["ok"] = false, ["error"] = error };

    // Проверки входа до разбора тела: код отказа или null — можно. Не POST — 405; нет ключа или не тот — 403; тело больше MaxBody — 413
    // (запрос не с этого компьютера отклоняется раньше, на всех маршрутах)
    private static int? Refusal(string method, bool isLocal, string? token, string expected, long bodyLength)
        => !isLocal ? 403
            : !string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) ? 405
            : token is null || expected.Length == 0 || token != expected ? 403
            : bodyLength > MaxBody ? 413
            : null;

    private static void Send(HttpListenerContext context, int status, JObject reply)
    {
        var bytes = Encoding.UTF8.GetBytes(reply.ToString(Formatting.None));
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.ContentLength64 = bytes.Length;
        context.Response.OutputStream.Write(bytes, 0, bytes.Length);
        context.Response.Close();
    }

    // Параметры адреса: сами, в UTF-8 (QueryString http.sys разбирает в кодировке системы — кириллица ломается); пустые — не в счёт,
    // повтор — первый
    private static SortedDictionary<string, string> Query(string? rawUrl)
    {
        var at = rawUrl?.IndexOf('?') ?? -1;
        var query = at >= 0 ? rawUrl!.Substring(at + 1) : "";
        var found = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.Split('&'))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
                continue;
            var name = Uri.UnescapeDataString(part.Substring(0, eq));
            var value = Uri.UnescapeDataString(part.Substring(eq + 1).Replace('+', ' '));
            if (value.Length > 0 && !found.ContainsKey(name))
                found[name] = value;
        }
        return found;
    }

    // Одно состояние на всех (для одних параметров): сеть и страница не должны собирать его наперегонки
    private string State(SortedDictionary<string, string> query)
    {
        var key = string.Join("&", query.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
        lock (_stateLock)
        {
            // Копий запроса за время сборки накопилось сколько угодно — всем один ответ: возраст считаем от конца сборки
            var now = DateTime.UtcNow;
            if (_states.TryGetValue(key, out var last) && now - last.At <= StateAge)
                return last.Json;
            // Устаревшие — прочь: параметры приходят из адреса, словарь не должен расти
            foreach (var old in _states.Where(s => now - s.Value.At > StateAge).Select(s => s.Key).ToList())
                _states.Remove(old);
            var json = JsonConvert.SerializeObject(_state(query));
            _states[key] = (json, DateTime.UtcNow);
            return json;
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
