using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Session;
using Notes.Core.World;

namespace Notes.Core.Brain.Group;

/// <summary>
/// Сторож пати вкладки, пока бот на ней стоит (<see cref="PartyKeeperCore"/>): группа собирается и держится, как только клиенты подключены,
/// без «Старт». Вкладка зовёт <see cref="Tick"/> с каждым свежим снимком, пока бота нет; команды уходят «руками агента»
/// (<paramref name="act"/> — <see cref="ClientConnection.Act"/>, ждёт ответа секундами) в фоне, по одной за раз. Запустили бота — вкладка
/// перестаёт звать, пати держит сторож в его мозге.
/// </summary>
public sealed class PartyIdleKeeper
{
    private readonly PartyKeeperCore _core;
    private readonly ILogger log;
    private readonly Capabilities capabilities;
    private readonly Func<GameAction, AgentResult> act;
    private readonly Action<string>? alert;
    private readonly Func<DateTime>? clock;
    private readonly Dictionary<string, DateTime> _said = [];
    private int _inFlight;

    public PartyIdleKeeper(LeaderBoard leaders, GroupBoard groups, ILogger log, Capabilities capabilities, Func<GameAction, AgentResult> act,
        Action<string>? alert = null, Func<DateTime>? clock = null)
    {
        _core = new PartyKeeperCore(leaders, groups);
        this.log = log;
        this.capabilities = capabilities;
        this.act = act;
        this.alert = alert;
        this.clock = clock;
    }

    /// <summary>Свежий снимок своего персонажа, бота на вкладке нет.</summary>
    public void Tick(WorldState world) => _core.Step(new Host(this, world));

    /// <summary>Бот запущен, клиент отключился, сменили персонажа: на странице не должно висеть последнее решение.</summary>
    public void Reset() => _core.Reset();

    /// <summary>Команда ждёт ответа игры.</summary>
    public bool Busy => System.Threading.Volatile.Read(ref _inFlight) != 0;

    private sealed class Host(PartyIdleKeeper k, WorldState world) : IKeeperHost
    {
        public WorldState World => world;
        public DateTime Now => k.clock?.Invoke() ?? world.Time;
        public Capabilities Capabilities => k.capabilities;
        public bool Pending => k.Busy;

        public void Say(string key, string message, LogLevel level = LogLevel.Info, double seconds = 30)
        {
            if (k._said.TryGetValue(key, out var last) && Now - last < TimeSpan.FromSeconds(seconds))
                return;
            k._said[key] = Now;
            k.log.Log(level, message);
        }

        public void Alarm(string key, string message, double seconds = 1800)
        {
            k.log.Warning(message);
            if (k.alert is null || k._said.TryGetValue("alarm:" + key, out var last) && Now - last < TimeSpan.FromSeconds(seconds))
                return;
            k._said["alarm:" + key] = Now;
            k.alert(message);
        }

        public bool Send(GameAction action)
        {
            if (System.Threading.Interlocked.Exchange(ref k._inFlight, 1) != 0)
                return false;
            _ = Task.Run(() =>
            {
                try
                {
                    var result = k.act(action);
                    if (!result.Ok)
                        k.log.Debug($"Группа: {action.Name} — {result.Text}");
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    k.log.Warning($"Группа: {action.Name} — {e.Message}");
                }
                finally
                {
                    System.Threading.Volatile.Write(ref k._inFlight, 0);
                }
            });
            return true;
        }

        public void Info(string message) => k.log.Info(message);
    }
}
