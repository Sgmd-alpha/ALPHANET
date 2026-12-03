using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Gold;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Acts;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;

namespace ALPHANET.Events;

[RegisterActEvent(typeof(Glory))]
public sealed class NeuralCenterProjection : ModEventTemplate
{
    private const string TortureHpKey = "TortureHp";
    private const string PurifyGoldKey = "PurifyGold";

    public override EventAssetProfile AssetProfile => new(
        InitialPortraitPath: $"{Entry.ResPath}/images/events/{GetType().Name}.png"
    );

    protected override IEnumerable<DynamicVar> CanonicalVars =>
    [
        new DynamicVar(TortureHpKey, 15m),
        new DynamicVar(PurifyGoldKey, 99m)
    ];

    // 所有玩家至少拥有 99 金币
    public override bool IsAllowed(IRunState runState) =>
        runState.Players.All(p => p.Gold >= DynamicVars[PurifyGoldKey].BaseValue);
    protected override IReadOnlyList<EventOption> GenerateInitialOptions()
    {
        List<EventOption> options = [];
        bool hasRemovablePower = Owner!.Deck.Cards.Any(c => c.Type == CardType.Power && c.IsRemovable);

        // 选项一：重置（必须拥有可移除的能力牌）
        if (hasRemovablePower)
        {
            options.Add(new EventOption(this, Reset, InitialOptionKey("RESET")));
        }
        else
        {
            options.Add(new EventOption(this, null, InitialOptionKey("RESET_LOCKED")));
        }

        // 选项二：折磨（兜底）
        options.Add(new EventOption(this, Torture, InitialOptionKey("TORTURE")));

        // 选项三：净化（需要至少 99 金币）
        if (Owner.Gold >= DynamicVars[PurifyGoldKey].BaseValue)
        {
            options.Add(new EventOption(this, Purify, InitialOptionKey("PURIFY")));
        }
        else
        {
            options.Add(new EventOption(this, null, InitialOptionKey("PURIFY_LOCKED")));
        }

        // 选项四：离开（必须拥有可移除的能力牌）
        if (hasRemovablePower)
        {
            options.Add(new EventOption(this, Leave, InitialOptionKey("LEAVE")));
        }
        else
        {
            options.Add(new EventOption(this, null, InitialOptionKey("LEAVE_LOCKED")));
        }

        return options;
    }

    // 选项一：重置 - 删除所有能力牌，回复全部生命值
    private async Task Reset()
    {
        List<CardModel> powers = Owner!.Deck.Cards
            .Where(c => c.Type == CardType.Power && c.IsRemovable)
            .ToList();

        if (powers.Count > 0)
        {
            await CardPileCmd.RemoveFromDeck(powers);
        }

        int healAmount = Math.Max(0, Owner.Creature.MaxHp - Owner.Creature.CurrentHp);
        if (healAmount > 0)
        {
            await CreatureCmd.Heal(Owner.Creature, healAmount);
        }

        SetEventFinished(PageDescription("RESET"));
    }

    // 选项二：折磨 - 将生命值转化为 15，升级所有能力牌
    private async Task Torture()
    {
        int targetHp = Math.Min(DynamicVars[TortureHpKey].IntValue, Owner!.Creature.MaxHp);
        int currentHp = Owner.Creature.CurrentHp;

        if (currentHp > targetHp)
        {
            await CreatureCmd.Damage(
                new ThrowingPlayerChoiceContext(),
                Owner.Creature,
                currentHp - targetHp,
                ValueProp.Unblockable | ValueProp.Unpowered,
                null,
                null
            );
        }
        else if (currentHp < targetHp)
        {
            await CreatureCmd.Heal(Owner.Creature, targetHp - currentHp);
        }

        List<CardModel> upgradablePowers = Owner.Deck.Cards
            .Where(c => c.Type == CardType.Power && c.IsUpgradable)
            .ToList();

        foreach (CardModel card in upgradablePowers)
        {
            CardCmd.Upgrade(card);
            CardCmd.Preview(card);
        }
        if (upgradablePowers.Count > 0)
        {
            await Cmd.CustomScaledWait(0.5f, 1.2f);
        }

        SetEventFinished(PageDescription("TORTURE"));
    }

    // 选项三：净化 - 消耗 99 金币，移除所有可移除的诅咒牌
    private async Task Purify()
    {
        await PlayerCmd.LoseGold(DynamicVars[PurifyGoldKey].BaseValue, Owner!, GoldLossType.Spent);

        List<CardModel> curses = Owner!.Deck.Cards
            .Where(c => c.Type == CardType.Curse && c.IsRemovable)
            .ToList();

        if (curses.Count > 0)
        {
            await CardPileCmd.RemoveFromDeck(curses);
        }

        SetEventFinished(PageDescription("PURIFY"));
    }

    // 选项四：离开 - 按优先级随机删除一张“不重要的”能力牌
    private async Task Leave()
    {
        List<CardModel> powers = Owner!.Deck.Cards
            .Where(c => c.Type == CardType.Power && c.IsRemovable)
            .ToList();

        if (powers.Count > 0)
        {
            (int Upgraded, int Enchanted, int PoolRarity) minKey = powers.Min(c => GetRemovePriority(c, Owner));
            List<CardModel> candidates = powers
                .Where(c => GetRemovePriority(c, Owner) == minKey)
                .ToList();

            CardModel? target = Rng.NextItem(candidates);
            if (target != null)
            {
                await CardPileCmd.RemoveFromDeck(target);
            }
        }

        SetEventFinished(PageDescription("LEAVE"));
    }

    /// <summary>
    /// “不重要”能力牌的删除优先级（元组字典序越小，越优先被删除）：
    /// 1. 未升级优先于已升级；
    /// 2. 未附魔优先于已附魔；
    /// 3. 卡池与稀有度沿用《尖塔日报》梯度：
    ///    本角色(普/罕/稀) -> 其他角色(普/罕/稀) -> 无色(普/罕/稀) -> 事件 -> 先古 -> 基础/其他。
    /// </summary>
    private static (int Upgraded, int Enchanted, int PoolRarity) GetRemovePriority(CardModel card, Player owner)
    {
        int upgradedRank = card.IsUpgraded ? 1 : 0;
        int enchantedRank = card.Enchantment != null ? 1 : 0;
        int poolRarityRank = GetPoolRarityPriority(card, owner);
        return (upgradedRank, enchantedRank, poolRarityRank);
    }

    private static int GetPoolRarityPriority(CardModel card, Player owner)
    {
        bool isOwnPool = card.Pool == owner.Character.CardPool;
        bool isColorless = card.Pool == ModelDb.CardPool<ColorlessCardPool>();

        // 0~2：本角色普通 / 罕见 / 稀有
        if (isOwnPool)
        {
            switch (card.Rarity)
            {
                case CardRarity.Common: return 0;
                case CardRarity.Uncommon: return 1;
                case CardRarity.Rare: return 2;
            }
        }

        // 3~5：其他角色普通 / 罕见 / 稀有
        if (!isOwnPool && !isColorless)
        {
            switch (card.Rarity)
            {
                case CardRarity.Common: return 3;
                case CardRarity.Uncommon: return 4;
                case CardRarity.Rare: return 5;
            }
        }

        // 6~8：无色普通 / 罕见 / 稀有
        if (isColorless)
        {
            switch (card.Rarity)
            {
                case CardRarity.Common: return 6;
                case CardRarity.Uncommon: return 7;
                case CardRarity.Rare: return 8;
            }
        }

        // 9~10：事件牌 / 先古牌
        if (card.Rarity == CardRarity.Event) return 9;
        if (card.Rarity == CardRarity.Ancient) return 10;

        // 11 兜底：角色自带的基础能力牌（若其他模组角色存在）或特殊牌，沿用《尖塔日报》放在最后保护
        return 11;
    }
}