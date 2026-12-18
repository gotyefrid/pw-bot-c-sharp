namespace Notes.Core.World;

/// <summary>
/// Что читать в снимок мира сверх обычного: просит мозг (через <see cref="Actions.GameControl"/>), читает поток снимков. Банк — не
/// четыре раза в секунду всегда, а только пока бот с ним работает.
/// </summary>
public sealed class WorldRequests
{
    private volatile bool _bank;
    private volatile bool _quests;
    private volatile bool _partyInvites;

    /// <summary>Читать основную вкладку банка (<see cref="WorldState.Bank"/>).</summary>
    public bool Bank { get => _bank; set => _bank = value; }

    /// <summary>Читать принятые задания (<see cref="WorldState.Quests"/>).</summary>
    public bool Quests { get => _quests; set => _quests = value; }

    /// <summary>Читать приглашения в пати вне пати (<see cref="PartyInfo.Invites"/>): нужны только группе вкладок.</summary>
    public bool PartyInvites { get => _partyInvites; set => _partyInvites = value; }
}
