using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Follow;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Два бафера с одинаковыми бафами в пати из четверых: каждый баф кладёт один, когда бы он ни кончился.</summary>
public class TwoBuffersTests
{
    private static readonly uint[] Wids = [1, 2, 3, 4];

    // Прочие дела бота: ход не занимает
    private sealed class Rest : IBehavior
    {
        public string Name => "прочее";
        public string? Status => null;
        public bool Tick(BrainContext c) => false;
        public void OnOutcome(BrainContext c, ActionOutcome outcome) { }
        public void Reset() { }
    }

    private sealed class Bot
    {
        public readonly FakeWorld World = new();
        public readonly FakeActions Actions = new();
        public readonly BotBrain Brain;
        public (DateTime End, int Skill, uint Wid)? Cast;
        public readonly Dictionary<int, DateTime> Ready = [];
        public int Casts;

        public Bot(uint wid, int[] skills, BuffWhere where, LeaderBoard? board)
        {
            (World.Wid, World.Name, World.MyBuffs) = (wid, "П" + wid, [1]);
            var settings = new BotSettings();
            settings.Buffs.Enabled = true;
            settings.Buffs.Rows = skills.Select(s => new BuffRow { SkillId = s, SkillName = "Б" + s, Buff = s + 1000, Where = where }).ToList();
            foreach (var skill in skills)
                World.AddSkill(skill);
            World.Party = new PartyInfo(1, Wids.Select(w => new PartyMember(w, "П" + w, 10, 100, 100, 0, 0, null)).ToList());
            World.Players.AddRange(Wids.Where(w => w != wid).Select(w => new PlayerInfo(w, w, "П" + w, new Position(5, 0, 0)) { Buffs = [1] }));
            var runner = new ActionRunner(new GameControl(Actions), NullLogger.Instance);
            var rest = new Rest();
            Brain = new BotBrain(new BrainContext(runner, new ClassSkills(), NullLogger.Instance, new Random(1)) { Settings = settings },
                [new PartyBuffBehavior(board), rest], rest);
        }
    }

    // Каст кладёт баф и пускает перезарядку в конце; пока идёт — виден только по кастуемому скиллу, как в игре
    private static int Run(BuffWhere where, int rows, double cast, bool fight, LeaderBoard? board)
    {
        var skills = Enumerable.Range(10, rows).ToArray();
        Bot[] bots = [new Bot(1, skills, where, board), new Bot(2, skills, where, board)];
        var icons = Wids.ToDictionary(w => w, _ => new List<int> { 1 });
        if (fight)
            foreach (var bot in bots)
                bot.World.AddMob(0x80000001, "Волк", 3, targetWid: bot.World.Wid);
        for (var i = 0; i < 4 * 90; i++)
        {
            if (i == 40)
                foreach (var bot in bots)
                    bot.World.Npcs.Clear();
            foreach (var bot in bots)
            {
                var now = bot.World.Wait(0.25).Time;
                if (bot.Cast is { } done && done.End <= now)
                {
                    (bot.Cast, bot.World.CastingSkillId, bot.Ready[done.Skill]) = (null, 0, now.AddSeconds(1));
                    foreach (var wid in where == BuffWhere.Party ? Wids : [done.Wid])
                        if (!icons[wid].Contains(done.Skill + 1000))
                            icons[wid].Add(done.Skill + 1000);
                }
                foreach (var skill in skills)
                    bot.World.SetCooldown(skill, bot.Ready.TryGetValue(skill, out var ready) && ready > now ? (int)(ready - now).TotalMilliseconds : 0);
            }
            foreach (var bot in bots)
            {
                bot.World.MyBuffs = [.. icons[bot.World.Wid]];
                for (var p = 0; p < bot.World.Players.Count; p++)
                    bot.World.Players[p] = bot.World.Players[p] with { Buffs = [.. icons[bot.World.Players[p].Wid]] };
                board?.Publish(bot.World.Snapshot());
            }
            foreach (var bot in bots)
            {
                var before = bot.Actions.Calls.Count;
                bot.Brain.Tick(bot.World.Snapshot());
                foreach (var call in bot.Actions.Calls.Skip(before).Select(c => c.Split(' ')))
                    if (call[0] == "select")
                        bot.World.TargetWid = Convert.ToUInt32(call[1], 16);
                    else if (call[0] == "unselect")
                        bot.World.TargetWid = 0;
                    else if (call[0] == "cast")
                    {
                        bot.Casts++;
                        var skill = int.Parse(call[1]);
                        (bot.Cast, bot.World.CastingSkillId) = ((bot.World.Time.AddSeconds(cast), skill, Convert.ToUInt32(call[2], 16)), skill);
                    }
            }
        }
        Assert.All(icons.Values, had => Assert.Equal(rows + 1, had.Count));
        return bots.Sum(b => b.Casts);
    }

    // Боты в разных окнах друг друга не видят — хватает очереди
    [Theory]
    [InlineData(BuffWhere.Party, 1, false)]
    [InlineData(BuffWhere.Party, 1, true)]
    [InlineData(BuffWhere.Party, 3, false)]
    [InlineData(BuffWhere.Party, 3, true)]
    [InlineData(BuffWhere.Each, 1, false)]
    [InlineData(BuffWhere.Each, 1, true)]
    [InlineData(BuffWhere.Each, 3, false)]
    [InlineData(BuffWhere.Each, 3, true)]
    public void DifferentWindows_EachBuffIsCastOnce(BuffWhere where, int rows, bool fight)
        => Assert.Equal(where == BuffWhere.Party ? rows : rows * Wids.Length, Run(where, rows, 1.5, fight, null));

    // Долгий каст: в одном окне видно, что другой уже бафает
    [Theory]
    [InlineData(BuffWhere.Party, 1, false)]
    [InlineData(BuffWhere.Party, 1, true)]
    [InlineData(BuffWhere.Party, 3, false)]
    [InlineData(BuffWhere.Party, 3, true)]
    [InlineData(BuffWhere.Each, 1, false)]
    [InlineData(BuffWhere.Each, 1, true)]
    [InlineData(BuffWhere.Each, 3, false)]
    [InlineData(BuffWhere.Each, 3, true)]
    public void SameWindow_LongCast_EachBuffIsCastOnce(BuffWhere where, int rows, bool fight)
        => Assert.Equal(where == BuffWhere.Party ? rows : rows * Wids.Length, Run(where, rows, 4, fight, new LeaderBoard()));
}
