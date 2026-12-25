using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Team;

namespace Notes.Core.Settings;

/// <summary>
/// Группа персонажей: номер, сервер (id профиля), ники (первый — лидер), «ждать вылетевшего» в минутах, радиус сбора в метрах,
/// «ждать воскрешения» в секундах.
/// </summary>
public sealed class GroupInfo
{
    public int Id { get; set; }
    public string Server { get; set; } = "";
    public List<string> Members { get; set; } = [];
    public int WaitMinutes { get; set; } = 10;

    /// <summary>Сам возвращать лидерство выбранному лидеру (после вылета игра отдаёт его другому). Выключено — только по «лидером».</summary>
    public bool KeepLeader { get; set; } = true;

    /// <summary>Сбор перед боем в «Выполнении квестов»: участники встают не дальше стольких метров от места шага, потом бьют.</summary>
    public int GatherRadius { get; set; } = Brain.Group.GroupBook.DefaultGather;

    /// <summary>Погибший в «Выполнении квестов» ждёт воскрешения от лекаря пати столько секунд, потом встаёт в городе; 0 — не ждать.</summary>
    public int ReviveWaitSeconds { get; set; } = Brain.Group.GroupBook.DefaultReviveWait;

    /// <summary>«Задания группы» в «Выполнении квестов»: любые (как было), нужные большинству, только общие (<see cref="TeamScope"/>).</summary>
    [JsonConverter(typeof(ScopeConverter))]
    public TeamScope Scope { get; set; } = TeamScope.Any;

    /// <summary>Очередь группы кончилась — собрать новую автоматически (<see cref="Brain.QuestAutoFill.Merge"/>); выключено — встать.</summary>
    public bool AutoGather { get; set; }

    /// <summary>
    /// Очередь заданий группы: только выбор игрока — строки по порядку и «вся цепочка / только это». Что сделано и что застряло, бот
    /// каждый раз выводит из игры.
    /// </summary>
    [JsonConverter(typeof(QueueConverter))]
    public List<QuestQueueRow> Queue { get; set; } = [];

    // Читает терпимо: негодная строка — мимо, а не весь groups.json в .bad
    private sealed class QueueConverter : JsonConverter<List<QuestQueueRow>>
    {
        public override bool CanWrite => false;

        public override void WriteJson(JsonWriter writer, List<QuestQueueRow>? value, JsonSerializer serializer) => throw new NotSupportedException();

        public override List<QuestQueueRow> ReadJson(JsonReader reader, Type objectType, List<QuestQueueRow>? existingValue, bool hasExistingValue, JsonSerializer serializer)
            => (JToken.ReadFrom(reader) as JArray ?? []).OfType<JObject>()
                .Select(row => new QuestQueueRow(
                    row.GetValue("Id", StringComparison.OrdinalIgnoreCase) is JValue { Type: JTokenType.Integer } id && int.TryParse(id.ToString(), out var number) ? number : 0,
                    row.GetValue("Chain", StringComparison.OrdinalIgnoreCase) is not JValue { Value: false }))
                .Where(row => row.Id > 0).GroupBy(row => row.Id).Select(same => same.First()).ToList();
    }

    // Пишет словом (Common); читает терпимо: незнакомое слово или не то значение — «любые», а не весь groups.json в .bad
    private sealed class ScopeConverter : StringEnumConverter
    {
        public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer)
            => reader.TokenType switch
            {
                JsonToken.String => Enum.TryParse<TeamScope>((string)reader.Value!, true, out var scope) ? TeamScopes.Valid(scope) : TeamScope.Any,
                JsonToken.Integer => TeamScopes.Valid((TeamScope)Convert.ToInt32(reader.Value)),
                _ => Skip(reader),
            };

        private static TeamScope Skip(JsonReader reader)
        {
            reader.Skip();
            return TeamScope.Any;
        }
    }

    public GroupInfo Copy() => new()
    {
        Id = Id, Server = Server, Members = [.. Members], WaitMinutes = WaitMinutes, KeepLeader = KeepLeader, GatherRadius = GatherRadius,
        ReviveWaitSeconds = ReviveWaitSeconds, Scope = Scope, AutoGather = AutoGather, Queue = [.. Queue],
    };
}

/// <summary>
/// Группы окна (groups.json в папке бота, рядом с tabs.json): пишет только окно. Нет файла или испорчен — групп нет.
/// Группа помнит персонажей (ники), а не вкладки: переживает закрытие окна и вкладки.
/// </summary>
public sealed class GroupFile(string folder)
{
    public const string FileName = "groups.json";

    private sealed class FileData
    {
        public List<GroupInfo> Groups { get; set; } = [];
    }

    public string Path { get; } = System.IO.Path.Combine(folder, FileName);

    public IReadOnlyList<GroupInfo> Load(out string? problem)
    {
        var data = JsonFile.Load(Path, text => JsonConvert.DeserializeObject<FileData>(text) ?? new FileData(), () => new FileData(), out problem);
        // Битая запись (нет ников, меньше двух) группой не считается
        return data.Groups.Where(g => g is { Members.Count: >= 2 } && g.Id > 0 && g.Members.All(m => !string.IsNullOrWhiteSpace(m))).ToList();
    }

    /// <summary>Сохранить; не вышло — причина (окно пишет её в лог и работает дальше).</summary>
    public string? TrySave(IReadOnlyList<GroupInfo> groups)
    {
        try
        {
            JsonFile.Save(Path, JsonConvert.SerializeObject(new FileData { Groups = groups.ToList() }, Formatting.Indented));
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }
}
