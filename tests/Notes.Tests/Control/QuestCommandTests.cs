using System.Collections.Generic;
using System.Linq;
using System;
using System.Diagnostics;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Control;
using Notes.Core.Logging;
using Notes.Core.Settings;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Control;

/// <summary>Протокол команды заданий (<c>quest_rule</c>): разбор запроса и ответ с действующими правилами.</summary>
[Collection("control-pipe")]
public class QuestCommandTests
{
    private readonly QuestSettings _settings = new() { SkipNames = [] };
    private readonly QuestOrders _orders = new();
    private readonly Dictionary<int, QuestInfo> _quests = new()
    {
        [1] = new QuestInfo(1, "Волки", 0, QuestGoals.Kill, 0, [], []),
        [2] = new QuestInfo(2, "Медведи", 0, QuestGoals.Kill, 0, [], []),
    };

    private QuestCommandResult Run(string json)
        => QuestCommand.Run(JObject.Parse(json), _settings, _orders, id => _quests.TryGetValue(id, out var q) ? q : null);

    [Theory]
    [InlineData("now")]
    [InlineData("skip")]
    [InlineData("pin")]
    [InlineData("never")]
    [InlineData("force")]
    public void Each_do_parses_to_its_command_and_on_defaults_to_true(string what)
    {
        var command = QuestCommand.Parse(JObject.Parse($$"""{ "do": "{{what}}", "id": 7, "name": " Волки " }"""));

        Assert.Equal(new QuestRuleCommand(what, true, 7, "Волки"), command);
        Assert.False(QuestCommand.Parse(JObject.Parse($$"""{ "do": "{{what}}", "name": "Волки", "on": false }"""))!.On);
    }

    [Theory]
    [InlineData("""{ "do": "dance", "id": 1 }""", "Не понял команду")]
    [InlineData("""{ "do": 5, "id": 1 }""", "Не понял команду")]
    [InlineData("""{ "do": "pin", "id": 1, "on": "да" }""", "on")]
    [InlineData("""{ "do": "pin", "id": "один" }""", "число")]
    [InlineData("""{ "do": "pin", "id": 99999999999 }""", "число")]
    [InlineData("""{ "do": "pin" }""", "Нужен номер")]
    [InlineData("""{ "do": "pin", "name": "  " }""", "Нужен номер")]
    [InlineData("""{ "do": "now", "id": 999 }""", "ни в журнале, ни в доступных")]
    public void Bad_request_fails_with_text_and_changes_nothing(string json, string problem)
    {
        _orders.State = new QuestOrderState(2, [], 5) { Pinned = ["Медведи"] };

        var e = Assert.Throws<ControlException>(() => Run(json));

        Assert.Contains(problem, e.Message);
        Assert.Equal(["Медведи"], _orders.State.Pinned);
        Assert.Equal("2||5|Медведи", _orders.State.Fingerprint);
    }

    [Theory]
    [InlineData("""{ "do": "order" }""", "names")]
    [InlineData("""{ "do": "order", "names": "Волки" }""", "names")]
    [InlineData("""{ "do": "order", "names": ["Волки", 5], "moved": "Волки" }""", "names")]
    [InlineData("""{ "do": "order", "names": ["Волки"] }""", "moved")]
    [InlineData("""{ "do": "order", "names": ["Волки"], "moved": "Медведи" }""", "moved")]
    public void Bad_order_fails_and_keeps_pins(string json, string problem)
    {
        _orders.State = _orders.State with { Pinned = ["Медведи"] };

        var e = Assert.Throws<ControlException>(() => Run(json));

        Assert.Contains(problem, e.Message);
        Assert.Equal(["Медведи"], _orders.State.Pinned);
    }

    // Хвост ответа порядка группы: у всех или у скольких и кому не записано
    [Fact]
    public void Group_whose_names_members_without_tab()
    {
        Assert.Equal("у всех 3 участников", QuestCommand.GroupWhose(3, []));
        Assert.Equal("у 2 из 3 участников; не записано: Помощник (вкладки в окне нет)", QuestCommand.GroupWhose(2, ["Помощник (вкладки в окне нет)"]));
    }

    [Fact]
    public void Reply_has_done_and_rules_matching_settings_and_orders()
    {
        Run("""{ "do": "pin", "id": 2 }""");
        Run("""{ "do": "force", "name": "Старый маяк" }""");
        Run("""{ "do": "skip", "id": 2 }""");
        var result = Run("""{ "do": "now", "id": 1 }""");

        Assert.Equal("Пройти сейчас: «Волки»", (string?)result.Reply["done"]);
        var rules = (JObject)result.Reply["rules"]!;
        Assert.Equal(1, (int?)rules["now"]);
        Assert.Equal([2], rules["skipNow"]!.Select(t => (int)t));
        Assert.Equal(_orders.State.Pinned, rules["pinned"]!.Select(t => (string?)t));
        Assert.Equal(["Старый маяк"], rules["force"]!.Select(t => (string?)t));
        Assert.Equal(_settings.SkipNames, rules["never"]!.Select(t => (string?)t));
        Assert.True(Run("""{ "do": "never", "id": 1 }""").SettingsChanged);
    }

    private sealed class NoLog : ILogger
    {
        public void Log(LogLevel level, string message)
        {
        }
    }

    // Через настоящий канал управления: правило применилось, ошибка пришла текстом
    [Fact]
    public void Through_real_channel_rule_applies_and_error_comes_as_text()
    {
        var pid = Process.GetCurrentProcess().Id;
        using var server = new ControlServer(pid, r => QuestCommand.Run(r, _settings, _orders, id => _quests.TryGetValue(id, out var q) ? q : null).Reply, new NoLog());

        var ok = ControlPipe.Send(pid, JObject.Parse("""{ "command": "quest_rule", "do": "pin", "id": 1 }"""), TimeSpan.FromSeconds(5));
        var bad = ControlPipe.Send(pid, JObject.Parse("""{ "command": "quest_rule", "do": "now", "id": 999 }"""), TimeSpan.FromSeconds(5));

        Assert.True(ok.Value<bool>("ok"));
        Assert.Equal("Закреплено первым: «Волки»", (string?)ok["result"]!["done"]);
        Assert.Equal(["Волки"], _orders.State.Pinned);
        Assert.False(bad.Value<bool>("ok"));
        Assert.Equal("Задания нет ни в журнале, ни в доступных", (string?)bad["error"]);
        Assert.Null(_orders.State.Now);
    }

    // Один обработчик, два входа: тот же запрос через канал и через HTTP страницы даёт один результат (кроме того, что делает сам запрос)
    [Fact]
    public void Same_request_through_channel_and_through_page_gives_same_result()
    {
        var pid = Process.GetCurrentProcess().Id;
        JToken? Handle(JObject r) => QuestCommand.Run(r, _settings, _orders, id => _quests.TryGetValue(id, out var q) ? q : null).Reply;
        using var channel = new ControlServer(pid, Handle, new NoLog());
        using var page = new PageServer("<html>__NOTES_TOKEN__</html>", () => new JObject(), Handle, [QuestCommand.Name], new NoLog());
        var token = Http(page, "GET", "", null, null).Replace("<html>", "").Replace("</html>", "");

        var viaChannel = ControlPipe.Send(pid, JObject.Parse("""{ "command": "quest_rule", "do": "pin", "id": 1 }"""), TimeSpan.FromSeconds(5));
        var viaPage = JObject.Parse(Http(page, "POST", "command", token, """{ "command": "quest_rule", "do": "pin", "id": 1 }"""));
        var badChannel = ControlPipe.Send(pid, JObject.Parse("""{ "command": "quest_rule", "do": "now", "id": 999 }"""), TimeSpan.FromSeconds(5));
        var badPage = JObject.Parse(Http(page, "POST", "command", token, """{ "command": "quest_rule", "do": "now", "id": 999 }"""));

        Assert.Equal(viaChannel["ok"], viaPage["ok"]);
        Assert.Equal(viaChannel["result"]!["done"], viaPage["result"]!["done"]);
        Assert.Equal(badChannel["error"], badPage["error"]);
        Assert.False((bool)badPage["ok"]!);
    }

    private static string Http(PageServer server, string method, string path, string? token, string? body)
    {
        var request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(server.Url + path);
        request.Method = method;
        if (token is not null)
            request.Headers["X-Notes-Token"] = token;
        if (body is not null)
            using (var stream = request.GetRequestStream())
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(body);
                stream.Write(bytes, 0, bytes.Length);
            }
        try
        {
            using var response = request.GetResponse();
            using var reader = new System.IO.StreamReader(response.GetResponseStream()!);
            return reader.ReadToEnd();
        }
        catch (System.Net.WebException e) when (e.Response is { } failed)
        {
            using var reader = new System.IO.StreamReader(failed.GetResponseStream()!);
            return reader.ReadToEnd();
        }
    }

    [Fact]
    public void Without_do_only_rules_are_shown_and_nothing_changes()
    {
        _orders.State = new QuestOrderState(1, [2], 3) { Pinned = ["Волки"] };

        var result = Run("""{ "id": 1, "on": true }""");

        Assert.Null(result.Reply["done"]);
        Assert.False(result.SettingsChanged);
        Assert.Equal(["Волки"], result.Reply["rules"]!["pinned"]!.Select(t => (string?)t));
        Assert.Equal("1|2|3|Волки", _orders.State.Fingerprint);
    }

    [Fact]
    public void Group_rules_are_one_list_marking_names_not_everyone_has()
    {
        var alpha = new QuestSettings { SkipNames = ["Волки", "Медведи"], ForceNames = [] };
        var beta = new QuestSettings { SkipNames = [" волки", "Кабаны"], ForceNames = [] };
        var pins = new QuestOrderState(null, []) { Pinned = ["Лисы"] };

        var rules = QuestCommand.GroupRules([("Альфа", alpha, pins), ("Бета", beta, pins)]);

        string Line(JToken t) => (string)t["name"]! + ":" + string.Join(",", t["only"]!.Select(n => (string?)n));
        Assert.Equal(["Волки:", "Медведи:Альфа", "Кабаны:Бета"], rules["never"]!.Select(Line));
        Assert.Equal(["Лисы:"], rules["pinned"]!.Select(Line));
        Assert.Empty(rules["force"]!);
    }

    [Fact]
    public void Stones_keep_given_order_with_game_names_and_no_repeats()
    {
        var result = Run("""{ "do": "stones", "names": [" сапфировый камень", "Рубиновый камень", "Сапфировый камень"] }""");

        Assert.True(result.SettingsChanged);
        Assert.Equal(["Сапфировый камень", "Рубиновый камень"], _settings.StoneNames);
        Assert.Equal(["Сапфировый камень", "Рубиновый камень"], result.Reply["rules"]!["stones"]!.Select(t => (string?)t));
        Assert.False(Run("""{ "do": "stones", "names": ["Сапфировый камень", "Рубиновый камень"] }""").SettingsChanged);

        Run("""{ "do": "stones", "names": [] }""");
        Assert.Empty(_settings.StoneNames);
    }

    [Fact]
    public void Unknown_stone_is_refused_and_list_stays()
    {
        _settings.StoneNames = ["Янтарный камень"];

        var e = Assert.Throws<ControlException>(() => Run("""{ "do": "stones", "names": ["Рубиновый камень", "Алмаз"] }"""));

        Assert.Contains("Алмаз", e.Message);
        Assert.Equal(["Янтарный камень"], _settings.StoneNames);
        Assert.Throws<ControlException>(() => Run("""{ "do": "stones", "names": "Рубиновый камень" }"""));
    }

    [Theory]
    [InlineData(25, 25)]
    [InlineData(0, 0)]
    [InlineData(-5, 0)]
    [InlineData(900, 500)]
    public void Chase_limit_is_kept_within_0_to_500(int asked, int kept)
    {
        var result = Run($$"""{ "do": "chase", "meters": {{asked}} }""");

        Assert.Equal(kept, _settings.FightRadius);
        Assert.Equal(kept, (int)result.Reply["rules"]!["chase"]!);
        Assert.Throws<ControlException>(() => Run("""{ "do": "chase", "meters": "много" }"""));
    }
}
