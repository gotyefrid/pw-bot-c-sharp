using System.Collections.Generic;

namespace Notes.Core.Custom.Jade;

/// <summary>
/// Заглушка движка для тестов и сценарных прогонов без клиента. Перенос
/// pwmt::jade::StubEngine: любой вызов чтения/команды возвращает false с понятной
/// ошибкой, чтобы оркестратор не принял пустое значение за настоящий факт.
/// </summary>
public sealed class StubJadeEngine : JadeEngineBase
{
    public override bool ReadPlayer(out PlayerView player, out string error)
    {
        player = new PlayerView();
        return Stub(out error, nameof(ReadPlayer));
    }

    public override bool ReadInventory(out List<BagItemView> items, out string error)
    {
        items = new List<BagItemView>();
        return Stub(out error, nameof(ReadInventory));
    }

    public override bool ReadQuest(out QuestView quest, out string error)
    {
        quest = default;
        return Stub(out error, nameof(ReadQuest));
    }

    public override bool ReadPlayerShops(out List<PlayerShopView> shops, out string error)
    {
        shops = new List<PlayerShopView>();
        return Stub(out error, nameof(ReadPlayerShops));
    }

    public override bool FindNpcCandidates(JadeNpc npc, out List<NpcCandidate> candidates,
        out string error)
    {
        candidates = new List<NpcCandidate>();
        return Stub(out error, nameof(FindNpcCandidates));
    }

    public override bool MoveTo(Vec3 point, float arriveRadius, out string error)
    {
        return Stub(out error, nameof(MoveTo));
    }

    public override bool TalkNpc(uint wid, out string error)
    {
        return Stub(out error, nameof(TalkNpc));
    }

    public override bool SelectDialogOption(uint index, out string error)
    {
        return Stub(out error, nameof(SelectDialogOption));
    }

    public override bool CloseDialog(out string error)
    {
        return Stub(out error, nameof(CloseDialog));
    }

    public override bool ReadDialogOptions(out List<string> options, out string error)
    {
        options = new List<string>();
        return Stub(out error, nameof(ReadDialogOptions));
    }

    public override bool OpenPlayerShop(uint catRoleId, out string error)
    {
        return Stub(out error, nameof(OpenPlayerShop));
    }

    public override bool ReadOpenShop(uint catRoleId, out OpenShopView shop, out string error)
    {
        shop = new OpenShopView();
        return Stub(out error, nameof(ReadOpenShop));
    }

    public override bool BuyItemFromPlayerShop(ShopItemView item, uint count, out string error)
    {
        return Stub(out error, nameof(BuyItemFromPlayerShop));
    }

    public override void ClosePlayerShop()
    {
    }

    private static bool Stub(out string error, string name)
    {
        error = "Engine::" + name + " не реализован";
        return false;
    }
}
