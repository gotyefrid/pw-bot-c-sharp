using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Brain.Group;

/// <summary>
/// Сторож пати в мозге запущенного бота (<see cref="PartyKeeperCore"/>): первым в каждом режиме, хода не занимает — команда пати идёт
/// параллельно с ходьбой и боем. Пока бот стоит, пати держит тот же сторож у вкладки (<see cref="PartyIdleKeeper"/>).
/// </summary>
public sealed class PartyKeeperBehavior(LeaderBoard leaders, GroupBoard groups) : IBehavior
{
    private readonly PartyKeeperCore _core = new(leaders, groups);

    public string Name => "сторож пати";

    public string? Status => _core.Doing;

    public bool Tick(BrainContext c)
    {
        _core.Step(new Host(c));
        return false;
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
    }

    // Стоп или новый запуск: на странице не должно висеть последнее решение прошлого запуска
    public void Reset() => _core.Reset();

    private sealed class Host(BrainContext c) : IKeeperHost
    {
        public WorldState World => c.World;
        public System.DateTime Now => c.Now;
        public Capabilities Capabilities => c.Runner.Capabilities;
        public bool Pending => c.Runner.IsPending(ActionSlot.Party);
        public void Say(string key, string message, LogLevel level = LogLevel.Info, double seconds = 30) => c.Say(key, message, level, seconds);
        public void Alarm(string key, string message, double seconds = 1800) => c.Alarm(key, message, seconds);
        public bool Send(GameAction action) => c.Send(action) == SubmitStatus.Sent;
        public void Info(string message) => c.Log.Info(message);
    }
}
