using System;
using Notes.Core.Actions;
using Notes.Core.Calls;
using Notes.Core.World;

namespace Notes.Core.Custom.Jade;

/// <summary>
/// Клик по пункту окна NPC для автояшмы. В профиле pwclassic136 нет `npcTalk`, поэтому
/// общий <see cref="NpcDialogChooseAction"/> не видит смену текста окна и держит исполнитель
/// все 3 с. Здесь отправка считается сделанной сразу: смену окна проверяет оркестратор по
/// отпечатку CDlgNPC, как в C++ 3.1. Иначе подтверждение «Хорошо» не успевает нажаться —
/// исполнитель ещё занят прошлым кликом.
/// </summary>
public sealed class JadeDialogChooseAction(int index, string? option = null) : GameAction
{
    public int Index { get; } = index;

    public override string Name
        => option is null ? $"ответ {Index + 1}" : $"ответ {Index + 1} «{option}»";

    public override ActionSlot Slot => ActionSlot.Bank;

    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);

    public override CallResult Send(GameControl control, WorldState now)
        => control.Calls.NpcDialogChoose(Index);

    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}
