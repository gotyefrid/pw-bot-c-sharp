using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Clicker;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Newtonsoft.Json.Linq;

namespace Notes.Tests.Clicker;

/// <summary>
/// Кликер на подставном мире для тестов: шаги → <see cref="Start"/> → снимки раз в 0,25 с (<see cref="Run"/>) — что ушло в
/// игру на каждом. Для проверки одного вида без сценария — условие на снимке (<see cref="Context"/>) и через файл настроек
/// (<see cref="RoundTrip{T}"/>).
/// </summary>
internal sealed class ClickerScript
{
    private int _ticks;

    public FakeWorld World { get; } = new();
    public FakeActions Game { get; } = new();
    public BotSettings Settings { get; } = new() { Mode = BotMode.Clicker };
    public List<LogEntry> Log { get; } = [];

    private FakeDriver? _driver;

    /// <summary>Водитель-подделка (<see cref="FakeDriver"/>): походы — «drive …» в журнале вызовов, итог задаёт тест.</summary>
    public FakeDriver Driver => _driver ??= new(Game, World);

    /// <summary>Местность нового пути (<see cref="FakeLand"/>): своя — до <see cref="Start"/>.</summary>
    public Land? Land { get; set; } = FakeLand.Flat();

    /// <summary>Почему бот попросил остановку; null — не просил.</summary>
    public string? Stopped { get; private set; }

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    /// <param name="when">Условия шага (все должны выполниться); нет — всегда.</param>
    public ClickerScript Step(ClickerAction action, params ClickerCondition[] when)
    {
        Settings.Clicker.Steps.Add(new ClickerStep { Action = action, Conditions = new ConditionList(when) });
        return this;
    }

    public ClickerScript Key(string key, params ClickerCondition[] when) => Step(new PressKeyAction { Key = key }, when);

    public ClickerScript Pause(int milliseconds, params ClickerCondition[] when) => Step(new PauseAction { Milliseconds = milliseconds }, when);

    public IBotRunner Start()
    {
        var log = new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(Log));
        var bot = BotModes.Create(BotMode.Clicker, new ActionRunner(new GameControl(Game, Game, driver: Driver), log.For("действия")),
            new ClassSkills(), Settings, log.For("мозг"), land: Land);
        bot.StopRequested += reason => Stopped = reason;
        return bot;
    }

    /// <summary>Снимки раз в 0,25 с (самый первый — сразу); на каждом — что ушло в игру, через запятую.</summary>
    public List<string> Run(IBotRunner bot, int ticks)
    {
        var turns = new List<string>();
        for (var i = 0; i < ticks; i++)
        {
            var before = Game.Calls.Count;
            bot.Tick((_ticks++ == 0 ? World : World.Wait(0.25)).Snapshot());
            turns.Add(string.Join(", ", Game.Calls.Skip(before)));
        }

        return turns;
    }

    /// <summary>Ход мозга на этом снимке — проверить условие без сценария.</summary>
    public static BrainContext Context(WorldState world)
        => new(new ActionRunner(new GameControl(new FakeActions()), NullLogger.Instance), new ClassSkills(), NullLogger.Instance, new Random(1))
        {
            World = world,
        };

    /// <summary>Действие или условие — через файл настроек персонажа и обратно (каким его прочтёт бот).</summary>
    public static T RoundTrip<T>(T part) where T : class
    {
        var back = SettingsJson.Parse(Json(part)).Clicker.Steps.Single();
        return (T)(object)(part is ClickerAction ? back.Action : back.Conditions.Single());
    }

    /// <summary>
    /// Действие или условие — через файл, где нет поля <paramref name="field"/> (сценарий старой версии): каким его прочтёт бот.
    /// </summary>
    public static T WithoutField<T>(T part, string field) where T : class
    {
        var json = JObject.Parse(Json(part));
        foreach (var property in json.Descendants().OfType<JProperty>().Where(p => p.Name == field).ToList())
            property.Remove();

        var back = SettingsJson.Parse(json.ToString()).Clicker.Steps.Single();
        return (T)(object)(part is ClickerAction ? back.Action : back.Conditions.Single());
    }

    /// <summary>Файл настроек с одним шагом, где это действие или условие.</summary>
    public static string Json(object part)
    {
        var step = part switch
        {
            ClickerAction action => new ClickerStep { Action = action },
            ClickerCondition condition => new ClickerStep { Conditions = { condition } },
            _ => throw new ArgumentException("Не действие и не условие кликера", nameof(part)),
        };
        var settings = new BotSettings();
        settings.Clicker.Steps.Add(step);
        return SettingsJson.Serialize(settings);
    }

    /// <summary>Положить на землю предмет в <paramref name="distance"/> м от персонажа.</summary>
    /// <param name="special">«Нересурс» (квестовый, ящик) — копается, но не киркой.</param>
    public static void Drop(FakeWorld world, uint id, string name, float distance, GroundItemKind kind = GroundItemKind.Item, string? group = null,
        bool special = false)
        => world.Ground.Add(new GroundItem(0x1000 + id, id, 100 + id, kind, new Position(distance, 0, 0), name) { Group = group, Special = special });
}
