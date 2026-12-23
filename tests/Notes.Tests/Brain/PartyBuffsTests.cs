using System;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Решение «кого и чем бафать» по снимку: значки свои и пати, причины ожидания, очередь баферов.</summary>
public class PartyBuffsTests
{
    private const int Aura = 10, Bless = 20, AuraIcon = 65, BlessIcon = 31;
    private const uint Me = 0x100, Beta = 0x200, Gamma = 0x300;

    private readonly FakeWorld _world = new() { Name = "Бафер", Wid = Me, MyBuffs = [] };
    private readonly BuffSettings _buffs = new() { Enabled = true };

    public PartyBuffsTests()
    {
        _world.AddSkill(Aura, mana: 40);
        _world.AddSkill(Bless);
    }

    private BuffRow Row(BuffWhere where, int skill = Aura, int icon = AuraIcon, string name = "Аура")
    {
        var row = new BuffRow { SkillId = skill, SkillName = name, Buff = icon, Where = where };
        _buffs.Rows.Add(row);
        return row;
    }

    // Участник в пати; buffs null — клиент его не видит
    private void Mate(uint wid, string nick, float x, int[]? buffs, float height = 0, int hp = 100)
    {
        if (!_world.Party.InParty)
            _world.Party = new PartyInfo(Me, [new PartyMember(Me, "", 10, 0, 0, 0, 0, null)]);
        _world.Party = _world.Party with { Members = [.. _world.Party.Members, new PartyMember(wid, nick, 10, hp, 100, 0, 0, null)] };
        if (buffs is not null)
            _world.Players.Add(new PlayerInfo(wid, wid, nick, new Position(x, 0, height)) { Buffs = buffs });
    }

    private BuffPlan Decide(BuffSituation? now = null, Func<uint, bool>? sure = null)
    {
        var w = _world.Snapshot();
        return PartyBuffs.Decide(w, _buffs, PartyBuffs.Look(w, _buffs, sure), now ?? new BuffSituation());
    }

    private string Summary(bool readable = true)
    {
        var w = _world.Snapshot();
        return PartyBuffs.Summary(w, PartyBuffs.Look(w, _buffs), readable);
    }

    private void Idle(string note, BuffPlan plan)
    {
        Assert.Null(plan.Act);
        Assert.Equal(note, plan.Note);
    }

    [Fact]
    public void OffOrEmpty_NothingToDo()
    {
        Idle("Бафов в списке нет", Decide());
        Row(BuffWhere.Self).Enabled = false;
        Idle("Бафов в списке нет", Decide());
        _buffs.Rows[0].Enabled = true;
        _buffs.Enabled = false;
        Idle("Выключено", Decide());
    }

    [Fact]
    public void Alone_CastsWhatIsMissing()
    {
        Row(BuffWhere.Party);
        var act = Decide().Act!;
        Assert.Equal((BuffActKind.Cast, 0u), (act.Kind, act.Wid));
        Assert.Equal([0u], act.Expect);

        _world.MyBuffs = [AuraIcon];
        Idle("Все бафы на месте", Decide());
        Assert.Equal(new BuffNote("есть", BuffDot.Has), Decide().Rows[Aura]);
    }

    [Fact]
    public void IconsUnreadable_Silent()
    {
        Row(BuffWhere.Self);
        _world.MyBuffs = null;
        Idle("Значки на этом сервере не читаются — бафы не держу", Decide());
    }

    // По области: есть у себя, у одного рядом нет — один каст на всех; у всех есть (хоть чужой баф с тем же значком) — не трогаем
    [Fact]
    public void Party_OneNearLacks_OneCastForAll()
    {
        Row(BuffWhere.Party);
        _world.MyBuffs = [AuraIcon];
        Mate(Beta, "Бета", 10, [AuraIcon]);
        Mate(Gamma, "Гамма", 20, [7]);
        var act = Decide().Act!;
        Assert.Equal(0u, act.Wid);
        Assert.Equal([Gamma], act.Expect);
        Assert.Equal("нет у: Гамма", act.Why);

        _world.Players[1] = _world.Players[1] with { Buffs = [AuraIcon] };
        Idle("Все бафы на месте", Decide());
    }

    // На цель: сначала себе, потом ближнему рядом, у кого нет
    [Fact]
    public void Each_SelfFirst_ThenNearest()
    {
        Row(BuffWhere.Each);
        Mate(Gamma, "Гамма", 20, [7]);
        Mate(Beta, "Бета", 10, [7]);
        Assert.Equal(0u, Decide().Act!.Wid);

        _world.MyBuffs = [AuraIcon];
        var act = Decide().Act!;
        Assert.Equal((Beta, "«Аура» → Бета"), (act.Wid, act.Title));
        Assert.Equal([Beta], act.Expect);
    }

    // Не видно, далеко (по высоте тоже), погиб — по ним не кастуем; баф «на себя» участников не смотрит
    [Fact]
    public void UnseenFarDead_AreNotLacking()
    {
        Row(BuffWhere.Party);
        _world.MyBuffs = [AuraIcon];
        Mate(0x201, "Не вижу", 0, null);
        Mate(0x202, "Высоко", 10, [7], height: 30);
        Mate(0x203, "Погиб", 5, [7], hp: 0);
        Assert.Equal([MateBuff.Unseen, MateBuff.Far, MateBuff.Dead],
            PartyBuffs.Look(_world.Snapshot(), _buffs).Single().Mates.Select(m => m.State));
        Idle("Все бафы на месте", Decide());

        _buffs.Rows[0].Where = BuffWhere.Self;
        Mate(Beta, "Бета", 5, [7]);
        Idle("Все бафы на месте", Decide());
    }

    // На цель — не дальше дальности скилла; по области радиус скилла неизвестен
    [Fact]
    public void Each_NotBeyondSkillRange()
    {
        Row(BuffWhere.Each);
        _world.Skills[0] = _world.Skills[0] with { Range = 15 };
        _world.MyBuffs = [AuraIcon];
        Mate(Beta, "Бета", 20, [7]);
        Assert.Null(Decide().Act);
        _buffs.Rows[0].Where = BuffWhere.Party;
        Assert.NotNull(Decide().Act);
    }

    // Вернувшийся в видимость виден с пустым списком значков: сначала проверить, а не кастовать
    [Fact]
    public void EmptyIcons_AreCheckedFirst()
    {
        Row(BuffWhere.Party);
        _world.MyBuffs = [AuraIcon];
        Mate(Beta, "Бета", 10, []);
        var act = Decide(sure: _ => false).Act!;
        Assert.Equal((BuffActKind.Check, Beta), (act.Kind, act.Wid));
        Assert.Null(Decide(new BuffSituation { Fighting = true }, _ => false).Act);
        Assert.Null(Decide(new BuffSituation { Busy = "копаю" }, _ => false).Act);

        Assert.Equal(BuffActKind.Cast, Decide(sure: _ => true).Act!.Kind);
    }

    [Fact]
    public void UnknownIcon_LearnedOnSelf_OnceOnly()
    {
        Row(BuffWhere.Each, icon: 0);
        Mate(Beta, "Бета", 10, [7]);
        var act = Decide().Act!;
        Assert.Equal((BuffActKind.Learn, 0u), (act.Kind, act.Wid));

        Idle("«Аура»: значок не определился — выбери в окне", Decide(new BuffSituation { LearnFailed = _ => true }));
    }

    [Fact]
    public void Waits_WithReason()
    {
        Row(BuffWhere.Self);
        Idle("Бой — бафну после", Decide(new BuffSituation { Fighting = true }));
        Idle("Жду: разговор с NPC", Decide(new BuffSituation { Busy = "разговор с NPC" }));
        Idle("«Аура»: нет на себе", Decide(new BuffSituation { Wanted = _ => TimeSpan.FromSeconds(0.5) }));

        _buffs.InCombat = true;
        Idle("Жду: подхожу к мобу", Decide(new BuffSituation { Fighting = true, Walking = true }));
        Assert.NotNull(Decide(new BuffSituation { Fighting = true }).Act);
        Assert.NotNull(Decide(new BuffSituation { Walking = true }).Act);

        _world.Mp = 30;
        Idle("Мана 6 % — жду 20 %", Decide());
        _buffs.ManaFloor = 0;
        Idle("«Аура»: мало маны: 30 из 40", Decide());

        _world.SetCooldown(Aura, 11500);
        Idle("«Аура»: нет на себе — откат 12 с", Decide());

        _world.Skills.Clear();
        Idle("«Аура» не выучен", Decide());
    }

    // Первая строка на откате — вторая не ждёт её
    [Fact]
    public void RowOnCooldown_DoesNotBlockNext()
    {
        Row(BuffWhere.Self);
        Row(BuffWhere.Self, Bless, BlessIcon, "Опека");
        _world.SetCooldown(Aura, 5000);
        Assert.Equal(Bless, Decide().Act!.Row.SkillId);
    }

    private static BuffSituation PauseOf(uint wid, bool longOne = false, bool refused = false)
        => new() { Paused = (_, w) => w == wid ? new BuffPause(longOne ? TimeSpan.FromMinutes(9.5) : TimeSpan.FromSeconds(14), refused, longOne) : null };

    [Fact]
    public void Paused_MateIsSkipped_SelfBlocksRow()
    {
        Row(BuffWhere.Each);
        _world.MyBuffs = [AuraIcon];
        Mate(Beta, "Бета", 10, [7]);
        Idle("«Аура»: не достаёт: Бета — снова через 14 с", Decide(PauseOf(Beta)));
        Idle("«Аура»: не прошло: Бета — снова через 10 мин", Decide(PauseOf(Beta, longOne: true, refused: true)));
        Mate(Gamma, "Гамма", 20, [7]);
        Assert.Equal(Gamma, Decide(PauseOf(Beta)).Act!.Wid);

        // Себе не вышло: короткая пауза другим не мешает, длинная (значок выбран не тот) — держит всю строку
        _world.MyBuffs = [];
        Assert.Equal(Beta, Decide(PauseOf(0)).Act!.Wid);
        Idle("«Аура»: значок не появляется — проверь значок, пауза 10 мин", Decide(PauseOf(0, longOne: true)));
        _buffs.Rows[0].Where = BuffWhere.Party;
        Idle("«Аура»: не прошло — снова через 14 с", Decide(PauseOf(0, refused: true)));
    }

    // Очередь баферов: второй в пати ждёт 3 с — вдруг бафнет первый; рядом никого или баф себе — не ждёт
    [Fact]
    public void SecondInParty_WaitsForFirst()
    {
        Row(BuffWhere.Party);
        Mate(0x050, "Первый", 10, [7]);
        BuffSituation After(double s) => new() { Queued = TimeSpan.FromSeconds(s) };
        Idle("«Аура»: жду 2 с — вдруг бафнет другой", Decide(After(1)));
        Assert.NotNull(Decide(After(3)).Act);
        Idle("«Аура»: уже бафает Первый", Decide(After(3) with { CastBy = _ => "Первый" }));

        _buffs.Rows[0].Where = BuffWhere.Self;
        Assert.NotNull(Decide(After(1)).Act);
        _buffs.Rows[0].Where = BuffWhere.Party;
        _world.Players.Clear();
        Assert.NotNull(Decide(After(1)).Act);
    }

    [Fact]
    public void Summary_SaysWhoIsNear()
    {
        Row(BuffWhere.Party);
        Assert.Equal("Вне пати — бафаю себя", Summary());
        Mate(0x201, "Не вижу", 0, null);
        Assert.Equal("В пати 2, рядом 0, не вижу 1 — бафаю себя", Summary());
        Mate(Beta, "Бета", 10, [AuraIcon]);
        Assert.Equal("Рядом 1, не вижу 1, у всех есть", Summary());
        Mate(Gamma, "Гамма", 10, [7]);
        Assert.Equal("Рядом 2, не вижу 1, у одного нет", Summary());
        Assert.Equal("Значки пати на этом сервере не читаются — бафаю только себя", Summary(readable: false));
        Assert.Equal("Я — нет · Не вижу — не вижу (далеко или другая карта) · Бета — есть · Гамма — нет",
            PartyBuffs.Who(PartyBuffs.Look(_world.Snapshot(), _buffs).Single()));
        _buffs.Rows[0].Where = BuffWhere.Self;
        Assert.Equal("Бафаю только себя", Summary());
    }
}
