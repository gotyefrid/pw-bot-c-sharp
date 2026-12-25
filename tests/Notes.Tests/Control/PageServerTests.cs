using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using Notes.Core.Control;
using Notes.Core.Logging;
using Xunit;

namespace Notes.Tests.Control;

/// <summary>Сервер страницы: настоящие HTTP-запросы на localhost (проверки входа, ключ, обёртка ответа). Запрос с другого устройства так не проверить.</summary>
public class PageServerTests : IDisposable
{
    private sealed class NoLog : ILogger
    {
        public void Log(LogLevel level, string message)
        {
        }
    }

    private sealed record Answer(int Status, string Body, WebHeaderCollection Headers);

    // Копия состояния не устаревает за время теста: проверяем, что сбрасывает её только успешная команда, а не часы
    private static readonly TimeSpan KeepState = TimeSpan.FromMinutes(5);

    private int _states;
    private readonly List<JObject> _commands = [];
    private Func<JObject, JToken?> _handler;
    private readonly PageServer _server;
    private readonly string _token;

    public PageServerTests()
    {
        _handler = c => new JObject { ["done"] = "сделано " + (string?)c["do"] };
        _server = new PageServer("<html>key=__NOTES_TOKEN__</html>", () => new JObject { ["n"] = ++_states }, c =>
        {
            _commands.Add(c);
            return _handler(c);
        }, QuestPageFor.Commands, new NoLog()) { StateAge = KeepState };
        _token = Get("").Body.Replace("<html>key=", "").Replace("</html>", "");
    }

    public void Dispose() => _server.Dispose();

    private Answer Get(string path) => Send("GET", path);

    private Answer Send(string method, string path, string? token = null, string? body = null, bool chunked = false, byte[]? raw = null)
    {
        var request = (HttpWebRequest)WebRequest.Create(_server.Url + path);
        request.Method = method;
        request.Timeout = 5000;
        if (token is not null)
            request.Headers["X-Notes-Token"] = token;
        var bytes = raw ?? (body is null ? null : Encoding.UTF8.GetBytes(body));
        if (bytes is not null)
        {
            request.ContentType = "application/json";
            if (chunked)
                request.SendChunked = true;
            else
                request.ContentLength = bytes.Length;
            using var stream = request.GetRequestStream();
            stream.Write(bytes, 0, bytes.Length);
        }
        try
        {
            using var response = (HttpWebResponse)request.GetResponse();
            return Read(response);
        }
        catch (WebException e) when (e.Response is HttpWebResponse failed)
        {
            using (failed)
                return Read(failed);
        }
    }

    private static Answer Read(HttpWebResponse response)
    {
        using var reader = new StreamReader(response.GetResponseStream()!, Encoding.UTF8);
        return new Answer((int)response.StatusCode, reader.ReadToEnd(), response.Headers);
    }

    private Answer Command(string json, string? token = null) => Send("POST", "command", token ?? _token, json);

    [Fact]
    public void Page_has_key_instead_of_placeholder_and_cannot_be_framed()
    {
        var page = Get("");

        Assert.Equal(200, page.Status);
        Assert.Equal(32, _token.Length);
        Assert.DoesNotContain("__NOTES_TOKEN__", page.Body);
        Assert.Equal("DENY", page.Headers["X-Frame-Options"]);
        Assert.Equal("frame-ancestors 'none'", page.Headers["Content-Security-Policy"]);
    }

    [Fact]
    public void State_comes_from_function_and_is_kept_for_a_moment()
    {
        var first = JObject.Parse(Get("state").Body);
        var second = JObject.Parse(Get("state").Body);

        Assert.Equal(first["n"], second["n"]);
        Assert.Equal(1, _states);
    }

    // Сборка дольше, чем живёт копия: запросы, пришедшие за это время, получают её ответ, а не пересобирают по очереди каждый
    [Fact]
    public async System.Threading.Tasks.Task Requests_waiting_for_slow_state_share_one_answer()
    {
        var built = 0;
        using var started = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        using var server = new PageServer("<html></html>", _ =>
        {
            started.Set();
            finish.Wait(TimeSpan.FromSeconds(30));
            return new JObject { ["n"] = Interlocked.Increment(ref built) };
        }, _ => null, ["quest_rule"], new NoLog()) { StateAge = TimeSpan.FromSeconds(2) };
        async System.Threading.Tasks.Task<string> Ask()
        {
            using var client = new WebClient();
            return await client.DownloadStringTaskAsync(server.Url + "state");
        }

        var first = Ask();
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        var waiting = new[] { Ask(), Ask(), Ask() };
        await System.Threading.Tasks.Task.Delay(2500);
        finish.Set();

        Assert.Equal(await first, (await System.Threading.Tasks.Task.WhenAll(waiting))[0]);
        Assert.Equal(1, built);
    }

    // Порт прошлого запуска — тот же адрес; занят (другим окном бота или обычной программой) — свободный, страница всё равно открывается
    [Fact]
    public void Remembered_port_is_reused_and_busy_one_gives_a_free_port()
    {
        var port = _server.Port;
        _server.Dispose();
        using (var again = new PageServer("<html></html>", _ => new JObject(), _ => null, ["quest_rule"], new NoLog(), port))
        {
            Assert.Equal(port, again.Port);
            using var second = new PageServer("<html>второй</html>", _ => new JObject(), _ => null, ["quest_rule"], new NoLog(), port);
            Assert.NotEqual(port, second.Port);
            using var client = new WebClient { Encoding = Encoding.UTF8 };
            Assert.Equal("<html>второй</html>", client.DownloadString(second.Url));
        }

        var other = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port);
        other.Start();
        try
        {
            using var third = new PageServer("<html></html>", _ => new JObject(), _ => null, ["quest_rule"], new NoLog(), port);
            Assert.NotEqual(port, third.Port);
        }
        finally
        {
            other.Stop();
        }
    }

    // Параметры адреса — функции состояния (кириллица в UTF-8, пустые не в счёт); другой выбор — состояние собирается заново, не берётся
    // чужое; у каждого выбора своё недавнее (две вкладки страницы с разным выбором не пересобирают его друг за другом)
    [Fact]
    public void State_for_choice_from_address_is_built_for_it()
    {
        var asked = new List<string>();
        using var server = new PageServer("<html></html>", q =>
        {
            var view = new JObject { ["for"] = q.TryGetValue("for", out var f) ? f : null, ["who"] = q.TryGetValue("who", out var w) ? w : null };
            asked.Add($"{view["for"]}|{view["who"]}");
            return view;
        }, _ => null, ["quest_rule"], new NoLog()) { StateAge = KeepState };
        string State(string path)
        {
            using var client = new WebClient { Encoding = Encoding.UTF8 };
            var view = JObject.Parse(client.DownloadString(server.Url + path));
            return $"{view["for"]}|{view["who"]}";
        }

        Assert.Equal("|Бета", State("state?who=" + Uri.EscapeDataString("Бета")));
        Assert.Equal("|", State("state?who="));
        Assert.Equal("group:2|Гамма Два", State("state?for=group%3A2&who=" + Uri.EscapeDataString("Гамма Два")));
        Assert.Equal("nick:Бета|", State("state?for=" + Uri.EscapeDataString("nick:Бета")));
        Assert.Equal(["|Бета", "|", "group:2|Гамма Два", "nick:Бета|"], asked);

        Assert.Equal("|Бета", State("state?who=" + Uri.EscapeDataString("Бета")));
        Assert.Equal("group:2|Гамма Два", State("state?who=" + Uri.EscapeDataString("Гамма Два") + "&for=group:2"));
        Assert.Equal(4, asked.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong")]
    [InlineData("")]
    public void Command_without_right_key_is_403_and_handler_not_called(string? token)
    {
        var answer = token is null ? Send("POST", "command", null, "{}") : Command("{}", token);

        Assert.Equal(403, answer.Status);
        Assert.Empty(_commands);
    }

    [Fact]
    public void Key_in_other_case_is_403()
    {
        Assert.Equal(403, Command("""{ "do": "pin" }""", _token.ToLowerInvariant()).Status);
        Assert.Empty(_commands);
    }

    [Fact]
    public void Only_post_and_options_gets_no_permissive_headers()
    {
        Assert.Equal(405, Get("command").Status);
        var options = Send("OPTIONS", "command", _token);

        Assert.Equal(405, options.Status);
        Assert.Null(options.Headers["Access-Control-Allow-Origin"]);
        Assert.Null(options.Headers["Access-Control-Allow-Headers"]);
        Assert.Empty(_commands);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Big_body_is_413_with_length_and_chunked(bool chunked)
    {
        var answer = Send("POST", "command", _token, chunked: chunked, raw: Encoding.UTF8.GetBytes(new string('a', 5000)));

        Assert.Equal(413, answer.Status);
        Assert.Empty(_commands);
    }

    [Fact]
    public void Not_json_is_refused_with_text_and_right_request_reaches_handler_whole()
    {
        var bad = Command("не json");
        Assert.Equal(400, bad.Status);
        Assert.False((bool)JObject.Parse(bad.Body)["ok"]!);
        Assert.Contains("Запрос не JSON", (string?)JObject.Parse(bad.Body)["error"]);
        Assert.Empty(_commands);

        var good = Command("""{ "command": "quest_rule", "do": "pin", "id": 1204, "on": true }""");

        Assert.Equal(200, good.Status);
        // Обёртка ответа — как у канала управления
        Assert.True((bool)JObject.Parse(good.Body)["ok"]!);
        Assert.Equal("сделано pin", (string?)JObject.Parse(good.Body)["result"]!["done"]);
        Assert.Equal(1204, (int?)_commands[0]["id"]);
        Assert.True((bool?)_commands[0]["on"]);
    }

    [Fact]
    public void Handler_error_text_goes_to_page_and_success_resets_state_copy()
    {
        Get("state");
        _handler = _ => throw new ControlException("Окно бота занято и не ответило");

        var failed = Command("""{ "command": "quest_rule", "do": "pin", "id": 1 }""");
        Assert.Equal(400, failed.Status);
        Assert.False((bool)JObject.Parse(failed.Body)["ok"]!);
        Assert.Equal("Окно бота занято и не ответило", (string?)JObject.Parse(failed.Body)["error"]);
        Get("state");
        Assert.Equal(1, _states);

        _handler = _ => new JObject();
        Command("""{ "command": "quest_rule", "do": "pin", "id": 1 }""");
        Get("state");
        Assert.Equal(2, _states);
    }

    // «Старт» и «Стоп» страницы: с ключом — да; чужой сайт (без ключа, с чужим, по чужому имени хоста) — нет, обработчик не зовётся
    [Fact]
    public void Run_command_needs_the_key_and_local_host_name()
    {
        const string start = """{ "command": "quest_run", "do": "start", "for": "group:1" }""";

        Assert.Equal(403, Send("POST", "command", null, start).Status);
        Assert.Equal(403, Command(start, "чужой".GetHashCode().ToString()).Status);
        Assert.Equal(405, Send("GET", "command", _token).Status);
        var foreign = (HttpWebRequest)WebRequest.Create(_server.Url);
        foreign.Host = "example.com:" + _server.Port;
        Assert.Equal(HttpStatusCode.BadRequest, ((HttpWebResponse)Assert.Throws<WebException>(() => foreign.GetResponse()).Response!).StatusCode);
        Assert.Empty(_commands);

        Assert.Equal(200, Command(start).Status);
        Assert.Equal("quest_run", (string?)Assert.Single(_commands)["command"]);
    }

    // Очередь заданий — команда страницы
    [Fact]
    public void Queue_command_reaches_handler()
    {
        var answer = Command("""{ "command": "quest_queue", "do": "add", "id": 1204 }""");

        Assert.Equal(200, answer.Status);
        Assert.Equal("quest_queue", (string?)Assert.Single(_commands)["command"]);
    }

    // Даже с верным ключом страница шлёт только разрешённые команды: старт, стоп и set не доходят до обработчика
    [Theory]
    [InlineData("""{ "command": "start", "tab": 1 }""")]
    [InlineData("""{ "command": "set", "path": "walk.jumps", "value": false }""")]
    [InlineData("""{ "do": "pin", "id": 1 }""")]
    [InlineData("""{ "command": 5 }""")]
    public void Not_allowed_command_is_refused_and_handler_not_called(string json)
    {
        var answer = Command(json);

        Assert.Equal(400, answer.Status);
        Assert.False((bool)JObject.Parse(answer.Body)["ok"]!);
        Assert.Equal("Страница может слать только команды заданий", (string?)JObject.Parse(answer.Body)["error"]);
        Assert.Empty(_commands);
    }

    [Fact]
    public void Allowed_command_reaches_handler()
    {
        Assert.Equal(200, Command("""{ "command": "quest_rule", "do": "pin", "id": 1 }""").Status);
        Assert.Single(_commands);
    }

    [Fact]
    public void Unknown_path_is_404()
        => Assert.Equal(404, Get("nothing").Status);
}
