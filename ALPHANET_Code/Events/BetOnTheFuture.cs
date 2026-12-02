using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Gold;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Acts;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;

namespace ALPHANET.Events;

[RegisterActEvent(typeof(Underdocks))]
public sealed class BetOnTheFuture : ModEventTemplate
{
    private const string ShelfGoldKey = "ShelfGold";
    private const string HeistGoldKey = "HeistGold";
    private const string CurseKey = "Curse";
    private const string EnchantmentKey = "Enchantment";

    private static readonly string[] RelicKeys = ["Relic0", "Relic1", "Relic2"];

    // 记录正在领取“查看货架”华彩卡牌奖励的玩家（按玩家隔离，兼容联机）
    private static readonly HashSet<Player> GlamRewardPlayers = [];

    private IReadOnlyList<RelicModel>? _offeredRelics;

    internal static bool IsOfferingGlamReward(Player player) => GlamRewardPlayers.Contains(player);

    // 仿照 RelicTrader 的懒加载写法；仅在玩家选择“购买商品”进入二级页面时才触发抽取，不白耗商店池
    private IReadOnlyList<RelicModel> OfferedRelics
    {
        get
        {
            AssertMutable();
            if (_offeredRelics == null)
            {
                RelicModel[] array = new RelicModel[3];
                for (int i = 0; i < array.Length; i++)
                {
                    array[i] = RelicFactory.PullNextRelicFromFront(Owner!, RelicRarity.Shop);
                }
                _offeredRelics = array;
            }
            return _offeredRelics;
        }
    }

    public override EventAssetProfile AssetProfile => new(
        InitialPortraitPath: $"{Entry.ResPath}/images/events/{GetType().Name}.png"
    );

    protected override IEnumerable<DynamicVar> CanonicalVars =>
    [
        new DynamicVar(ShelfGoldKey, 105m),
        new DynamicVar(HeistGoldKey, 50m),
        new StringVar(CurseKey, ModelDb.Card<Debt>().Title),
        new StringVar(EnchantmentKey, ModelDb.Enchantment<Glam>().Title.GetFormattedText()),
        new StringVar(RelicKeys[0]),
        new StringVar(RelicKeys[1]),
        new StringVar(RelicKeys[2])
    ];

    public override bool IsAllowed(IRunState runState) =>
        runState.Players.All(p => p.Gold >= DynamicVars[ShelfGoldKey].BaseValue);

    protected override IReadOnlyList<EventOption> GenerateInitialOptions() =>
    [
        new EventOption(
            this,
            BuyGoods,
            InitialOptionKey("BUY_GOODS"),
            HoverTipFactory.FromCard<Debt>()
        ),
        new EventOption(
            this,
            BrowseShelves,
            InitialOptionKey("BROWSE_SHELVES"),
            HoverTipFactory.FromEnchantment<Glam>()
        ),
        new EventOption(
            this,
            StoreHeist,
            InitialOptionKey("STORE_HEIST")
        )
    ];

    // 选项一：购买商品 - 加入1张债务，抽取3件商店遗物进入二级页面
    private async Task BuyGoods()
    {
        CardModel debtCard = Owner!.RunState.CreateCard<Debt>(Owner);
        await CardPileCmd.Add(debtCard, PileType.Deck);

        // 填充二级页面的遗物名称变量
        for (int i = 0; i < OfferedRelics.Count; i++)
        {
            ((StringVar)DynamicVars[RelicKeys[i]]).StringValue = OfferedRelics[i].Title.GetFormattedText();
        }

        // 仿照 RelicTrader 直接使用 relic.HoverTips 组装三个选项
        List<EventOption> relicOptions = [];
        if (OfferedRelics.Count >= 1)
        {
            relicOptions.Add(new EventOption(this, TopRelic, ModOptionKey("PICK_RELIC", "RELIC_0"), OfferedRelics[0].HoverTips));
        }
        if (OfferedRelics.Count >= 2)
        {
            relicOptions.Add(new EventOption(this, MiddleRelic, ModOptionKey("PICK_RELIC", "RELIC_1"), OfferedRelics[1].HoverTips));
        }
        if (OfferedRelics.Count >= 3)
        {
            relicOptions.Add(new EventOption(this, BottomRelic, ModOptionKey("PICK_RELIC", "RELIC_2"), OfferedRelics[2].HoverTips));
        }

        SetEventState(L10NLookup($"{Id.Entry}.pages.PICK_RELIC.description"), relicOptions);
    }

    private Task TopRelic() => PickRelic(0);
    private Task MiddleRelic() => PickRelic(1);
    private Task BottomRelic() => PickRelic(2);

    private async Task PickRelic(int index)
    {
        await RelicCmd.Obtain(OfferedRelics[index].ToMutable(), Owner!);
        SetEventFinished(L10NLookup($"{Id.Entry}.pages.PICK_RELIC_DONE.description"));
    }

    // 选项二：查看货架 - 花费105金币，三选一全华彩卡牌奖励
    private async Task BrowseShelves()
    {
        await PlayerCmd.LoseGold(DynamicVars[ShelfGoldKey].BaseValue, Owner!, GoldLossType.Spent);

        CardCreationOptions options = CardCreationOptions.ForNonCombatWithDefaultOdds(
            [Owner!.Character.CardPool]
        );
        CardReward item = new CardReward(options, 3, Owner!);

        GlamRewardPlayers.Add(Owner!);
        try
        {
            await RewardsCmd.OfferCustom(Owner!, [item]);
        }
        finally
        {
            GlamRewardPlayers.Remove(Owner!);
        }

        SetEventFinished(L10NLookup($"{Id.Entry}.pages.BROWSE_SHELVES.description"));
    }

    // 选项三：小卖部豪劫 - 获得50金币
    private async Task StoreHeist()
    {
        await PlayerCmd.GainGold(DynamicVars[HeistGoldKey].BaseValue, Owner!);
        SetEventFinished(L10NLookup($"{Id.Entry}.pages.STORE_HEIST.description"));
    }
}

/// <summary>
/// 防止 SilkenTress 在“查看货架”的华彩奖励中被白白消耗充能。
/// </summary>
[HarmonyPatch(typeof(SilkenTress), nameof(SilkenTress.TryModifyCardRewardOptionsLate))]
internal static class SilkenTressBrowseShelvesPatch
{
    private static bool Prefix(Player player, ref bool __result)
    {
        if (BetOnTheFuture.IsOfferingGlamReward(player))
        {
            __result = false;
            return false;
        }
        return true;
    }
}


/// <summary>
/// 等 Hook.TryModifyCardRewardOptions 把所有遗物（如 SilverCrucible）都跑完后，
/// 再把“查看货架”的三张牌统一打上华彩附魔。
/// </summary>
[HarmonyPatch(typeof(Hook), nameof(Hook.TryModifyCardRewardOptions))]
internal static class BrowseShelvesGlamPatch
{
    private static void Postfix(
        Player player,
        List<CardCreationResult> cardRewardOptions,
        CardCreationOptions creationOptions,
        ref bool __result)
    {
        if (!BetOnTheFuture.IsOfferingGlamReward(player))
        {
            return;
        }
        if (!creationOptions.Flags.HasFlag(CardCreationFlags.IsCardReward))
        {
            return;
        }

        Glam glam = ModelDb.Enchantment<Glam>();
        foreach (CardCreationResult cardReward in cardRewardOptions)
        {
            CardModel card = cardReward.Card;
            if (glam.CanEnchant(card))
            {
                CardCmd.Enchant<Glam>(card, 1m);
            }
        }
        __result = true;
    }
}