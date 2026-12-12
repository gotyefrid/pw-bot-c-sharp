using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Notes.Core.Logging;

namespace Notes.App.Quests;

/// <summary>
/// Страница заданий в браузере: маленький сервер только на этом компьютере (localhost), как 3D-картинка
/// (<see cref="Notes.Core.Travel.LiveNav"/>). Отдаёт вшитую страницу и <c>/state</c> — снимок того, что бот знает сейчас.
/// Только чтение: в игру и бота не пишет, ничего не меняет.
/// </summary>
internal sealed class QuestPageServer : IDisposable
{
    // Как часто пересобирать состояние: страница спрашивает раз в секунду, чаще незачем (чтение карточек — память игры)
    private static readonly TimeSpan StateAge = TimeSpan.FromMilliseconds(700);

    private const string PageResource = "Notes.App.Quests.quests.html";

    private readonly HttpListener _listener = new();
    private readonly Func<JObject> _state;
    private readonly ILogger _log;
    private readonly string _page;
    private readonly object _stateLock = new();
    private string? _lastState;
    private DateTime _lastStateAt;
    private volatile bool _disposed;

    public QuestPageServer(Func<JObject> state, ILogger log)
    {
        _state = state;
        _log = log;
        _page = LoadPage();
        Url = $"http://localhost:{FreePort()}/";
        _listener.Prefixes.Add(Url);
        _listener.Start();
        new Thread(Serve) { IsBackground = true, Name = "Задания: страница" }.Start();
    }

    /// <summary>Адрес страницы; порт — свободный, при каждом запуске свой.</summary>
    public string Url { get; }

    private static string LoadPage()
    {
        using var stream = typeof(QuestPageServer).Assembly.GetManifestResourceStream(PageResource);
        if (stream is null)
            return "<!doctype html><meta charset=\"utf-8\"><p>Страница заданий не вшита в сборку.</p>";
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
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
            var path = context.Request.Url?.AbsolutePath.Trim('/') ?? "";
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
            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes, 0, bytes.Length);
            context.Response.Close();
        }
        catch (Exception e)
        {
            _log.Debug($"Задания в браузере: {e.Message}");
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
