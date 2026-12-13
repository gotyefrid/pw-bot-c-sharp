using System.Collections.Generic;

namespace Notes.Core.Custom.Jade;

/// <summary>
/// Тонкий адаптер к игре, как pwmt::jade::Engine. Оркестратору он даёт только
/// чтения и команды; адресов и логики квеста здесь нет.
/// </summary>
public interface IJadeEngine
{
    bool ReadPlayer(out PlayerView player, out string error);
    bool ReadInventory(out List<BagItemView> items, out string error);
    bool ReadQuest(out QuestView quest, out string error);
    bool ReadPlayerShops(out List<PlayerShopView> shops, out string error);

    bool FindNpcCandidates(JadeNpc npc, out List<NpcCandidate> candidates, out string error);

    bool FindNpc(JadeNpc npc, out uint wid, out Vec3 position, out string error);

    bool MoveTo(Vec3 point, float arriveRadius, out string error);
    void StopMove();

    bool MoveToAs(Vec3 point, float arriveRadius, uint moveType, out string error);

    bool FlyStep(Vec3 target, float radius, out bool arrived, out string error);
    bool LandStep(float groundY, out bool landed, out string error);
    void AbortFlight();
    bool IsFlying { get; }

    bool TalkNpc(uint wid, out string error);
    bool SelectDialogOption(uint index, out string error);
    bool CloseDialog(out string error);
    bool ReadDialogOptions(out List<string> options, out string error);

    bool OpenPlayerShop(uint catRoleId, out string error);
    bool ReadOpenShop(uint catRoleId, out OpenShopView shop, out string error);
    bool BuyItemFromPlayerShop(ShopItemView item, uint count, out string error);
    bool BuyJadeDirect(uint tid, uint slot, uint count, uint price, out string error);
    void ClosePlayerShop();

    bool ReadSessionInfo(out SessionInfo session, out string error);
    bool ReadBag(out BagView bag, out string error);
    bool ReadDialogView(out DialogView dialog, out string error);
    bool ReadShop(uint catRoleId, out OpenShopView shop, out string error);
    bool ReadShopId(out uint shopId, out string error);
    bool ReadShopWindowOpen(out bool open, out string error);
    bool SelectDialogOptionChecked(uint index, ulong fingerprint, out string error);

    void InvalidateCaches();
    void AbortAction();
    void NoteQuestPhase(QuestPhase phase, uint delivered, uint waitRemainingMs);
    void NoteQuestTaken();
}

/// <summary>
/// Безопасные реализации методов движка по умолчанию. В C++ это методы Engine
/// с телом; в .NET Framework 4.8 default-методы интерфейса недоступны, поэтому
/// здесь отдельный базовый класс. Оркестратору достаточно работать с IJadeEngine.
/// </summary>
public abstract class JadeEngineBase : IJadeEngine
{
    public abstract bool ReadPlayer(out PlayerView player, out string error);
    public abstract bool ReadInventory(out List<BagItemView> items, out string error);
    public abstract bool ReadQuest(out QuestView quest, out string error);
    public abstract bool ReadPlayerShops(out List<PlayerShopView> shops, out string error);
    public abstract bool FindNpcCandidates(JadeNpc npc, out List<NpcCandidate> candidates,
        out string error);
    public abstract bool MoveTo(Vec3 point, float arriveRadius, out string error);
    public abstract bool TalkNpc(uint wid, out string error);
    public abstract bool SelectDialogOption(uint index, out string error);
    public abstract bool CloseDialog(out string error);
    public abstract bool ReadDialogOptions(out List<string> options, out string error);
    public abstract bool OpenPlayerShop(uint catRoleId, out string error);
    public abstract bool ReadOpenShop(uint catRoleId, out OpenShopView shop, out string error);
    public abstract bool BuyItemFromPlayerShop(ShopItemView item, uint count, out string error);
    public abstract void ClosePlayerShop();

    public virtual void StopMove()
    {
    }

    public virtual bool MoveToAs(Vec3 point, float arriveRadius, uint moveType, out string error)
    {
        return MoveTo(point, arriveRadius, out error);
    }

    public virtual bool FlyStep(Vec3 target, float radius, out bool arrived, out string error)
    {
        arrived = false;
        error = "полёт не поддерживается";
        return false;
    }

    public virtual bool LandStep(float groundY, out bool landed, out string error)
    {
        landed = true;
        error = "полёт не поддерживается";
        return false;
    }

    public virtual void AbortFlight()
    {
    }

    public virtual bool IsFlying => false;

    public virtual bool BuyJadeDirect(uint tid, uint slot, uint count, uint price, out string error)
    {
        error = "прямая покупка не поддерживается";
        return false;
    }

    public virtual bool ReadSessionInfo(out SessionInfo session, out string error)
    {
        session = new SessionInfo();
        if (!ReadPlayer(out PlayerView player, out error))
            return false;

        session.Host = player.Host;
        return true;
    }

    public virtual bool ReadBag(out BagView bag, out string error)
    {
        bag = new BagView();
        if (!ReadInventory(out List<BagItemView> items, out error))
            return false;

        bag.Items = items;
        bag.Complete = true;
        return true;
    }

    public virtual bool ReadDialogView(out DialogView dialog, out string error)
    {
        dialog = new DialogView();
        if (!ReadDialogOptions(out List<string> raw, out error))
        {
            // «Окно закрыто» — валидное состояние UI, а не сбой чтения.
            dialog.Open = false;
            return true;
        }

        dialog.Open = true;
        dialog.WindowKind = 1;
        dialog.Options = new List<DialogOption>(raw.Count);
        for (int index = 0; index < raw.Count; index++)
        {
            string text = raw[index];
            dialog.Options.Add(new DialogOption
            {
                Index = (uint)index,
                Text = text,
                TextHash = JadeDialog.Fnv1a64(JadeDialog.NormalizeDialogText(text)),
                Kind = JadeDialog.ClassifyDialogText(text),
            });
        }
        dialog.Fingerprint = JadeDialog.DialogFingerprint(dialog.WindowId, dialog.WindowKind,
            dialog.Options);
        return true;
    }

    public virtual bool ReadShop(uint catRoleId, out OpenShopView shop, out string error)
    {
        return ReadOpenShop(catRoleId, out shop, out error);
    }

    public virtual bool ReadShopId(out uint shopId, out string error)
    {
        shopId = 0;
        error = "";
        return false;
    }

    /// <summary>
    /// Открыто ли окно чужой лавки. true + open=false — окно точно закрыто;
    /// false — проверить не удалось.
    /// </summary>
    public virtual bool ReadShopWindowOpen(out bool open, out string error)
    {
        open = false;
        error = "";
        return false;
    }

    /// <summary>
    /// Клик с защитой от гонки: перед выбором пункта движок перечитывает окно
    /// и сверяет отпечаток.
    /// </summary>
    public virtual bool SelectDialogOptionChecked(uint index, ulong fingerprint, out string error)
    {
        if (!ReadDialogView(out DialogView dialog, out error))
            return false;
        if (!dialog.Open)
        {
            error = "окно диалога закрыто перед кликом";
            return false;
        }
        if (dialog.Fingerprint != fingerprint)
        {
            error = "диалог изменился между чтением и кликом";
            return false;
        }
        return SelectDialogOption(index, out error);
    }

    public virtual bool FindNpc(JadeNpc npc, out uint wid, out Vec3 position, out string error)
    {
        wid = 0;
        position = default;
        if (!FindNpcCandidates(npc, out List<NpcCandidate> candidates, out error) ||
            candidates.Count == 0)
        {
            return false;
        }

        wid = candidates[0].Wid;
        position = candidates[0].Position;
        return true;
    }

    public virtual void InvalidateCaches()
    {
    }

    public virtual void AbortAction()
    {
        AbortFlight();
    }

    public virtual void NoteQuestPhase(QuestPhase phase, uint delivered, uint waitRemainingMs)
    {
    }

    public virtual void NoteQuestTaken()
    {
    }
}
