using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Team;
using Notes.Core.Clients;

namespace Notes.Core.Settings;

/// <summary>Сохранённая очередь заданий — группы (<see cref="GroupInfo"/>) или персонажа (<see cref="CharacterQueue"/>) — и её сервер (id профиля).</summary>
public abstract class SavedQueue
{
    public string Server { get; set; } = "";

    /// <summary>
    /// Очередь заданий: только выбор игрока — строки по порядку и «вся цепочка / только это». Что сделано и что застряло, бот
    /// каждый раз выводит из игры.
    /// </summary>
    [JsonConverter(typeof(QueueConverter))]
    public List<QuestQueueRow> Queue { get; set; } = [];

    /// <summary>Что игрок выбрал в строках очереди (<see cref="QuestQueueState.Picks"/>).</summary>
    [JsonConverter(typeof(PicksConverter))]
    public List<QuestPick> Picks { get; set; } = [];

    /// <summary>Что уже просили или сделали, а игра не помнит (<see cref="QuestQueueState.Asked"/>): без этого после перезапуска бот заплатил бы второй раз.</summary>
    [JsonConverter(typeof(AskedConverter))]
    public List<QuestAsked> Asked { get; set; } = [];

    /// <summary>Очередь целиком — копией.</summary>
    [JsonIgnore]
    public QuestQueueState Saved
    {
        get => new([.. Queue], 0) { Picks = [.. Picks], Asked = [.. Asked] };
        set => (Queue, Picks, Asked) = ([.. value.Rows], [.. value.Picks], [.. value.Asked]);
    }

    private sealed class AskedConverter : JsonConverter<List<QuestAsked>>
    {
        public override bool CanWrite => false;

        public override void WriteJson(JsonWriter writer, List<QuestAsked>? value, JsonSerializer serializer) => throw new NotSupportedException();

        public override List<QuestAsked> ReadJson(JsonReader reader, Type objectType, List<QuestAsked>? existingValue, bool hasExistingValue, JsonSerializer serializer)
            => Tolerant.Read<QuestAsked>(reader, asked => asked is { Nick.Length: > 0, Id: > 0 });
    }

    // Негодная запись — мимо: строка просто снова ждёт выбора
    private sealed class PicksConverter : JsonConverter<List<QuestPick>>
    {
        public override bool CanWrite => false;

        public override void WriteJson(JsonWriter writer, List<QuestPick>? value, JsonSerializer serializer) => throw new NotSupportedException();

        public override List<QuestPick> ReadJson(JsonReader reader, Type objectType, List<QuestPick>? existingValue, bool hasExistingValue, JsonSerializer serializer)
            => Tolerant.Read<QuestPick>(reader, pick => pick is { Nick.Length: > 0, Options: { } options } && options.Contains(pick.Id));
    }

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
}

/// <summary>Своя очередь персонажа: действует, пока он не в группе. Ник — вместе с сервером: одинаковые ники бывают на разных.</summary>
public sealed class CharacterQueue : SavedQueue
{
    public string Nick { get; set; } = "";
}

/// <summary>Всё, что в файле групп.</summary>
public sealed class GroupData
{
    public List<GroupInfo> Groups { get; set; } = [];

    /// <summary>Очереди персонажей (без строк — только если есть неясное, <see cref="SavedQueue.Asked"/>).</summary>
    [JsonConverter(typeof(CharactersConverter))]
    public List<CharacterQueue> Characters { get; set; } = [];

    private sealed class CharactersConverter : JsonConverter<List<CharacterQueue>>
    {
        public override bool CanWrite => false;

        public override void WriteJson(JsonWriter writer, List<CharacterQueue>? value, JsonSerializer serializer) => throw new NotSupportedException();

        public override List<CharacterQueue> ReadJson(JsonReader reader, Type objectType, List<CharacterQueue>? existingValue, bool hasExistingValue, JsonSerializer serializer)
            => Tolerant.Read<CharacterQueue>(reader, c => !string.IsNullOrWhiteSpace(c.Nick) && !string.IsNullOrWhiteSpace(c.Server));
    }
}

/// <summary>Список из файла, который могли править руками: негодная запись — мимо, остальные целы.</summary>
internal static class Tolerant
{
    public static List<T> Read<T>(JsonReader reader, Func<T, bool> good) where T : class
        => (JToken.ReadFrom(reader) as JArray ?? []).Select(One<T>).OfType<T>().Where(good).ToList();

    private static T? One<T>(JToken item) where T : class
    {
        try
        {
            return item.ToObject<T>();
        }
        catch (Exception e) when (e is JsonException or FormatException or OverflowException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>
/// Группа персонажей: номер, сервер (id профиля), ники (первый — лидер), «ждать вылетевшего» в минутах, радиус сбора в метрах,
/// «ждать воскрешения» в секундах.
/// </summary>
public sealed class GroupInfo : SavedQueue
{
    public int Id { get; set; }

    /// <summary>Метка группы: номер после роспуска достаётся другой группе, метка — нет. null — собрана прошлой версией.</summary>
    public string? Uid { get; set; }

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
        Id = Id, Uid = Uid, Server = Server, Members = [.. Members], WaitMinutes = WaitMinutes, KeepLeader = KeepLeader, GatherRadius = GatherRadius,
        ReviveWaitSeconds = ReviveWaitSeconds, Scope = Scope, AutoGather = AutoGather, Saved = Saved,
    };
}

/// <summary>
/// Группы окна и очереди персонажей (groups.json в папке бота, рядом с tabs.json): пишут окно и, строки очередей, боты. Нет файла или испорчен — групп
/// нет. Файл общий у всех окон из одной папки: читать и писать — под <see cref="Lock"/>.
/// Группа помнит персонажей (ники), а не вкладки: переживает закрытие окна и вкладки.
/// </summary>
public sealed class GroupFile(string folder)
{
    public const string FileName = "groups.json";

    public string Path { get; } = System.IO.Path.Combine(folder, FileName);

    // Дольше — другое окно зависло; пишем без очереди и, пока оно не отпустит, больше не ждём: очередей много, а окно закрывается
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(2);
    private volatile bool _hung;

    /// <summary>Занять файл, чтобы другое окно не писало между чтением и записью; освобождает тот же поток.</summary>
    public IDisposable Lock()
    {
        var mutex = new Mutex(initiallyOwned: false, MutexNames.For("groups", System.IO.Path.GetFullPath(Path).ToLowerInvariant()));
        try
        {
            var owned = mutex.WaitOne(_hung ? TimeSpan.Zero : LockWait);
            _hung = !owned;
            return new Held(mutex, owned);
        }
        catch (AbandonedMutexException)
        {
            // Другое окно упало посреди записи: файл всё равно целый (запись атомарная)
            return new Held(mutex, true);
        }
    }

    private sealed class Held(Mutex mutex, bool owned) : IDisposable
    {
        public void Dispose()
        {
            if (owned)
                mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    /// <summary>Что в файле сейчас; файла нет или не читается — null.</summary>
    public GroupData? Read()
    {
        try
        {
            return File.Exists(Path) && Load(out var problem) is var data && problem is null ? data : null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public GroupData Load(out string? problem)
    {
        var data = JsonFile.Load(Path, text => JsonConvert.DeserializeObject<GroupData>(text) ?? new GroupData(), () => new GroupData(), out problem);
        // Битая запись (нет ников, меньше двух) группой не считается
        data.Groups = (data.Groups ?? []).Where(g => g is { Members.Count: >= 2 } && g.Id > 0 && g.Members.All(m => !string.IsNullOrWhiteSpace(m))).ToList();
        return data;
    }

    /// <summary>Сохранить; не вышло — причина (окно пишет её в лог и работает дальше).</summary>
    public string? TrySave(IReadOnlyList<GroupInfo> groups, IReadOnlyList<CharacterQueue> characters)
    {
        for (var left = SaveTries - 1; ; left--)
        {
            if (Write(groups, characters) is not { } problem)
                return null;
            if (left == 0)
                return problem;
            Thread.Sleep(SavePause);
        }
    }

    // Файл на миг держит антивирус или копирование — пробуем ещё; дольше не ждём: пишет и поток окна
    private const int SaveTries = 3;
    private static readonly TimeSpan SavePause = TimeSpan.FromMilliseconds(50);

    private string? Write(IReadOnlyList<GroupInfo> groups, IReadOnlyList<CharacterQueue> characters)
    {
        try
        {
            JsonFile.Save(Path, JsonConvert.SerializeObject(new GroupData { Groups = groups.ToList(), Characters = characters.Where(c => c.Queue.Count > 0 || c.Asked.Count > 0).ToList() }, Formatting.Indented));
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }
}
